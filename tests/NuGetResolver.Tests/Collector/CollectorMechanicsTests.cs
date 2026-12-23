using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Механика сбора (задача 4, этап 3), от которой зависит честность отчёта и экономность запросов: что считается
/// запросом, что попадает в счётчики доступности, что перепроверивается и что переписывается в кеше.
/// </summary>
public sealed class CollectorMechanicsTests
{
    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageVersion Two = PackageVersion.Parse("2.0.0");

    // ---- Запросы по видам ----

    [Fact]
    public async Task Requests_are_counted_per_http_request_including_retries_the_plain_get_fallback_and_redirects()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Versions("1.0.0"));
        var content = feed.ContentUrl("nuget.org", "A", "1.0.0");
        var moved = "https://api.nuget.org/moved/a/index.json";

        // Список версий — 503, затем перенаправление на другой адрес; содержимое — 503, отказ от Range, обычный GET.
        feed.OnGet(feed.FlatIndexUrl("nuget.org", "A"), FakeResponse.Status(503), FakeResponse.Redirect(301, moved));
        feed.OnGet(moved, FakeResponse.Json(200, """{"versions":["1.0.0"]}"""));
        feed.OnGet(content, FakeResponse.Status(503), FakeResponse.Status(416), FakeResponse.Package(200));

        var report = await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, feed));

        Assert.Equal(new RequestCounts(1, 4, 3), report.Requests);
        Assert.Equal(feed.Count, report.Requests.Total);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        var availability = CollectorScenario.Open(directory.CacheRoot, Options(directory.CacheRoot, feed)).GetAvailability(Identity(feed, One));
        Assert.Equal(DownloadAvailability.Available(3, 200, CollectorScenario.Started, AccessContext.Anonymous), availability);
    }

    // ---- Счётчики доступности ----

    [Fact]
    public async Task Availability_counts_cover_the_candidate_versions_of_every_collected_package_in_every_source()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p
                .From("internal", block => block.Version("1.0.0").Version("2.0.0", v => v.Unavailable(403)))
                .From("nuget.org", block => block.Version("0.9.0").Version("1.0.0").Version("3.0.0", v => v.AvailabilityUnknown(AvailabilityReason.ProtocolError))))
            .Package("T", p => p.Version("1.0.0"))
            .BuildRepository());
        var source = feed.Source("internal");
        var id = PackageId.Create("A");

        var report = await CollectorScenario.Collect(
            TestRequirements.Roots(("A", "[1.0.0,)"), ("T", "*")).Build(),
            Options(directory.CacheRoot, feed));

        // Пять версий-кандидатов: A 1.0.0 в обоих feeds и T доступны, A 2.0.0 (internal) недоступна, A 3.0.0
        // (nuget.org) не подтверждена; A 0.9.0 вне диапазона root не кандидат и не считается.
        var snapshot = CollectorScenario.Open(directory.CacheRoot, Options(directory.CacheRoot, feed));
        Assert.Equal(new AvailabilityCounts(3, 1, 1), report.Availability);
        Assert.Equal(5, report.Availability.Total);
        Assert.Equal(AvailabilityStatus.Available, snapshot.GetAvailability(new SourcedPackageIdentity(source, id, One)).Status);
        Assert.Equal(AvailabilityStatus.Unavailable, snapshot.GetAvailability(new SourcedPackageIdentity(source, id, Two)).Status);
        Assert.Equal(AvailabilityStatus.Unknown, snapshot.GetAvailability(new SourcedPackageIdentity(feed.Source("nuget.org"), id, PackageVersion.Parse("3.0.0"))).Status);
    }

    [Fact]
    public async Task The_index_is_written_only_after_the_metadata_of_its_versions()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Versions("1.0.0", "2.0.0"));
        var registration = feed.RegistrationIndexUrl("nuget.org", "A");
        var requests = 0;

        // Второй запрос registration (метаданные версии 2.0.0) зависает до отмены.
        var transport = new CollectorScenario.HoldingTransport(feed, request => request.Uri.AbsoluteUri == registration && Interlocked.Increment(ref requests) == 2);
        var cancellation = new CancellationTokenSource();
        var options = CollectorScenario.Options(directory.CacheRoot, transport, feed.SourceConfigs);
        var collecting = CollectorScenario.Collect(RootA(), options, cancellation.Token);
        await transport.Entered.WaitAsync(TimeSpan.FromSeconds(30));

        // Пока метаданные перечисленных версий не получены, индекс не записан — иначе он назвал бы версию, у которой
        // неизвестно, опубликована ли она.
        Assert.True(File.Exists(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "1.0.0.json")), "метаданные первой версии уже записаны");
        Assert.False(File.Exists(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "index.json")), "индекс пишется после метаданных");

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collecting);
        Assert.False(File.Exists(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "index.json")));
    }

    // ---- Перепроверка записей ----

    [Theory]
    [InlineData("metadata", "packages/nuget.org/u/1.0.0.json", 0)]
    [InlineData("availability", "availability/anonymous/nuget.org/u/1.0.0.json", 1)]
    [InlineData("index", "packages/nuget.org/u/index.json", 0)]
    [InlineData("source-state", "sources/nuget.org.json", 0)]
    public async Task A_corrupted_record_is_recollected_and_the_final_snapshot_is_clean(string record, string path, int expectedProbes)
    {
        using var directory = new CacheTestDirectory();
        var repository = Transitive();
        var first = new FakeV3Feed(repository);
        var requirements = TestRequirements.Roots(("T", "*")).Build();
        await CollectorScenario.Collect(requirements, Options(directory.CacheRoot, first));
        File.WriteAllText(Path.Combine(directory.CacheRoot, path), "{ \"broken\": ");
        var feed = new FakeV3Feed(repository);

        var report = await CollectorScenario.Collect(requirements, Options(directory.CacheRoot, feed));

        Assert.Empty(report.CorruptedFiles);
        Assert.Empty(report.Failures);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        var snapshot = CollectorScenario.Open(directory.CacheRoot, Options(directory.CacheRoot, feed));
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(feed.Source("nuget.org")));
        Assert.Equal([One], snapshot.GetVersionIndex(feed.Source("nuget.org"), PackageId.Create("U"))!.Versions);
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(feed.Source("nuget.org"), PackageId.Create("U"), One)).IsConfirmed);

        // Повторно запрашивается только повреждённое: запись проверки — новой пробой, остальное — новыми запросами
        // service index и списков версий, которые идут при каждом collect.
        var probes = feed.RequestUrls.Count(static url => url.EndsWith(".nupkg", StringComparison.Ordinal));
        Assert.True(probes == expectedProbes, $"Повторно запрошено проб: {probes}, ожидалось {expectedProbes} (запись {record}).");
    }

    [Fact]
    public async Task A_state_record_with_an_invalid_source_name_does_not_break_the_collect_and_is_repaired()
    {
        using var directory = new CacheTestDirectory();
        var repository = Transitive();
        var requirements = TestRequirements.Roots(("T", "*")).Build();
        await CollectorScenario.Collect(requirements, Options(directory.CacheRoot, new FakeV3Feed(repository)));
        var path = Path.Combine(directory.CacheRoot, "sources", "nuget.org.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"name\": \"nuget.org\"", "\"name\": \" nuget.org\"", StringComparison.Ordinal));

        // Повреждённая запись (недопустимое имя источника) — не сырое исключение: collect открывает кеш, перезаписывает
        // запись состоянием своего запроса и доводит сбор до конца.
        var feed = new FakeV3Feed(repository);
        var options = Options(directory.CacheRoot, feed);
        var report = await CollectorScenario.Collect(requirements, options);

        Assert.Empty(report.CorruptedFiles);
        Assert.Equal(SourceState.IsAvailable(), CollectorScenario.Open(directory.CacheRoot, options).GetSourceState(feed.Source("nuget.org")));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // Ссылка на месте каталога записей пакета: сбор ничего не пишет за пределами корня кеша, называет повреждение и
    // не выдаёт доказанного итога по данным, которых не видит.
    [SymlinkFact]
    public async Task T23_A_collect_over_a_cache_with_a_symlink_in_the_place_of_records_writes_nothing_outside_and_reports_the_damage()
    {
        using var directory = new CacheTestDirectory();
        var repository = Versions("1.0.0");
        await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, new FakeV3Feed(repository)));
        var outside = Path.Combine(directory.TestRoot, "outside");
        Directory.CreateDirectory(outside);
        var package = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a");
        Directory.Delete(package, recursive: true);
        Directory.CreateSymbolicLink(package, outside);

        var feed = new FakeV3Feed(repository);
        var options = Options(directory.CacheRoot, feed);
        var report = await CollectorScenario.Collect(RootA(), options);

        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.Contains("packages/nuget.org/a", report.CorruptedFiles);
        Assert.Contains(report.Failures, static failure => failure.Reason == "CacheWriteFailed");
        Assert.NotEqual(SearchStatus.Optimal, report.Result.Status);
        Assert.NotEqual(SearchStatus.Unsatisfiable, report.Result.Status);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.Null(CollectorScenario.Open(directory.CacheRoot, options).GetVersionIndex(feed.Source("nuget.org"), PackageId.Create("A")));
    }

    [Fact]
    public async Task A_corrupted_record_outside_the_reachable_graph_is_reported_and_left_alone()
    {
        using var directory = new CacheTestDirectory();
        var repository = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0"))
            .Package("Z", p => p.Version("1.0.0"))
            .BuildRepository();
        var first = new FakeV3Feed(repository);
        await CollectorScenario.Collect(
            TestRequirements.Roots(("A", "*"), ("Z", "*")).Build(),
            Options(directory.CacheRoot, first));
        File.WriteAllText(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "z", "1.0.0.json"), "{ \"broken\": ");

        // Теперь нужен только A: пакет Z вне графа, его повреждённая запись не пересобирается, но отчёт её называет.
        var feed = new FakeV3Feed(repository);
        var report = await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, feed));

        Assert.Equal(["packages/nuget.org/z/1.0.0.json"], report.CorruptedFiles);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.False(feed.WasRequested("nuget.org", "Z"));
    }

    // ---- Prerelease ----

    [Fact]
    public async Task Prerelease_versions_are_not_probed_under_the_disallowing_policy()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Prereleases());

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), Options(directory.CacheRoot, feed));

        // Обоснованное отсечение кандидатов: prerelease при запрещающей политике не выбирается ни как root, ни как
        // зависимость, ни как pin — её метаданные и содержимое не запрашиваются, в индексе она остаётся.
        Assert.Equal(new RequestCounts(1, 2, 1), report.Requests);
        Assert.Equal(1, feed.RequestCount(feed.RegistrationIndexUrl("nuget.org", "A")));
        Assert.Equal(0, feed.RequestCount(feed.ContentUrl("nuget.org", "A", "2.0.0-beta.1")));
        Assert.Equal([new CatalogEntry.Root(PackageId.Create("A"), One, 0)], report.Result.Catalog);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        var snapshot = CollectorScenario.Open(directory.CacheRoot, Options(directory.CacheRoot, feed));
        Assert.Equal([One, PackageVersion.Parse("2.0.0-beta.1")], snapshot.GetVersionIndex(feed.Source("nuget.org"), PackageId.Create("A"))!.Versions);
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(Identity(feed, PackageVersion.Parse("2.0.0-beta.1"))));
    }

    [Theory]
    [InlineData("[2.0.0,3.0.0)", null)]
    [InlineData("*", "[2.0.0,3.0.0)")]
    public async Task Versions_of_a_root_outside_its_own_ranges_are_listed_but_not_collected_until_they_matter(string range, string? constraint)
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Versions("1.0.0", "2.0.0", "3.0.0"));
        var three = PackageVersion.Parse("3.0.0");
        var source = feed.Source("nuget.org");
        var id = PackageId.Create("A");

        // Собственный диапазон root (пересечение обеих секций) отсекает 1.0.0 и 3.0.0: pin на root невозможен, вне
        // диапазона версия не выбирается никогда.
        var builder = TestRequirements.Roots(("A", range));
        if (constraint is not null)
        {
            builder.WithConstraint("A", constraint);
        }

        var report = await CollectorScenario.Collect(builder.Build(), Options(directory.CacheRoot, feed));

        Assert.Equal(new RequestCounts(1, 2, 1), report.Requests);
        Assert.Equal([One, Two, three], CollectorScenario.Open(directory.CacheRoot, Options(directory.CacheRoot, feed)).GetVersionIndex(source, id)!.Versions);
        Assert.Equal([new CatalogEntry.Root(id, Two, 0)], report.Result.Catalog);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);

        // Требования расширились — недостающие версии собираются тем же кешем.
        var later = new FakeV3Feed(Versions("1.0.0", "2.0.0", "3.0.0"));
        var expanded = await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, later));

        Assert.Equal(new RequestCounts(1, 3, 2), expanded.Requests);
        Assert.Equal([new CatalogEntry.Root(id, three, 0)], expanded.Result.Catalog);
        Assert.Equal(SearchStatus.Optimal, expanded.Result.Status);
    }

    [Fact]
    public async Task Only_the_versions_a_transitive_package_is_reached_with_are_collected_until_the_requirements_reach_the_others()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var builder = new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[2.0.0,)")).Version("2.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p.Versions("1.0.0", "2.0.0", "3.0.0"));
        var requirements = TestRequirements.Roots(("T", "[1.0.0]")).Build();
        var first = new FakeV3Feed(builder.BuildRepository());
        var id = PackageId.Create("U");

        // Прогрессивный сбор (ТЗ §9.1 п. 2: метаданные конкретных версий — по необходимости): обе версии root —
        // кандидаты на выбор, а у транзитивного U запрашиваются только версии в диапазоне ребра, по которому он
        // достигнут; 1.0.0 выбирается разве что pin'ом, который обязан удовлетворять тому же ребру фиксированного root.
        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock));
        var options = CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock);
        var source = first.Source("nuget.org");
        Assert.Equal(2, first.RequestCount(first.RegistrationIndexUrl("nuget.org", "U")));
        Assert.Equal(1, first.RequestCount(first.RegistrationIndexUrl("nuget.org", "T")));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Empty(report.Result.Incompleteness);
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal([One, Two, PackageVersion.Parse("3.0.0")], snapshot.GetVersionIndex(source, id)!.Versions);
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, id, One)));
        Assert.True(CacheTestRead.Found(snapshot, source, "U", PackageVersion.Parse("3.0.0")).DependencyGroups is DependencyGroupSet.Known);
        Assert.Equal(new AvailabilityCounts(3, 0, 1), report.Availability);

        // Требования дошли до версии 2.0.0 root — её ребро допускает и U 1.0.0: тот же кеш до собирает недостающее.
        var later = new FakeV3Feed(builder.BuildRepository());
        var expanded = await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), CollectorScenario.Options(directory.CacheRoot, later, later.SourceConfigs, clock));

        Assert.Equal(new[] { One, Two, PackageVersion.Parse("3.0.0") }, CollectorScenario.Open(directory.CacheRoot, options).GetVersionIndex(source, id)!.Versions);
        Assert.Equal(SearchStatus.Optimal, expanded.Result.Status);
        Assert.True(CacheTestRead.Found(CollectorScenario.Open(directory.CacheRoot, options), source, "U", One).DependencyGroups is DependencyGroupSet.Known);
        Assert.Contains(later.RequestLog, line => line.EndsWith("/u/1.0.0/u.1.0.0.nupkg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Prerelease_versions_are_probed_when_the_policy_allows_them()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Prereleases());

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(prerelease: PrereleasePolicy.Allowed), Options(directory.CacheRoot, feed));

        Assert.Equal(new RequestCounts(1, 3, 2), report.Requests);
        Assert.Equal([new CatalogEntry.Root(PackageId.Create("A"), PackageVersion.Parse("2.0.0-beta.1"), 0)], report.Result.Catalog);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // ---- Диапазоны записи ----

    [Fact]
    public async Task Probes_cover_every_listed_version_within_the_ranges_of_the_entry_not_only_the_reported_one()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Versions("1.0.0", "2.0.0"));

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "[1.0.0,)")).Build(), Options(directory.CacheRoot, feed));

        // Диапазон записи покрывает обе версии — подтверждены обе, хотя выбрана одна.
        Assert.Equal(new RequestCounts(1, 3, 2), report.Requests);
        Assert.Equal(1, feed.RequestCount(feed.ContentUrl("nuget.org", "A", "1.0.0")));
        Assert.Equal(1, feed.RequestCount(feed.ContentUrl("nuget.org", "A", "2.0.0")));
        Assert.Equal(new AvailabilityCounts(2, 0, 0), report.Availability);
    }

    [Fact]
    public async Task Versions_outside_the_ranges_of_the_entry_are_not_probed()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[2.0.0,)")))
            .Package("U", p => p.Versions("1.0.0", "2.0.0"))
            .BuildRepository());

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), Options(directory.CacheRoot, feed));

        Assert.Equal(0, feed.RequestCount(feed.ContentUrl("nuget.org", "U", "1.0.0")));
        Assert.Equal(1, feed.RequestCount(feed.ContentUrl("nuget.org", "U", "2.0.0")));
        Assert.Equal(new AvailabilityCounts(2, 0, 1), report.Availability);
    }

    // ---- Повтор в том же запуске ----

    [Fact]
    public async Task A_version_probed_in_this_run_is_not_probed_again_in_a_later_round()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Transitive());
        var content = feed.ContentUrl("nuget.org", "U", "1.0.0");
        feed.OnGet(content, FakeResponse.Status(503));
        var delay = new FakeDelay();

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), Options(directory.CacheRoot, feed, delay));

        // Неудачная попытка не повторяется в следующих раундах: раундов ровно два (T, затем U), запросов к содержимому
        // U — столько, сколько разрешает политика повторов.
        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Equal(2, report.Rounds);
        Assert.Equal(3, feed.RequestCount(content));
        Assert.Equal(2, delay.Delays.Count);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
    }

    // ---- Пакетный 403 на список версий ----

    // По одному ответу пакетный 403 не отличить от отказа endpoint'а списков целиком (ТЗ §9.5: «если недоступен сам feed
    // либо невозможно подтвердить его работоспособность, не утверждать, что пакет отсутствует»). Здесь internal не отдал
    // ни одного списка — работоспособность не подтверждена, список остаётся неполным, доказанных статусов нет.
    [Fact]
    public async Task A_package_level_403_on_the_version_list_stays_incomplete_while_no_list_of_that_feed_was_read()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("internal", block => block.Version("1.0.0")).From("nuget.org", block => block.Version("1.0.0")))
            .BuildRepository());
        feed.OnGet(feed.FlatIndexUrl("internal", "A"), FakeResponse.Status(403));

        var options = Options(directory.CacheRoot, feed);
        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "[1.0.0]")).Build(), options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        var internalIndex = snapshot.GetVersionIndex(feed.Source("internal"), PackageId.Create("A"));
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(feed.Source("internal")));
        Assert.NotNull(internalIndex);
        Assert.Empty(internalIndex!.Versions);
        Assert.False(internalIndex.Completeness.IsComplete);
        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, internalIndex.Completeness.Reason);
        Assert.Equal(SearchStatus.Feasible, report.Result.Status);
        Assert.Equal(feed.Source("nuget.org"), report.Result.Graph!.Find(PackageId.Create("A"))!.Identity.Source);
        var failure = Assert.Single(report.Failures);
        Assert.Equal((CollectStage.VersionIndex, "Forbidden", 403, 1), (failure.Stage, failure.Reason, failure.HttpStatus, failure.Attempts));
        Assert.Equal(1, feed.RequestCount(feed.FlatIndexUrl("internal", "A")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T27_A_package_level_403_on_the_version_list_of_a_working_feed_marks_the_package_unavailable_for_that_feed(bool transitive)
    {
        using var directory = new CacheTestDirectory();
        var builder = new SnapshotBuilder("net8.0").Source("internal");
        if (transitive)
        {
            builder.Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
                .Package("U", p => p.Version("1.0.0"));
        }
        else
        {
            builder.Source(FixtureDefaults.NuGetOrg)
                .Package("A", p => p.From("internal", block => block.Version("1.0.0")).From("nuget.org", block => block.Version("1.0.0")))
                .Package("B", p => p.Version("1.0.0"));
        }

        var feed = new FakeV3Feed(builder.BuildRepository());
        var blocked = PackageId.Create(transitive ? "U" : "A");
        feed.OnGet(feed.FlatIndexUrl("internal", blocked.Value), FakeResponse.Status(403));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var source = feed.Source("internal");

        // Список другого пакета того же feed прочитан — endpoint работоспособен, и 403 относится к пакету: он
        // подтверждённо недоступен в этом feed при текущем контексте доступа, кандидат исключается для feed, сбор
        // продолжается, рассматриваются альтернативные источники (ТЗ §9.5, §13 T27).
        var requirements = transitive
            ? TestRequirements.Roots(("T", "*")).Build()
            : TestRequirements.Roots(("A", "[1.0.0]"), ("B", "*")).Build();
        var report = await CollectorScenario.Collect(requirements, options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        var index = snapshot.GetVersionIndex(source, blocked);
        Assert.NotNull(index);
        Assert.Empty(index!.Versions);
        Assert.Equal(Completeness.Complete, index.Completeness);
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(source));
        var failure = Assert.Single(report.Failures);
        Assert.Equal((CollectStage.VersionIndex, blocked, "Forbidden", 403, 1), (failure.Stage, failure.Package, failure.Reason, failure.HttpStatus, failure.Attempts));
        Assert.Equal(1, feed.RequestCount(feed.FlatIndexUrl("internal", blocked.Value)));
        if (!transitive)
        {
            // Список B того же источника прочитан после 403 — работоспособность подтверждена без запроса-свидетеля.
            Assert.Equal(1, feed.RequestCount(feed.FlatIndexUrl("internal", "B")));
        }

        if (transitive)
        {
            // Единственный источник: все версии U подтверждённо недоступны в нём — разрешение невозможно (доказано).
            Assert.Equal(SearchStatus.Unsatisfiable, report.Result.Status);
            Assert.Null(report.Result.Graph);
            Assert.Empty(report.Result.Incompleteness);
        }
        else
        {
            Assert.Equal(SearchStatus.Optimal, report.Result.Status);
            Assert.Equal(feed.Source("nuget.org"), report.Result.Graph!.Find(blocked)!.Identity.Source);
            Assert.Empty(report.Result.Incompleteness);
        }
    }

    // Доступ к feed'у потерян посреди запуска (истёкший токен отвечает 403 на всё): список B прочитан ДО 403, а после
    // 403 источник не отдаёт ни одного списка — в том числе повторный запрос списка-свидетеля. Успех, предшествовавший
    // 403, ничего не доказывает: работоспособность после 403 не подтверждена, и это неполнота, а не доказанное
    // «пакета нет» (ТЗ §9.5: «если … невозможно подтвердить его работоспособность, не утверждать, что пакет отсутствует»).
    [Fact]
    public async Task A_403_after_which_the_feed_served_no_list_is_incomplete_data_even_though_a_list_was_read_before()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0"))
            .BuildRepository());
        feed.OnGet(feed.FlatIndexUrl("internal", "B"), FakeResponse.Json(200, """{"versions":["1.0.0"]}"""), FakeResponse.Status(403));
        feed.OnGet(feed.FlatIndexUrl("internal", "A"), FakeResponse.Status(403));
        var options = Options(directory.CacheRoot, feed);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("B", "*")).Build(), options);

        var index = CollectorScenario.Open(directory.CacheRoot, options).GetVersionIndex(feed.Source("internal"), PackageId.Create("A"));
        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.NotNull(index);
        Assert.Empty(index!.Versions);
        Assert.Equal((false, MetadataUnavailableReason.SourceAccessDenied), (index.Completeness.IsComplete, index.Completeness.Reason));

        // Список B запрошен дважды: прочитан до 403 и перезапрошен свидетелем после него; обе неудачи 403 — в отчёте.
        Assert.Equal(2, feed.RequestCount(feed.FlatIndexUrl("internal", "B")));
        Assert.Equal(
            [("A", 403), ("B", 403)],
            [.. report.Failures.Select(failure => (failure.Package!.Value, failure.HttpStatus))]);
        Assert.All(report.Failures, failure => Assert.Equal((CollectStage.VersionIndex, "Forbidden", 1), (failure.Stage, failure.Reason, failure.Attempts)));
    }

    // 403 пришёлся на последний список источника в замыкании: работоспособность после него подтверждается одним
    // повторным запросом уже прочитанного списка того же источника (свидетель) — единственный лишний запрос за запуск,
    // и исход не зависит от того, в каком порядке завершались запросы.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_403_on_the_last_list_of_a_feed_is_confirmed_by_one_re_read_of_a_list_the_feed_served(int maxParallelism)
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("internal", block => block.Version("1.0.0")))
            .Package("B", p => p.From("internal", block => block.Version("1.0.0")).From("nuget.org", block => block.Version("1.0.0")))
            .BuildRepository());
        feed.OnGet(feed.FlatIndexUrl("internal", "B"), FakeResponse.Status(403));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, maxParallelism: maxParallelism);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*"), ("B", "[1.0.0]")).Build(), options);

        var index = CollectorScenario.Open(directory.CacheRoot, options).GetVersionIndex(feed.Source("internal"), PackageId.Create("B"));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(feed.Source("internal"), report.Result.Graph!.Find(PackageId.Create("A"))!.Identity.Source);
        Assert.Equal(feed.Source("nuget.org"), report.Result.Graph.Find(PackageId.Create("B"))!.Identity.Source);
        Assert.Equal(Completeness.Complete, index!.Completeness);
        Assert.Empty(index.Versions);
        Assert.Equal(1, feed.RequestCount(feed.FlatIndexUrl("internal", "B")));

        // Последовательно список A прочитан до 403 — свидетель нужен; параллельно — только если A завершился раньше 403.
        var witnesses = feed.RequestCount(feed.FlatIndexUrl("internal", "A")) - 1;
        Assert.InRange(witnesses, 0, 1);
        Assert.True(maxParallelism != 1 || witnesses == 1, "последовательно свидетель обязателен");
    }

    // Устаревшие метаданные убираются из кеша тем же правилом, что и запись: через ссылку-каталог удаление не идёт.
    [SymlinkFact]
    public async Task Expired_metadata_behind_a_symlinked_directory_are_not_deleted_outside_the_cache()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        await CollectorScenario.Collect(
            TestRequirements.Roots(("T", "*")).Build(),
            Options(directory.CacheRoot, new FakeV3Feed(Edge("U", "[1.0.0,)"))));
        var package = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "u");
        var outside = Path.Combine(directory.TestRoot, "outside-packages");
        Directory.Move(package, outside);
        Directory.CreateSymbolicLink(package, outside);
        var before = directory.TreeImage(outside);

        // Ребро сузилось, срок жизни метаданных истёк: U 1.0.0 не нужна, её метаданные подлежали удалению.
        clock.Now = CollectorScenario.Started.AddHours(25);
        var feed = new FakeV3Feed(Edge("U", "[2.0.0,)"));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock);
        var report = await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), options);

        Assert.Equal(before, directory.TreeImage(outside));
        Assert.Contains(report.Failures, static failure => failure.Reason == "CacheWriteFailed" && failure.Package?.Value == "U");
        Assert.Contains("packages/nuget.org/u", report.CorruptedFiles);
        Assert.NotEqual(SearchStatus.Optimal, report.Result.Status);
    }

    // 403 на каждом списке feed — работоспособность endpoint'а не подтверждена: неполнота, а не «пакетов нет».
    [Fact]
    public async Task A_403_on_every_version_list_of_a_feed_is_incomplete_data_not_proven_absence()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Package("A", p => p.Version("1.0.0"))
            .Package("B", p => p.Version("1.0.0"))
            .BuildRepository());
        feed.OnGet(feed.FlatIndexUrl("internal", "A"), FakeResponse.Status(403));
        feed.OnGet(feed.FlatIndexUrl("internal", "B"), FakeResponse.Status(403));

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*"), ("B", "*")).Build(), Options(directory.CacheRoot, feed));

        Assert.Equal(SourceState.IsAvailable(), CollectorScenario.Open(directory.CacheRoot, Options(directory.CacheRoot, feed)).GetSourceState(feed.Source("internal")));
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.Equal(2, report.Failures.Count);
        Assert.Contains(report.Result.Incompleteness, static item => item.Kind == IncompletenessKind.VersionListIncomplete && item.Diagnostic.MetadataReason == MetadataUnavailableReason.SourceAccessDenied);
    }

    // ---- Манифест и источники ----

    [Fact]
    public async Task The_manifest_is_rewritten_with_the_current_sources_and_the_data_of_a_removed_source_is_no_longer_read()
    {
        using var directory = new CacheTestDirectory();
        var repository = new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("internal", block => block.Version("1.0.0")).From("nuget.org", block => block.Version("1.0.0")))
            .BuildRepository();
        var first = new FakeV3Feed(repository);
        await CollectorScenario.Collect(RootA(), CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs));
        var internalFile = Path.Combine(directory.CacheRoot, "packages", "internal", "a", "1.0.0.json");
        Assert.True(File.Exists(internalFile));

        // Второй запуск: internal исключён из настроек.
        var feed = new FakeV3Feed(repository);
        var publicOnly = feed.SourceConfigs.Where(static source => source.Name == FixtureDefaults.NuGetOrg).ToArray();
        var options = CollectorScenario.Options(directory.CacheRoot, feed, publicOnly);
        var report = await CollectorScenario.Collect(RootA(), options);

        Assert.Equal([feed.Source("nuget.org")], CollectorScenario.Open(directory.CacheRoot, options).Sources);
        Assert.Equal([feed.Source("nuget.org")], report.Sources.Select(static source => source.Source.ToSource()).ToArray());
        Assert.Equal(new RequestCounts(1, 1, 0), report.Requests);
        Assert.True(File.Exists(internalFile), "данные прежнего источника не удаляются — они лишь не читаются");
        Assert.Equal(feed.Source("nuget.org"), report.Result.Graph!.Find(PackageId.Create("A"))!.Identity.Source);
    }

    // ---- Поисковые настройки ----

    [Fact]
    public async Task The_intermediate_and_the_final_search_use_the_given_search_options()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Versions("1.0.0", "2.0.0"));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, searchOptions: new SearchOptions(maxStates: 1));

        var report = await CollectorScenario.Collect(RootA(), options);

        Assert.Equal(1, report.Result.Statistics.MaxStates);
        Assert.Equal(CollectorScenario.Search(CollectorScenario.Open(directory.CacheRoot, options), RootA(), options), report.Result);
    }

    // ---- Помощники ----

    private static Requirements RootA() => TestRequirements.Roots(("A", "*")).Build();

    // T 1.0.0 → U <range>; U 1.0.0 и 2.0.0.
    private static FixtureRepository Edge(string dependency, string range) =>
        new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn(dependency, range)))
            .Package(dependency, p => p.Versions("1.0.0", "2.0.0"))
            .BuildRepository();

    private static SourcedPackageIdentity Identity(FakeV3Feed feed, PackageVersion version) =>
        new(feed.Source("nuget.org"), PackageId.Create("A"), version);

    private static CollectorOptions Options(string cacheRoot, FakeV3Feed feed, FakeDelay? delay = null) =>
        CollectorScenario.Options(cacheRoot, feed, feed.SourceConfigs, delay: delay);

    // A с перечисленными версиями.
    private static FixtureRepository Versions(params string[] versions) =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Versions(versions)).BuildRepository();

    // A: 1.0.0 и 2.0.0-beta.1.
    private static FixtureRepository Prereleases() => Versions("1.0.0", "2.0.0-beta.1");

    // T 1.0.0 → U [1.0.0,); U 1.0.0.
    private static FixtureRepository Transitive() =>
        new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p.Version("1.0.0"))
            .BuildRepository();
}
