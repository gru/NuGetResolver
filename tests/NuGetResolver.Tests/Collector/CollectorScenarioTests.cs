using NuGet.Frameworks;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Сценарии ТЗ §13 на уровне Collector'а (задача 4, этап 3): сквозной прогон «requirements → Collector → кеш →
/// snapshot → SearchResolver» на имитации feeds. Сетевая часть сценариев T27–T34 и T39 на уровне HTTP — этап 2,
/// хранение их записей — этап 1; здесь закреплено, что сбор превращает ответы feeds в честный итог: выбранное
/// допустимо, недостающее названо, доказанные статусы не присваиваются без данных.
/// </summary>
public sealed class CollectorScenarioTests
{
    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageVersion Two = PackageVersion.Parse("2.0.0");

    // ---- T04: constraint-only отсутствует в графе ----

    [Fact]
    public async Task T04_A_constraint_only_package_absent_from_every_feed_is_never_requested_and_stays_out_of_the_catalogue()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t04-constraint-only-absent.json"));
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("C", "[1.0.0,)")).Build();

        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal([new CatalogEntry.Root(PackageId.Create("A"), One, 0)], report.Result.Catalog);
        Assert.Equal([PackageId.Create("A")], Ids(report));
        Assert.False(feed.WasRequestedAnywhere("C"));
        Assert.Empty(report.Failures);
        Assert.False(Directory.Exists(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "c")));
    }

    [Fact]
    public async Task T04_A_constraint_only_package_is_requested_only_because_it_actually_appears_in_the_graph()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0"))
            .BuildRepository());
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("C", "[1.0.0,)")).Build();

        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal([new CatalogEntry.Root(PackageId.Create("A"), One, 0)], report.Result.Catalog);
        Assert.Equal([PackageId.Create("A"), PackageId.Create("C")], Ids(report));
        Assert.Equal(3, feed.PackageRequestCount("nuget.org", "C"));
    }

    // ---- T15: группы по TFM ----

    [Theory]
    [InlineData("net6.0", "X6")]
    [InlineData("net8.0", "X8")]
    [InlineData("net10.0", "X10")]
    public async Task T15_The_traversal_follows_the_group_of_the_target_tfm_while_the_cache_stores_the_groups_of_every_tfm(string targetFramework, string expectedDependency)
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t15-groups-per-tfm.json"));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var requirements = TestRequirements.Roots(("P", "*"), ("L", "*")).Build(targetFramework: targetFramework);

        var report = await CollectorScenario.Collect(requirements, options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        var source = feed.Source("nuget.org");
        var p = Metadata(snapshot, source, "P");
        var l = Metadata(snapshot, source, "L");

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(4, Assert.IsType<DependencyGroupSet.Known>(p.DependencyGroups).Groups.Count);
        Assert.Equal(["any", "net472"], Assert.IsType<DependencyGroupSet.Known>(l.DependencyGroups).Groups.Select(static group => group.FrameworkName).Order(StringComparer.Ordinal));
        Assert.Equal(expectedDependency, DependencyOf(p, requirements.TargetFramework));

        // Обход от P идёт по группе целевого TFM: запрошены P, L, XL (группа any) и X{6|8|10}; XS, YL и прочие X — нет.
        Assert.True(feed.WasRequested("nuget.org", expectedDependency));
        Assert.True(feed.WasRequested("nuget.org", "XL"));
        Assert.False(feed.WasRequested("nuget.org", "XS"));
        Assert.False(feed.WasRequested("nuget.org", "YL"));
        Assert.All(new[] { "X6", "X8", "X10" }.Where(id => id != expectedDependency), id => Assert.False(feed.WasRequested("nuget.org", id)));
    }

    // ---- T20: offline-режим ----

    [Theory]
    [InlineData("nothing", IncompletenessKind.IndexNotCollected)]
    [InlineData("index", IncompletenessKind.VersionMetadataMissing)]
    [InlineData("metadata", IncompletenessKind.AvailabilityUnknown)]
    public void T20_Offline_search_on_an_incomplete_cache_names_what_is_missing_and_issues_no_requests(string collected, IncompletenessKind expected)
    {
        using var directory = new CacheTestDirectory();
        var source = CollectorScenario.NuGetOrg;
        var id = PackageId.Create("A");
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(new CacheManifest(CollectorScenario.Started, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(source, 0)]));
        writer.WriteSourceState(source, SourceState.IsAvailable(), CollectorScenario.Started);
        if (collected != "nothing")
        {
            writer.WriteVersionIndex(new PackageVersionIndex(source, id, [One], Completeness.Complete, CollectorScenario.Started));
        }

        if (collected == "metadata")
        {
            writer.WriteVersionMetadata(new PackageVersionMetadata(new SourcedPackageIdentity(source, id, One), DependencyGroupSet.NoDependencies(), new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected)));
        }

        var before = directory.TreeImage(directory.CacheRoot);
        var transport = new FakeTransport();
        var options = CollectorScenario.Options(directory.CacheRoot, transport, [new SourceConfig(source.Name, source.Url, false)]);
        var requirements = TestRequirements.Roots(("A", "*")).Build();

        // Offline-режим: snapshot по политике настроек и поиск — ни одного обращения к транспорту.
        var result = new SearchResolver(CollectorScenario.Open(directory.CacheRoot, options), requirements.TargetFramework, requirements.Prerelease, options.SearchOptions)
            .Search(requirements);

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        var item = Assert.Single(result.Incompleteness);
        Assert.Equal(expected, item.Kind);
        Assert.Equal(id, item.Diagnostic.Package);
        Assert.True(item.IsCollectable);
        Assert.Empty(transport.Requests);
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    [Fact]
    public async Task T20_Offline_search_after_a_collect_that_left_availability_unconfirmed_uses_only_the_fixed_snapshot()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json"));
        feed.OnGet(feed.ContentUrl("nuget.org", "A", "2.10.0"), FakeResponse.Status(503));
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));
        var before = directory.TreeImage(directory.CacheRoot);

        var transport = new FakeTransport();
        var options = CollectorScenario.Options(directory.CacheRoot, transport, feed.SourceConfigs);
        var result = new SearchResolver(CollectorScenario.Open(directory.CacheRoot, options), requirements.TargetFramework, requirements.Prerelease).Search(requirements);

        // Не «пакета нет» и не «решение есть»: недостающее — подтверждение скачиваемости — названо.
        Assert.Equal(SearchStatus.Feasible, result.Status);
        Assert.Contains(
            result.Incompleteness,
            static item => item.Kind == IncompletenessKind.AvailabilityUnknown
                && item.Diagnostic.Version?.Version.Equals(PackageVersion.Parse("2.10.0")) == true
                && item.Diagnostic.Availability?.Reason == AvailabilityReason.TemporaryFailure);
        Assert.Contains(result.Diagnostics, static diagnostic => diagnostic.Message.Contains("не подтверждена", StringComparison.Ordinal));
        Assert.Empty(transport.Requests);
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    // ---- T21: повторный collect ----

    [Fact]
    public async Task T21_A_repeated_collect_reuses_unchanged_metadata_and_fresh_availability_and_only_refreshes_the_version_lists()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = DependencyRepository();
        var first = new FakeV3Feed(repository);
        await CollectorScenario.Collect(RootA(), CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock));
        var firstImage = directory.TreeImage(directory.CacheRoot);

        // Повторный collect: тот же feed, те же часы.
        var feed = new FakeV3Feed(repository);
        var report = await CollectorScenario.Collect(RootA(), CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock));

        // Только service index и списки версий; registration и содержимое не запрашиваются.
        Assert.Equal(
            [feed.ServiceIndexUrl("nuget.org"), feed.FlatIndexUrl("nuget.org", "A"), feed.FlatIndexUrl("nuget.org", "B")],
            feed.RequestUrls);
        Assert.Equal(new RequestCounts(1, 2, 0), report.Requests);
        Assert.Equal(feed.Count, report.Requests.Total);
        Assert.Equal(0, report.Rounds);
        Assert.Equal(firstImage, directory.TreeImage(directory.CacheRoot));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    [Fact]
    public async Task T21_A_new_version_appears_after_a_refresh_and_only_its_data_is_requested()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var first = new FakeV3Feed(Versions("1.0.0", "2.0.0"));
        await CollectorScenario.Collect(RootA(), CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock));
        var oldMetadata = File.ReadAllBytes(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "2.0.0.json"));
        var oldAvailability = File.ReadAllBytes(Path.Combine(directory.CacheRoot, "availability", "anonymous", "nuget.org", "a", "2.0.0.json"));

        // Refresh: в feed появилась версия 2.1.0.
        var feed = new FakeV3Feed(Versions("1.0.0", "2.0.0", "2.1.0"));
        var report = await CollectorScenario.Collect(RootA(), CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock));

        Assert.Equal(
            [feed.ServiceIndexUrl("nuget.org"), feed.FlatIndexUrl("nuget.org", "A"), feed.RegistrationIndexUrl("nuget.org", "A"), feed.ContentUrl("nuget.org", "A", "2.1.0")],
            feed.RequestUrls);
        Assert.Equal(new RequestCounts(1, 2, 1), report.Requests);
        Assert.Equal(1, report.Rounds);
        Assert.Equal([new CatalogEntry.Root(PackageId.Create("A"), PackageVersion.Parse("2.1.0"), 0)], report.Result.Catalog);
        Assert.Equal(oldMetadata, File.ReadAllBytes(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "2.0.0.json")));
        Assert.Equal(oldAvailability, File.ReadAllBytes(Path.Combine(directory.CacheRoot, "availability", "anonymous", "nuget.org", "a", "2.0.0.json")));
        Assert.Equal(new AvailabilityCounts(3, 0, 0), report.Availability);
    }

    // ---- T22: два feeds, один ID и версия, разные метаданные ----

    [Fact]
    public async Task T22_The_same_version_in_two_feeds_is_collected_apart_and_the_priority_picks_one_without_merging()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(TwoFeedsRepository());
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var internalSource = feed.Source("internal");
        var publicSource = feed.Source("nuget.org");
        var id = PackageId.Create("A");

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "[1.0.0]")).Build(), options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(internalSource, report.Result.Graph!.Find(id)!.Identity.Source);
        Assert.Equal([id, PackageId.Create("B")], Ids(report));
        Assert.Equal("B", DependencyOf(Metadata(snapshot, internalSource, "A"), TargetFrameworks.ParseInput("net8.0")));
        Assert.Equal("C", DependencyOf(Metadata(snapshot, publicSource, "A"), TargetFrameworks.ParseInput("net8.0")));
        Assert.NotEqual(
            File.ReadAllBytes(Path.Combine(directory.CacheRoot, "packages", "internal", "a", "1.0.0.json")),
            File.ReadAllBytes(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "1.0.0.json")));
    }

    [Fact]
    public async Task T22_A_package_listed_only_in_the_lower_priority_feed_is_confirmed_absent_in_the_higher_one()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("nuget.org", block => block.Version("1.0.0")))
            .BuildRepository());
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "[1.0.0]")).Build(), options);

        // В internal пакет подтверждённо отсутствует (404 списка версий) — пустой полный индекс, а не пробел.
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(feed.Source("nuget.org"), report.Result.Graph!.Find(PackageId.Create("A"))!.Identity.Source);
        var internalIndex = snapshot.GetVersionIndex(feed.Source("internal"), PackageId.Create("A"));
        Assert.NotNull(internalIndex);
        Assert.Empty(internalIndex!.Versions);
        Assert.True(internalIndex.Completeness.IsComplete);
        Assert.Empty(report.Failures);
    }

    // ---- T23: сетевая ошибка, повреждённый кеш, невалидный JSON ----

    [Theory]
    [InlineData("index-503", CollectStage.VersionIndex, "TemporaryFailure", 503, 3, SearchStatus.Feasible)]
    [InlineData("index-401", CollectStage.VersionIndex, "AuthenticationFailed", 401, 1, SearchStatus.Feasible)]
    [InlineData("metadata-invalid-json", CollectStage.VersionMetadata, "SourceError", 200, 1, SearchStatus.IncompleteMetadata)]
    [InlineData("content-broken-stream", CollectStage.ContentProbe, "TemporaryFailure", null, 3, SearchStatus.IncompleteMetadata)]
    [InlineData("corrupted-cache", null, null, null, 0, SearchStatus.Optimal)]
    public async Task T23_A_failure_of_one_package_is_reported_and_leaves_the_rest_of_the_cache_intact(
        string scenario,
        CollectStage? stage,
        string? reason,
        int? httpStatus,
        int attempts,
        SearchStatus expectedStatus)
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = TransitiveRepository("1.0.0");
        var requirements = TestRequirements.Roots(("T", "*")).Build();
        var first = new FakeV3Feed(repository);
        await CollectorScenario.Collect(requirements, Options(first));
        var before = Image();

        // Feed меняется между запусками: новая версия U 2.0.0 там, где ошибка относится к её данным.
        var feed = new FakeV3Feed(scenario is "metadata-invalid-json" or "content-broken-stream" ? TransitiveRepository("1.0.0", "2.0.0") : repository);
        switch (scenario)
        {
            case "index-503":
                feed.OnGet(feed.FlatIndexUrl("nuget.org", "U"), FakeResponse.Status(503));
                break;
            case "index-401":
                feed.OnGet(feed.FlatIndexUrl("nuget.org", "U"), FakeResponse.Status(401));
                break;
            case "metadata-invalid-json":
                feed.OnGet(feed.RegistrationIndexUrl("nuget.org", "U"), FakeResponse.Text(200, "{ not json"));
                break;
            case "content-broken-stream":
                feed.OnGet(feed.ContentUrl("nuget.org", "U", "2.0.0"), FakeResponse.Broken(200, 0));
                break;
            default:
                File.WriteAllText(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "u", "1.0.0.json"), "{ \"id\": ");
                break;
        }

        // Новая версия нужна разрешению, только когда её требует условное ограничение: иначе естественный выбор
        // берёт 1.0.0 и к её данным сбор не обращается (прогрессивный сбор).
        var later = TestRequirements.Roots(("T", "*")).Constraints(("U", "[2.0.0,)")).Build();
        var report = await CollectorScenario.Collect(scenario is "metadata-invalid-json" or "content-broken-stream" ? later : requirements, Options(feed));

        // Недоступное — неполнота, а не «пакета нет»: ложного «решения нет» нет; неполный список версий мешает
        // и доказанному Optimal.
        Assert.Equal(expectedStatus, report.Result.Status);
        Assert.NotEqual(SearchStatus.Unsatisfiable, report.Result.Status);
        var snapshot = CollectorScenario.Open(directory.CacheRoot, Options(feed));
        Assert.Empty(report.CorruptedFiles);
        var source = feed.Source("nuget.org");
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(source, PackageId.Create("T"), One)).IsConfirmed);
        Assert.Equal("U", DependencyOf(Metadata(snapshot, source, "T"), requirements.TargetFramework));
        string[] mayChange = scenario switch
        {
            "content-broken-stream" => ["packages/nuget.org/u/index.json", "availability/anonymous/nuget.org/u/2.0.0.json"],
            "metadata-invalid-json" or "index-503" or "index-401" => ["packages/nuget.org/u/index.json"],
            _ => ["packages/nuget.org/u/1.0.0.json"],
        };
        var after = Image();
        foreach (var (path, content) in before.Where(pair => !mayChange.Contains(pair.Key)))
        {
            Assert.Equal(content, after[path]);
        }

        if (stage is { } failedStage)
        {
            var failure = Assert.Single(report.Failures);
            Assert.Equal((failedStage, reason, httpStatus, attempts), (failure.Stage, failure.Reason, failure.HttpStatus, failure.Attempts));
            Assert.Equal((source, PackageId.Create("U")), (failure.Source, failure.Package));
        }
        else
        {
            // Повреждённая запись пересобрана: итог доказанный, повреждений в кеше нет.
            Assert.Equal(SearchStatus.Optimal, report.Result.Status);
            Assert.Empty(report.Failures);
            Assert.Equal(CollectorScenario.Started, Metadata(snapshot, source, "U").RetrievedAt);
        }

        CollectorScenario.AssertNoSecretsInCache(directory.CacheRoot);

        CollectorOptions Options(FakeV3Feed current) => CollectorScenario.Options(directory.CacheRoot, current, current.SourceConfigs, clock);

        Dictionary<string, string> Image() => directory.TreeImage(directory.CacheRoot)
            .ToDictionary(line => line[..line.IndexOf('=')], line => line[(line.IndexOf('=') + 1)..], StringComparer.Ordinal);
    }

    // ---- T27: пакетный 403 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T27_A_package_level_403_marks_the_version_unavailable_for_its_feed_and_collection_goes_on(bool transitive)
    {
        using var directory = new CacheTestDirectory();
        var builder = new SnapshotBuilder("net8.0").Source("internal");
        var blocked = PackageId.Create(transitive ? "U" : "A");
        if (transitive)
        {
            builder.Package("A", p => p.Version("1.0.0", v => v.DependsOn("U", "[2.0.0,)")))
                .Package("U", p => p.Version("1.0.0").Version("2.0.0", v => v.Unavailable(403)).Version("2.1.0"));
        }
        else
        {
            builder.Package("A", p => p.Version("1.0.0").Version("2.0.0", v => v.Unavailable(403)));
        }

        var feed = new FakeV3Feed(builder.BuildRepository());
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var source = feed.Source("internal");

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options);

        // Сбор продолжается после 403: версия исключена для этого feed, выбрана допустимая альтернатива.
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(transitive ? PackageVersion.Parse("2.1.0") : One, report.Result.Graph!.Find(blocked)!.Version);
        Assert.Equal(
            DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CollectorScenario.Started, AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(source, blocked, Two)));
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(source));
        // Версии вне диапазона записи не проверяются: у транзитивного U это 1.0.0 ниже требуемого [2.0.0,).
        Assert.Equal(transitive ? new AvailabilityCounts(2, 1, 1) : new AvailabilityCounts(1, 1, 0), report.Availability);
        Assert.Empty(report.Failures);
        Assert.Equal("bytes=0-16383", Assert.Single(feed.RequestsTo(feed.ContentUrl("internal", blocked.Value, "2.0.0"))).Header("range"));
    }

    // ---- T28: пакетные 404/410 ----

    [Theory]
    [InlineData("content", 404, "source")]
    [InlineData("content", 410, "source")]
    [InlineData("content", 404, "version")]
    [InlineData("content", 410, "version")]
    [InlineData("registration", 0, "source")]
    [InlineData("registration", 0, "version")]
    public async Task T28_A_package_level_404_or_410_of_a_transitive_version_excludes_it_and_other_feeds_and_versions_are_considered(string resource, int httpStatus, string alternative)
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p =>
            {
                if (alternative == "version")
                {
                    p.From("internal", block => block.Version("1.0.0").Version("1.1.0"));
                }
                else
                {
                    p.From("internal", block => block.Version("1.0.0")).From("nuget.org", block => block.Version("1.0.0"));
                }
            })
            .BuildRepository());
        var internalSource = feed.Source("internal");
        var id = PackageId.Create("U");
        if (resource == "content")
        {
            feed.OnGet(feed.ContentUrl("internal", "U", "1.0.0"), FakeResponse.Status(httpStatus));
        }
        else
        {
            // Registration не отдаёт версию: feed подтверждает, что не предоставляет её ресурс.
            feed.WithoutRegistration("internal", "U", "1.0.0");
        }

        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var report = await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        var chosen = report.Result.Graph!.Find(id)!;
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.True(chosen.Availability.IsConfirmed);
        if (alternative == "source")
        {
            Assert.Equal(feed.Source("nuget.org"), chosen.Identity.Source);
            Assert.Equal(One, chosen.Version);
        }
        else
        {
            Assert.Equal(internalSource, chosen.Identity.Source);
            Assert.Equal(PackageVersion.Parse("1.1.0"), chosen.Version);
        }

        // Недоступная версия не числится доступной ни в каком виде и не переносится на другой feed.
        var blocked = new SourcedPackageIdentity(internalSource, id, One);
        if (resource == "content")
        {
            Assert.Equal(
                DownloadAvailability.Unavailable(httpStatus == 404 ? AvailabilityReason.NotFound : AvailabilityReason.Gone, 1, httpStatus, CollectorScenario.Started, AccessContext.Anonymous),
                snapshot.GetAvailability(blocked));
            Assert.Equal(alternative == "version" ? new[] { One, PackageVersion.Parse("1.1.0") } : new[] { One }, snapshot.GetVersionIndex(internalSource, id)!.Versions);
        }
        else
        {
            Assert.Equal(alternative == "version" ? new[] { PackageVersion.Parse("1.1.0") } : [], snapshot.GetVersionIndex(internalSource, id)!.Versions);
            Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), snapshot.GetAvailability(blocked));
        }
    }

    // ---- T30: отказ service index ----

    [Theory]
    [InlineData(403, MetadataUnavailableReason.SourceAccessDenied, 1)]
    [InlineData(401, MetadataUnavailableReason.AuthenticationFailed, 1)]
    [InlineData(503, MetadataUnavailableReason.TemporaryFailure, 3)]
    [InlineData(404, MetadataUnavailableReason.SourceError, 1)]
    [InlineData(200, MetadataUnavailableReason.SourceError, 1)]
    public async Task T30_A_failing_service_index_marks_the_source_unavailable_while_the_other_sources_continue(int httpStatus, MetadataUnavailableReason reason, int attempts)
    {
        using var directory = new CacheTestDirectory();
        var state = httpStatus switch
        {
            403 => SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied),
            401 => SourceState.IsUnavailable(MetadataUnavailableReason.AuthenticationFailed),
            503 => SourceState.IsUnavailable(MetadataUnavailableReason.TemporaryFailure),
            404 => SourceState.IsUnavailable(MetadataUnavailableReason.SourceError),
            _ => SourceState.IsAvailable(),
        };
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal", state: state)
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("nuget.org", block => block.Version("1.0.0")))
            .BuildRepository());
        if (httpStatus == 200)
        {
            // Service index с некорректным JSON — ошибка протокола источника.
            feed.OnGet(feed.ServiceIndexUrl("internal"), FakeResponse.Text(200, "{ not json"));
        }

        var delay = new FakeDelay();
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, delay: delay);
        var internalSource = feed.Source("internal");

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(reason, Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(internalSource)).Reason);
        Assert.Contains("ServiceIndex", Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(internalSource)).Detail, StringComparison.Ordinal);
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(feed.Source("nuget.org")));
        Assert.Equal(feed.SourceConfigs, report.Sources.Select(static report => report.Source).ToArray());
        Assert.Equal(reason, Assert.IsType<SourceState.Unavailable>(report.Sources[0].State).Reason);
        Assert.IsType<SourceState.Available>(report.Sources[1].State);
        Assert.True(feed.WasRequested("nuget.org", "A"), "пакеты доступного источника собраны");
        Assert.False(feed.WasRequested("internal", "A"), "недоступный источник пропущен");

        // Нет ложного вывода, что все пакеты источника отсутствуют: решение из другого feed, источник — неполнота.
        Assert.Equal(SearchStatus.Feasible, report.Result.Status);
        Assert.Contains(report.Result.Incompleteness, item => item.Kind == IncompletenessKind.SourceUnavailable && item.Diagnostic.Source?.Equals(internalSource) == true);
        var failure = Assert.Single(report.Failures);
        Assert.Equal((CollectStage.ServiceIndex, reason.ToString(), httpStatus, attempts), (failure.Stage, failure.Reason, failure.HttpStatus, failure.Attempts));
        Assert.Equal(internalSource, failure.Source);
        Assert.Equal(attempts, feed.RequestCount(feed.ServiceIndexUrl("internal")));
        Assert.Equal(attempts - 1, delay.Delays.Count);
    }

    // ---- T34: временные сбои сохраняются после всех попыток ----

    [Theory]
    [InlineData("503", 503)]
    [InlineData("408", 408)]
    [InlineData("429", 429)]
    [InlineData("timeout", null)]
    [InlineData("broken", null)]
    public async Task T34_Persistent_transient_failures_are_kept_as_unknown_and_block_proven_statuses_until_a_later_collect_succeeds(string scenario, int? httpStatus)
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load("t01-root-no-dependencies.json");
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var feed = new FakeV3Feed(repository);
        var delay = new FakeDelay();
        foreach (var version in new[] { "1.0.0", "2.9.0", "2.10.0" })
        {
            feed.OnGet(feed.ContentUrl("nuget.org", "A", version), Failure(scenario));
        }

        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, delay: delay));

        // Unknown/TemporaryFailure после всех попыток: не Unavailable и не отсутствие пакета.
        var snapshot = CollectorScenario.Open(directory.CacheRoot, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));
        var source = feed.Source("nuget.org");
        var id = PackageId.Create("A");
        Assert.All(repository.Package(id).Blocks[0].Versions, version =>
            Assert.Equal(
                DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, httpStatus, CollectorScenario.Started, AccessContext.Anonymous),
                snapshot.GetAvailability(new SourcedPackageIdentity(source, id, version.Version))));
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.Null(report.Result.Graph);
        Assert.Contains(report.Result.Incompleteness, static item => item.Kind == IncompletenessKind.AvailabilityUnknown && item.IsCollectable);
        Assert.Equal(3, report.Failures.Count);
        Assert.All(report.Failures, failure => Assert.Equal((CollectStage.ContentProbe, "TemporaryFailure", httpStatus, 3), (failure.Stage, failure.Reason, failure.HttpStatus, failure.Attempts)));

        // Повторы ограничены: не больше попыток, чем разрешает политика, и без лавины.
        Assert.Equal(new RequestCounts(1, 4, 9), report.Requests);
        Assert.Equal(feed.Count, report.Requests.Total);
        Assert.Equal(new AvailabilityCounts(0, 0, 3), report.Availability);

        // Позже feed исправился: collect перепроверяет Unknown и находит подтверждение.
        var later = new FakeV3Feed(repository);
        var recovered = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, later, later.SourceConfigs));

        Assert.Equal(new RequestCounts(1, 1, 3), recovered.Requests);
        Assert.Equal(SearchStatus.Optimal, recovered.Result.Status);
        Assert.Equal([new CatalogEntry.Root(id, PackageVersion.Parse("2.10.0"), 0)], recovered.Result.Catalog);
    }

    // ---- T36: в одном feed версия недоступна, в другом доступна ----

    [Fact]
    public async Task T36_A_version_unavailable_in_one_feed_and_available_in_another_is_taken_from_the_available_one_without_mixing()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p
                .From("internal", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("B", "[1.0.0,)").Unavailable(403)))
                .From("nuget.org", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("C", "[1.0.0,)"))))
            .Package("B", p => p.Version("1.0.0"))
            .Package("C", p => p.Version("1.0.0"))
            .BuildRepository());
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var id = PackageId.Create("A");
        var target = TargetFrameworks.ParseInput("net8.0");

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "[1.0.0]")).Build(), options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        var a = report.Result.Graph!.Find(id)!;
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(feed.Source("nuget.org"), a.Identity.Source);
        Assert.Equal([id, PackageId.Create("C")], Ids(report));
        Assert.Equal(AvailabilityStatus.Unavailable, snapshot.GetAvailability(new SourcedPackageIdentity(feed.Source("internal"), id, One)).Status);
        Assert.Equal(AvailabilityStatus.Available, a.Availability.Status);
        Assert.Equal("B", DependencyOf(Metadata(snapshot, feed.Source("internal"), "A"), target));
        Assert.Equal("C", DependencyOf(Metadata(snapshot, feed.Source("nuget.org"), "A"), target));
    }

    // ---- T37: кеш проверки и изменение доступности ----

    [Fact]
    public async Task T37_Offline_resolution_uses_the_recorded_checks_and_refresh_rechecks_the_unavailable_result()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var requirements = RootA();
        var first = new FakeV3Feed(VersionStates(v => v.Unavailable(403)));
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock));

        // Offline: зафиксированный snapshot — 1.0.0 доступна, 2.0.0 недоступна; запросов нет.
        var offline = new FakeTransport();
        var offlineOptions = CollectorScenario.Options(directory.CacheRoot, offline, first.SourceConfigs, clock);
        var offlineResult = new SearchResolver(CollectorScenario.Open(directory.CacheRoot, offlineOptions), requirements.TargetFramework, requirements.Prerelease).Search(requirements);
        Assert.Equal(new CatalogEntry.Root(PackageId.Create("A"), One, 0), Assert.Single(offlineResult.Catalog));
        Assert.Empty(offline.Requests);

        // Доступность изменилась: 1.0.0 теперь закрыта, 2.0.0 открыта. Refresh в пределах срока: Unavailable
        // перепроверивается, действующее Available переиспользуется.
        clock.Now = CollectorScenario.Started.AddHours(1);
        var changed = new FakeV3Feed(VersionStates(v => v.Available()));
        changed.OnGet(changed.ContentUrl("nuget.org", "A", "1.0.0"), FakeResponse.Status(403));
        var refreshed = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, changed, changed.SourceConfigs, clock));

        Assert.Equal([changed.ContentUrl("nuget.org", "A", "2.0.0")], changed.RequestUrls.Where(static url => url.EndsWith(".nupkg", StringComparison.Ordinal)));
        Assert.Equal(new RequestCounts(1, 1, 1), refreshed.Requests);
        Assert.Equal([new CatalogEntry.Root(PackageId.Create("A"), Two, 0)], refreshed.Result.Catalog);
        Assert.Equal(SearchStatus.Optimal, refreshed.Result.Status);
    }

    [Theory]
    [InlineData(0, 23, 59, 59, false)]
    [InlineData(1, 0, 0, 0, false)]
    [InlineData(1, 0, 0, 1, true)]
    public async Task T37_Refresh_rechecks_a_positive_check_once_its_ttl_has_expired(int days, int hours, int minutes, int seconds, bool rechecked)
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var repository = RepositoryFixtures.Load("t01-root-no-dependencies.json");
        var requirements = RootA();
        var first = new FakeV3Feed(repository);
        await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, clock));

        // Срок 24 часа истёк (или ещё нет); feed тем временем закрыл все версии.
        clock.Now = CollectorScenario.Started + new TimeSpan(days, hours, minutes, seconds);
        var feed = new FakeV3Feed(repository);
        foreach (var version in new[] { "1.0.0", "2.9.0", "2.10.0" })
        {
            feed.OnGet(feed.ContentUrl("nuget.org", "A", version), FakeResponse.Status(403));
        }

        var report = await CollectorScenario.Collect(requirements, CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, clock));

        Assert.Equal(rechecked ? 3 : 0, report.Requests.PackageContent);
        Assert.Equal(rechecked ? SearchStatus.Unsatisfiable : SearchStatus.Optimal, report.Result.Status);
    }

    // ---- T38: доступность транзитивной версии не проверена ----

    [Theory]
    [InlineData("html", AvailabilityReason.ProtocolError, 200)]
    [InlineData("503", AvailabilityReason.TemporaryFailure, 503)]
    [InlineData("401", AvailabilityReason.AuthenticationFailed, 401)]
    public async Task T38_A_transitive_version_whose_availability_is_unconfirmed_is_never_used_as_confirmed(string scenario, AvailabilityReason reason, int httpStatus)
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(TransitiveRepository("1.0.0"));
        feed.OnGet(feed.ContentUrl("nuget.org", "U", "1.0.0"), scenario switch
        {
            "html" => FakeResponse.Html(),
            "503" => FakeResponse.Status(503),
            _ => FakeResponse.Status(401),
        });
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var identity = new SourcedPackageIdentity(feed.Source("nuget.org"), PackageId.Create("U"), One);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("T", "*")).Build(), options);

        // Версия не используется как подтверждённая: решения нет, недостающее названо.
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.Null(report.Result.Graph);
        var item = Assert.Single(report.Result.Incompleteness, candidate => candidate.Kind == IncompletenessKind.AvailabilityUnknown && candidate.Diagnostic.Version?.Equals(identity) == true);
        Assert.True(item.IsCollectable);
        Assert.Equal(reason, item.Diagnostic.Availability!.Reason);
        Assert.Equal(httpStatus, item.Diagnostic.Availability.HttpStatus);
        Assert.Equal(AvailabilityStatus.Unknown, CollectorScenario.Open(directory.CacheRoot, options).GetAvailability(identity).Status);
        Assert.Contains(report.Result.Diagnostics, static diagnostic => diagnostic.Message.Contains("не подтверждена", StringComparison.Ordinal));
    }

    [Fact]
    public async Task T38_Every_selected_version_roots_and_transitives_has_a_confirmed_check_in_the_final_snapshot()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.ProtocolError)).Version("2.0.0"))
            .BuildRepository());
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);
        var requirements = TestRequirements.Roots(("T", "*")).Build();

        var report = await CollectorScenario.Collect(requirements, options);

        // Неподтверждённая 1.0.0 не выбрана: взята следующая допустимая, и у каждого узла графа в заново
        // открытом snapshot есть подтверждение скачиваемости; итог воспроизводится поиском по этому snapshot.
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(PackageVersion.Parse("2.0.0"), report.Result.Graph!.Find(PackageId.Create("U"))!.Version);
        Assert.All(report.Result.Graph.Packages, package => Assert.True(snapshot.GetAvailability(package.Identity).IsConfirmed, package.Id.Value));
        Assert.Equal(SearchStatus.Feasible, report.Result.Status);
        Assert.Equal(CollectorScenario.Search(snapshot, requirements, options), report.Result);
    }

    // ---- Помощники ----

    private static Requirements RootA() => TestRequirements.Roots(("A", "*")).Build();

    private static IReadOnlyList<PackageId> Ids(CollectReport report) => [.. report.Result.Graph!.Packages.Select(static package => package.Id)];

    private static PackageVersionMetadata Metadata(FileMetadataSnapshot snapshot, PackageSource source, string id) =>
        Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, PackageId.Create(id), One))).Metadata;

    private static string DependencyOf(PackageVersionMetadata metadata, NuGetFramework target) =>
        Assert.IsType<ApplicableDependencyGroup.WithDependencies>(ApplicableGroupSelector.Select(metadata, target).Group).Dependencies.Single().Id.Value;

    private static Func<HttpResponse> Failure(string scenario) => scenario switch
    {
        "timeout" => FakeResponse.Throws(TransportFailure.TimedOut),
        "broken" => FakeResponse.Broken(200, 0),
        _ => FakeResponse.Status(int.Parse(scenario, System.Globalization.CultureInfo.InvariantCulture)),
    };

    // A 1.0.0 → B 1.0.0.
    private static FixtureRepository DependencyRepository() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0"))
            .BuildRepository();

    // A с перечисленными версиями, без зависимостей.
    private static FixtureRepository Versions(params string[] versions) =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Versions(versions)).BuildRepository();

    // A 1.0.0 (доступна) и A 2.0.0 с заданным состоянием проверки.
    private static FixtureRepository VersionStates(Action<VersionBuilder> two) =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0").Version("2.0.0", two)).BuildRepository();

    // T 1.0.0 → U [1.0.0,); U с перечисленными версиями.
    private static FixtureRepository TransitiveRepository(params string[] uVersions) =>
        new SnapshotBuilder("net8.0")
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p.Versions(uVersions))
            .BuildRepository();

    // internal (высокий приоритет) и nuget.org; A 1.0.0 в обоих с разными зависимостями.
    private static FixtureRepository TwoFeedsRepository() =>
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
