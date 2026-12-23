using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Сквозной программный сценарий задачи 4: requirements → Collector → файловый кеш → FileMetadataSnapshot →
/// SearchResolver — на имитации feeds (<see cref="FakeV3Feed"/>): что записано в кеш, какие запросы ушли, что
/// считает цикл раундов.
/// </summary>
public sealed class CollectorEndToEndTests
{
    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    // ---- Пустой кеш: один источник, один пакет ----

    [Fact]
    public async Task Collect_on_a_fresh_cache_fills_the_cache_and_returns_the_optimal_catalogue()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json"));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options, CancellationToken.None);

        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(
            [new CatalogEntry.Root(PackageId.Create("A"), PackageVersion.Parse("2.10.0"), 0)],
            report.Result.Catalog);
        Assert.Empty(report.Result.Incompleteness);
        Assert.Empty(report.Failures);
        Assert.Empty(report.CorruptedFiles);
    }

    [Fact]
    public async Task The_cache_holds_every_record_kind_and_the_report_quotes_the_snapshot_that_was_searched()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json"));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var source = feed.Source("nuget.org");

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options, CancellationToken.None);

        Assert.Equal(
            [
                "availability/anonymous/nuget.org/a/1.0.0.json",
                "availability/anonymous/nuget.org/a/2.10.0.json",
                "availability/anonymous/nuget.org/a/2.9.0.json",
                "manifest.json",
                "packages/nuget.org/a/1.0.0.json",
                "packages/nuget.org/a/2.10.0.json",
                "packages/nuget.org/a/2.9.0.json",
                "packages/nuget.org/a/index.json",
                "sources/nuget.org.json",
            ],
            directory.FilesUnder(directory.CacheRoot));

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(report.SnapshotId, snapshot.SnapshotId);
        Assert.Equal([source], snapshot.Sources);
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(source));
        var id = PackageId.Create("A");
        Assert.Equal(
            [One, PackageVersion.Parse("2.9.0"), PackageVersion.Parse("2.10.0")],
            snapshot.GetVersionIndex(source, id)!.Versions);
        var metadata = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, id, One))).Metadata;
        Assert.Equal(DependencyGroupSet.NoDependencies(), metadata.DependencyGroups);
        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), metadata.Assets);
        Assert.Equal(ListedStatus.Listed, metadata.Listed);
        Assert.Equal(CollectorScenario.Started, metadata.RetrievedAt);
        Assert.Equal(
            DownloadAvailability.Available(1, 206, CollectorScenario.Started, AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(source, id, PackageVersion.Parse("2.10.0"))));
        Assert.Equal(report.Result, CollectorScenario.Search(snapshot, TestRequirements.Roots(("A", "*")).Build(), options));
    }

    [Fact]
    public async Task The_manifest_lists_the_sources_in_declaration_order_with_priority_and_the_authenticated_flag()
    {
        using var directory = new CacheTestDirectory();
        var repository = TwoFeeds();
        var feed = new FakeV3Feed(repository);
        var sources = new[]
        {
            new SourceConfig("internal", feed.Source("internal").Url, Authenticated: true),
            new SourceConfig("nuget.org", feed.Source("nuget.org").Url, Authenticated: false),
        };
        var options = CollectorScenario.Options(directory.CacheRoot, feed, sources);

        await CollectorScenario.Collect(TestRequirements.Roots(("A", "[1.0.0]")).Build(), options, CancellationToken.None);

        var manifest = File.ReadAllText(Path.Combine(directory.CacheRoot, "manifest.json"));
        Assert.Contains("\"sourcePriority\": \"ExplicitPriority\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"internal\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"authenticated\": true", manifest, StringComparison.Ordinal);
        Assert.True(manifest.IndexOf("\"internal\"", StringComparison.Ordinal) < manifest.IndexOf("\"nuget.org\"", StringComparison.Ordinal), "источники — в порядке объявления");
        Assert.Equal([feed.Source("internal"), feed.Source("nuget.org")], CollectorScenario.Open(directory.CacheRoot, options).Sources);
    }

    // ---- Цикл «собрать недостающее и пересчитать» ----

    [Fact]
    public async Task Each_round_reopens_the_snapshot_so_the_work_of_one_round_is_visible_in_the_next()
    {
        // A → B → C: в первом раунде подтверждается только A, во втором — открытая из него B, в третьем — C.
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Chain());
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options, CancellationToken.None);

        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Equal(3, report.Rounds);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(new AvailabilityCounts(3, 0, 0), report.Availability);
        Assert.Equal(
            [new CatalogEntry.Root(PackageId.Create("A"), One, 0)],
            report.Result.Catalog);
        Assert.Equal(
            new[] { "A", "B", "C" },
            report.Result.Graph!.Packages.Select(static package => package.Id.Value).ToArray());
        Assert.All(report.Result.Graph.Packages, static package => Assert.True(package.Availability.IsConfirmed));
    }

    [Fact]
    public async Task The_final_search_runs_on_a_freshly_opened_snapshot()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json"));
        var clock = new FakeClock(CollectorScenario.Started);
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options, CancellationToken.None);

        // Идентификатор итогового snapshot — по файлам, записанным в последнем раунде: отчёт ссылается на открытый
        // заново snapshot, а не на тот, по которому планировалась работа.
        Assert.Equal(CollectorScenario.Open(directory.CacheRoot, options).SnapshotId, report.SnapshotId);
        Assert.Equal(CollectorScenario.Started, clock.Now);
    }

    // ---- Метаданные: раскладки registration, unlisted, отсутствие в registration ----

    [Theory]
    [InlineData(RegistrationLayout.InlineItems)]
    [InlineData(RegistrationLayout.LeafDocuments)]
    [InlineData(RegistrationLayout.CatalogDocuments)]
    public async Task The_collected_metadata_do_not_depend_on_the_registration_layout_of_the_feed(RegistrationLayout layout)
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(GroupsRepository()) { Layout = layout };
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var requirements = TestRequirements.Roots(("P", "*")).Build();

        var report = await CollectorScenario.Collect(requirements, options, CancellationToken.None);
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        var metadata = Assert.IsType<PackageVersionMetadataState.Found>(
            snapshot.GetVersionMetadata(new SourcedPackageIdentity(feed.Source("nuget.org"), PackageId.Create("P"), One))).Metadata;
        var groups = Assert.IsType<DependencyGroupSet.Known>(metadata.DependencyGroups);
        Assert.Equal(2, groups.Groups.Count);
        Assert.Equal("B", Assert.IsType<ApplicableDependencyGroup.WithDependencies>(ApplicableGroupSelector.Select(
            metadata, TargetFrameworks.ParseInput("net8.0")).Group).Dependencies.Single().Id.Value);
        Assert.Equal("C", Assert.IsType<ApplicableDependencyGroup.WithDependencies>(ApplicableGroupSelector.Select(
            metadata, TargetFrameworks.ParseInput("net6.0")).Group).Dependencies.Single().Id.Value);
        Assert.Equal(
            [new CatalogEntry.Root(PackageId.Create("P"), One, 0)],
            report.Result.Catalog);
        Assert.Contains(report.Result.Graph!.Packages, static package => package.Id.Value == "B");
    }

    [Fact]
    public async Task An_unlisted_version_keeps_its_metadata_file_but_stays_out_of_the_index()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Package("A", p => p.Versions("1.0.0", "2.0.0", "3.0.0").Version("2.0.0", v => v.Listed(false)))
            .BuildRepository());
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var source = feed.Source("nuget.org");
        var id = PackageId.Create("A");

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options, CancellationToken.None);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal([One, PackageVersion.Parse("3.0.0")], snapshot.GetVersionIndex(source, id)!.Versions);
        var unlisted = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, id, PackageVersion.Parse("2.0.0")))).Metadata;
        Assert.Equal(ListedStatus.Unlisted, unlisted.Listed);
        Assert.Equal(
            DownloadAvailability.NotChecked(AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(source, id, PackageVersion.Parse("2.0.0"))));
        Assert.Empty(feed.RequestsTo(feed.ContentUrl("nuget.org", "A", "2.0.0")));
        // Метаданные unlisted-версии получены: клиент запрашивает registration index по одному разу на версию.
        Assert.Equal(3, feed.RequestCount(feed.RegistrationIndexUrl("nuget.org", "A")));
        Assert.Equal(new CatalogEntry.Root(id, PackageVersion.Parse("3.0.0"), 0), Assert.Single(report.Result.Catalog));
        Assert.Equal(new AvailabilityCounts(2, 0, 0), report.Availability);
    }

    [Fact]
    public async Task A_version_that_the_feed_lists_but_does_not_register_is_excluded_and_reported()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Package("A", p => p.Versions("1.0.0", "2.0.0"))
            .BuildRepository());
        feed.WithoutRegistration("nuget.org", "A", "2.0.0");
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var source = feed.Source("nuget.org");
        var id = PackageId.Create("A");

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options, CancellationToken.None);

        Assert.Equal([One], CollectorScenario.Open(directory.CacheRoot, options).GetVersionIndex(source, id)!.Versions);
        var failure = Assert.Single(report.Failures);
        // Версии нет в документе registration (HTTP 200): итог — подтверждённое отсутствие ресурса этой версии.
        Assert.Equal((CollectStage.VersionMetadata, "NotFound", 200, 1), (failure.Stage, failure.Reason, failure.HttpStatus, failure.Attempts));
        Assert.Equal((source, id, PackageVersion.Parse("2.0.0")), (failure.Source, failure.Package, failure.Version));
        Assert.Equal(new CatalogEntry.Root(id, One, 0), Assert.Single(report.Result.Catalog));
    }

    // ---- Помощники ----

    // A 1.0.0 → B 1.0.0 → C 1.0.0: цепочка глубины три.
    private static FixtureRepository Chain() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0"))
            .BuildRepository();

    // P 1.0.0 с группами net6.0 → C и net8.0 → B; B и C по 1.0.0.
    private static FixtureRepository GroupsRepository() =>
        new SnapshotBuilder("net8.0")
            .Package("P", p => p.Version("1.0.0", v => v.Group("net8.0").DependsOn("B", "[1.0.0,)").Group("net6.0").DependsOn("C", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0"))
            .Package("C", p => p.Version("1.0.0"))
            .BuildRepository();

    // internal (высокий приоритет) и nuget.org; A 1.0.0 в обоих с разными зависимостями.
    private static FixtureRepository TwoFeeds() =>
        new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p
                .From("internal", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("B", "[1.0.0,)")))
                .From("nuget.org", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("C", "[1.0.0,)"))))
            .Package("B", p => p.Version("1.0.0"))
            .Package("C", p => p.Version("1.0.0"))
            .BuildRepository();
}
