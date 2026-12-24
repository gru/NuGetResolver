using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Метаданные версий на уровне Collector'а (ТЗ §9.1 п. 3, §9.3; §13 T01, T21): семантика NuGet для каталога без
/// <c>dependencyGroups</c> и срок жизни метаданных — что переиспользуется при повторном collect, что запрашивается
/// заново и по какому поводу. Прогрессивный сбор — в <see cref="CollectorMechanicsTests"/>.
/// </summary>
public sealed class CollectorMetadataLifetimeTests
{
    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageVersion Two = PackageVersion.Parse("2.0.0");

    private static readonly PackageId U = PackageId.Create("U");

    // ---- Каталог без dependencyGroups: семантика NuGet ----

    // nuget.org не отдаёт dependencyGroups у пакетов без зависимостей (xunit.analyzers 0.0.1–2.4.0, xunit.abstractions
    // 2.0.0), а restore и DependencyInfoResourceV3 читают это как «ноль групп». Клиент обязан прочитать так же: иначе
    // каждый граф через такой пакет навсегда остаётся IncompleteMetadata, хотя collect завершается без неудач.
    [Theory]
    [InlineData("root")]
    [InlineData("transitive")]
    public async Task T01_A_dependency_free_version_without_the_dependency_groups_field_resolves_as_in_NuGet(string kind)
    {
        using var directory = new CacheTestDirectory();
        var builder = new SnapshotBuilder("net8.0");
        if (kind == "transitive")
        {
            builder.Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)"))).Package("U", p => p.Versions("1.0.0", "2.0.0"));
        }
        else
        {
            builder.Package("U", p => p.Versions("1.0.0", "2.0.0"));
        }

        var feed = new FakeV3Feed(builder.BuildRepository()) { OmitEmptyDependencyGroups = true };
        var clock = new FakeClock(CollectorScenario.Started);
        var requirements = TestRequirements.Roots((kind == "transitive" ? "T" : "U", "*")).Build();
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock);

        var report = await CollectorScenario.Collect(requirements, options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        var source = feed.Source("nuget.org");
        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Empty(report.Failures);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Empty(report.Result.Incompleteness);
        var metadata = CacheTestRead.Found(snapshot, source, "U", Two);
        Assert.Equal(DependencyGroupSet.NoDependencies(), metadata.DependencyGroups);
        Assert.Equal(new ApplicableDependencyGroup.NoDependencies(), ApplicableGroupSelector.Select(metadata, requirements.TargetFramework).Group);
        if (kind == "transitive")
        {
            Assert.Equal([PackageId.Create("T"), U], report.Result.Graph!.Packages.Select(static package => package.Id));
        }

        // T21: метаданные пригодны — повторный collect их не перезапрашивает.
        var again = new FakeV3Feed(builder.BuildRepository()) { OmitEmptyDependencyGroups = true };
        var repeated = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, again, again.SourceConfigs, clock));

        Assert.Equal(0, again.RequestCount(again.RegistrationIndexUrl("nuget.org", "U")));
        Assert.Equal(SearchStatus.Optimal, repeated.Result.Status);
    }

    // ---- Срок жизни метаданных (ТЗ §9.3) ----

    [Theory]
    [InlineData(29, 23, 59, 59, false)]
    [InlineData(30, 0, 0, 0, true)]
    public async Task T21_Metadata_older_than_their_lifetime_are_requested_again_while_fresh_metadata_are_reused(int days, int hours, int minutes, int seconds, bool rerequested)
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = Chain();
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        // Срок проверки скачиваемости шире срока метаданных: пробные GET не повторяются и не мешают границе метаданных.
        var availabilityTtl = TimeSpan.FromDays(31);
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, new FakeV3Feed(repository), new FakeV3Feed(repository).SourceConfigs, clock, availabilityTtl: availabilityTtl));

        // Срок жизни метаданных (30 дней по умолчанию) истёк — или ещё нет.
        clock.Now = CollectorScenario.Started + new TimeSpan(days, hours, minutes, seconds);
        var feed = new FakeV3Feed(repository);
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock, availabilityTtl: availabilityTtl);
        var report = await CollectorScenario.Collect(requirements, options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        var source = feed.Source("nuget.org");
        Assert.Equal(rerequested ? 2 : 0, new[] { "A", "B" }.Sum(id => feed.RequestCount(feed.RegistrationIndexUrl("nuget.org", id))));
        Assert.Equal(0, report.Requests.PackageContent);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        foreach (var id in new[] { "A", "B" })
        {
            Assert.Equal(rerequested ? clock.Now : CollectorScenario.Started, CacheTestRead.Found(snapshot, source, id, One).RetrievedAt);
        }
    }

    // Feed переписал зависимости версии (приватные feeds перепаковывают): пока срок жизни метаданных не истёк, collect
    // пользуется собранным; по истечении — читает заново, и граф строится по новым зависимостям.
    [Fact]
    public async Task A_version_whose_dependencies_the_feed_rewrote_is_resolved_by_its_new_dependencies_once_the_lifetime_has_expired()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        // B и C — только условные ограничения (не roots): вне графа их нет, pin они не образуют (T04).
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("B", "[1.0.0]"), ("C", "[1.0.0]")).Build();
        var first = new FakeV3Feed(Rewritten("B"));
        var firstOptions = CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock);
        var before = await CollectorScenario.Collect(requirements, firstOptions);
        Assert.Equal(SearchStatus.Optimal, before.Result.Status);
        Assert.Equal([PackageId.Create("A"), PackageId.Create("B")], before.Result.Graph!.Packages.Select(static package => package.Id));

        // Тот же адрес; версия A 1.0.0 теперь зависит от C. В пределах срока метаданные переиспользуются (T21).
        var within = new FakeV3Feed(Rewritten("C"));
        var kept = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, within, within.SourceConfigs, clock));
        Assert.Equal(0, within.RequestCount(within.RegistrationIndexUrl("nuget.org", "A")));
        Assert.Equal([PackageId.Create("A"), PackageId.Create("B")], kept.Result.Graph!.Packages.Select(static package => package.Id));

        // Срок истёк: registration перечитан, граф — по новым зависимостям, а B больше в графе нет.
        clock.Now = CollectorScenario.Started.AddDays(31);
        var later = new FakeV3Feed(Rewritten("C"));
        var laterOptions = CollectorScenario.Options(directory.CacheRoot, later, later.SourceConfigs, clock);
        var report = await CollectorScenario.Collect(requirements, laterOptions);

        Assert.Equal(1, later.RequestCount(later.RegistrationIndexUrl("nuget.org", "A")));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal([PackageId.Create("A"), PackageId.Create("C")], report.Result.Graph!.Packages.Select(static package => package.Id));
        var metadata = CacheTestRead.Found(CollectorScenario.Open(directory.CacheRoot, laterOptions), later.Source("nuget.org"), "A", One);
        Assert.Equal("C", Assert.IsType<ApplicableDependencyGroup.WithDependencies>(ApplicableGroupSelector.Select(metadata, requirements.TargetFramework).Group).Dependencies.Single().Id.Value);
    }

    // Срок жизни метаданных можно задать; TimeSpan.Zero — перепроверять при каждом collect (принудительное обновление).
    [Fact]
    public async Task A_zero_metadata_lifetime_revalidates_the_metadata_on_every_collect()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = Rewritten("B");
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("B", "[1.0.0]"), ("C", "[1.0.0]")).Build();
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, new FakeV3Feed(repository), new FakeV3Feed(repository).SourceConfigs, clock));

        var feed = new FakeV3Feed(Rewritten("C"));
        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock, metadataTtl: TimeSpan.Zero));

        Assert.Equal(1, feed.RequestCount(feed.RegistrationIndexUrl("nuget.org", "A")));
        Assert.Equal([PackageId.Create("A"), PackageId.Create("C")], report.Result.Graph!.Packages.Select(static package => package.Id));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // Feed снял версию с публикации (listed: false), а flat container её по-прежнему перечисляет: unlisting замечается
    // по сроку жизни метаданных, а не по обновлению списка версий.
    [Fact]
    public async Task An_unlisting_is_noticed_once_the_metadata_lifetime_has_expired()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var listed = new FakeV3Feed(Versions(version => { }));
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, listed, listed.SourceConfigs, clock));

        var unlisted = new FakeV3Feed(Versions(version => version.Listed(false)));
        var options = CollectorScenario.Options(directory.CacheRoot, unlisted, unlisted.SourceConfigs, clock, metadataTtl: TimeSpan.Zero);
        var report = await CollectorScenario.Collect(requirements, options);

        Assert.Equal(2, unlisted.RequestCount(unlisted.RegistrationIndexUrl("nuget.org", "A")));
        Assert.Equal([One], CollectorScenario.Open(directory.CacheRoot, options).GetVersionIndex(unlisted.Source("nuget.org"), PackageId.Create("A"))!.Versions);
        Assert.Equal(new CatalogEntry.Root(PackageId.Create("A"), One, 0), Assert.Single(report.Result.Catalog));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // Часы откатились (поправка времени), и метаданные получены «в будущем» относительно начала запуска: такая метка
    // ничего не доказывает о свежести — даже при нулевом сроке («перепроверять при каждом collect») метаданные
    // запрашиваются заново, и граф строится по новым зависимостям feed'а.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metadata_dated_in_the_future_by_a_clock_that_went_back_are_not_treated_as_fresh(bool zeroLifetime)
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("B", "[1.0.0]"), ("C", "[1.0.0]")).Build();
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, new FakeV3Feed(Rewritten("B")), new FakeV3Feed(Rewritten("B")).SourceConfigs, clock));

        clock.Now = CollectorScenario.Started.AddHours(-1);
        var later = new FakeV3Feed(Rewritten("C"));
        var options = CollectorScenario.Options(directory.CacheRoot, later, later.SourceConfigs, clock, metadataTtl: zeroLifetime ? TimeSpan.Zero : null);
        var report = await CollectorScenario.Collect(requirements, options);

        Assert.Equal(1, later.RequestCount(later.RegistrationIndexUrl("nuget.org", "A")));
        Assert.Equal([PackageId.Create("A"), PackageId.Create("C")], report.Result.Graph!.Packages.Select(static package => package.Id));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // Без срока (Timeout.InfiniteTimeSpan) метаданные не устаревают никогда — исторический режим.
    [Fact]
    public async Task An_infinite_metadata_lifetime_never_requests_the_metadata_again()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = Chain();
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var first = new FakeV3Feed(repository);
        var firstOptions = CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock, metadataTtl: Timeout.InfiniteTimeSpan);
        await CollectorScenario.Collect(requirements, firstOptions);

        clock.Now = CollectorScenario.Started.AddYears(1);
        var later = new FakeV3Feed(repository);
        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, later, later.SourceConfigs, clock, metadataTtl: Timeout.InfiniteTimeSpan));

        Assert.Equal(0, new[] { "A", "B" }.Sum(id => later.RequestCount(later.RegistrationIndexUrl("nuget.org", id))));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // Устаревшие метаданные версии, которая сейчас не нужна (вне рёбер), убираются из кеша, а не перезапрашиваются:
    // поиск не построит по ним устаревший граф и запросит их заново, когда они понадобятся.
    [Fact]
    public async Task Expired_metadata_of_a_version_the_requirements_no_longer_reach_are_dropped_not_requested_again()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var firstRepository = new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p.Versions("1.0.0", "2.0.0"))
            .BuildRepository();
        var first = new FakeV3Feed(firstRepository);
        await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock));
        var dropped = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "u", "1.0.0.json");
        Assert.True(File.Exists(dropped));

        // Ребро сузилось до [2.0.0,) и срок жизни истёк: U 2.0.0 перезапрошена, U 1.0.0 — вне ребра — убрана из кеша.
        clock.Now = CollectorScenario.Started.AddDays(31);
        var laterRepository = new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[2.0.0,)")))
            .Package("U", p => p.Versions("1.0.0", "2.0.0"))
            .BuildRepository();
        var later = new FakeV3Feed(laterRepository);
        var options = CollectorScenario.Options(directory.CacheRoot, later, later.SourceConfigs, clock);
        var report = await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), options);

        Assert.Equal(1, later.RequestCount(later.RegistrationIndexUrl("nuget.org", "U")));
        Assert.False(File.Exists(dropped));
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(new[] { One, Two }, snapshot.GetVersionIndex(later.Source("nuget.org"), U)!.Versions);
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(new SourcedPackageIdentity(later.Source("nuget.org"), U, One)));
        Assert.Equal(clock.Now, CacheTestRead.Found(snapshot, later.Source("nuget.org"), "U", Two).RetrievedAt);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Empty(snapshot.CorruptedFiles);
    }

    // ---- Помощники ----

    private static FixtureRepository Chain() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0"))
            .Package("C", p => p.Version("1.0.0"))
            .BuildRepository();

    // A 1.0.0 → <target> [1.0.0,); B и C по 1.0.0.
    private static FixtureRepository Rewritten(string target) =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn(target, "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0"))
            .Package("C", p => p.Version("1.0.0"))
            .BuildRepository();

    // A 1.0.0 и 2.0.0 с заданным состоянием 2.0.0.
    private static FixtureRepository Versions(Action<VersionBuilder> two) =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0").Version("2.0.0", two)).BuildRepository();
}
