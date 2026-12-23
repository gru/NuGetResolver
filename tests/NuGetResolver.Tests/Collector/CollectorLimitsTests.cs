using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Пределы и отмена сбора (задача 4, этап 3; ТЗ §9.5–9.6, §12): раунды, общее время, параллелизм, повторы и
/// немедленная отмена с целым кешем — всё на управляемых часах, задержках и транспорте, без реального ожидания.
/// </summary>
public sealed class CollectorLimitsTests
{
    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageSource NuGetOrg = new(FixtureDefaults.NuGetOrg, FixtureDefaults.NuGetOrgUrl);

    private static bool IsContent(HttpRequest request) => request.Uri.AbsoluteUri.EndsWith(".nupkg", StringComparison.Ordinal);

    // ---- Предел раундов ----

    [Fact]
    public async Task The_round_limit_stops_the_loop_and_the_report_says_so()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Chain(1));

        // A → B → C нужно три раунда; разрешён один — подтверждена только A, работа осталась.
        var report = await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, feed, maxRounds: 1));

        Assert.Equal(CollectStopReason.RoundLimit, report.StopReason);
        Assert.Equal(1, report.Rounds);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.Equal(1, report.Requests.PackageContent);
        Assert.Contains(report.Result.Incompleteness, static item => item.IsCollectable);
    }

    [Fact]
    public async Task Zero_rounds_run_only_the_closure_and_no_probe()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Chain(1));

        var report = await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, feed, maxRounds: 0));

        Assert.Equal(CollectStopReason.RoundLimit, report.StopReason);
        Assert.Equal(0, report.Rounds);
        Assert.Equal(0, report.Requests.PackageContent);
        Assert.Equal(new AvailabilityCounts(0, 0, 3), report.Availability);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.Equal(6, report.Requests.PackageMetadata);
    }

    [Fact]
    public async Task A_collect_that_needed_no_more_rounds_reports_completion_not_a_limit()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Chain(1));

        var report = await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, feed, maxRounds: 3));

        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Equal(3, report.Rounds);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // ---- Общее время ----

    [Fact]
    public async Task The_overall_timeout_by_the_injected_clock_stops_the_collect_without_cancelling_the_caller()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var feed = new FakeV3Feed(Chain(1));

        // Первый же пробный GET занимает «два часа» по часам настроек: предел в один час исчерпан после него.
        var transport = new CollectorScenario.ObserverTransport(feed, request =>
        {
            if (IsContent(request))
            {
                clock.Now = clock.Now.AddHours(2);
            }
        });
        var options = CollectorScenario.Options(directory.CacheRoot, transport, feed.SourceConfigs, clock, overallTimeout: TimeSpan.FromHours(1));

        var report = await CollectorScenario.Collect(RootA(), options);

        Assert.Equal(CollectStopReason.TimedOut, report.StopReason);
        Assert.Equal(1, report.Rounds);
        Assert.Equal(1, report.Requests.PackageContent);

        // Кеш цел: завершённая проверка записана, по остальным версиям — честная неполнота.
        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageId.Create("A"), One)).IsConfirmed);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
    }

    [Fact]
    public async Task An_infinite_overall_timeout_never_stops_the_collect_even_beyond_the_default_limit()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var feed = new FakeV3Feed(Chain(1));

        // Каждый запрос «длится» пять минут: за сбор проходит больше десяти минут — действия предела по умолчанию.
        var transport = new CollectorScenario.ObserverTransport(feed, _ => clock.Now = clock.Now.AddMinutes(5));
        var options = CollectorScenario.Options(directory.CacheRoot, transport, feed.SourceConfigs, clock, overallTimeout: Timeout.InfiniteTimeSpan);

        var report = await CollectorScenario.Collect(RootA(), options);

        Assert.True(clock.Now - CollectorScenario.Started > CollectorOptions.DefaultOverallTimeout);
        Assert.Equal(CollectStopReason.Completed, report.StopReason);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    [Fact]
    public async Task A_timed_out_collect_leaves_a_state_record_for_every_source_of_the_manifest()
    {
        using var directory = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("internal", block => block.Version("1.0.0")).From("nuget.org", block => block.Version("1.0.0")))
            .BuildRepository());

        // Каждый запрос «длится» два часа: предел исчерпан после service index первого источника.
        var transport = new CollectorScenario.ObserverTransport(feed, _ => clock.Now = clock.Now.AddHours(2));
        var options = CollectorScenario.Options(directory.CacheRoot, transport, feed.SourceConfigs, clock, overallTimeout: TimeSpan.FromHours(1));

        var report = await CollectorScenario.Collect(RootA(), options);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Equal(CollectStopReason.TimedOut, report.StopReason);
        Assert.Equal(new RequestCounts(1, 0, 0), report.Requests);
        var notProbed = Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(feed.Source("nuget.org")));
        Assert.Equal(MetadataUnavailableReason.TemporaryFailure, notProbed.Reason);
        Assert.Contains("не опрошен", notProbed.Detail, StringComparison.Ordinal);
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(feed.Source("internal")));
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.Equal([SourceState.IsAvailable(), (SourceState)notProbed], report.Sources.Select(static source => source.State).ToArray());
    }

    // ---- Отмена ----

    [Fact]
    public async Task Cancellation_stops_the_work_at_once_and_leaves_the_cache_whole()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Chain(1));
        var transport = new CollectorScenario.HoldingTransport(feed, IsContent);
        var cancellation = new CancellationTokenSource();
        var options = Options(directory.CacheRoot, transport);
        var collecting = CollectorScenario.Collect(RootA(), options, cancellation.Token);

        // Отмена приходит, пока сбор ждёт ответа на первый пробный GET.
        await transport.Entered.WaitAsync(TimeSpan.FromSeconds(30));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collecting);

        // Уже корректно записанный кеш цел: манифест, состояние источника, индексы и метаданные — всё на месте,
        // ни одной временной записи и ни одного неподтверждённого «подтверждения».
        var snapshot = CacheStore.OpenSnapshot(directory.CacheRoot, options.CreateSnapshotPolicy());
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(NuGetOrg));
        foreach (var id in new[] { "A", "B", "C" })
        {
            Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, PackageId.Create(id))!.Versions);
            Assert.True(snapshot.GetVersionMetadata(new SourcedPackageIdentity(NuGetOrg, PackageId.Create(id), One)) is PackageVersionMetadataState.Found);
            Assert.False(snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageId.Create(id), One)).IsConfirmed);
        }

        Assert.Empty(Directory.GetFiles(directory.CacheRoot, "*.tmp", SearchOption.AllDirectories));

        // Повторный запуск на том же кеше доводит сбор до конца.
        var again = new FakeV3Feed(Chain(1));
        var report = await CollectorScenario.Collect(RootA(), Options(directory.CacheRoot, again));

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    [Fact]
    public async Task Cancellation_before_the_sources_are_probed_leaves_a_state_record_for_every_source()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("internal", block => block.Version("1.0.0")))
            .BuildRepository());
        var transport = new CollectorScenario.HoldingTransport(feed, static request => request.Uri.AbsoluteUri.EndsWith("index.json", StringComparison.Ordinal) && !request.Uri.AbsoluteUri.Contains("/a/", StringComparison.Ordinal) && !request.Uri.AbsoluteUri.Contains("/reg/", StringComparison.Ordinal));
        var cancellation = new CancellationTokenSource();
        var options = Options(directory.CacheRoot, feed.SourceConfigs, transport);
        var collecting = CollectorScenario.Collect(RootA(), options, cancellation.Token);

        // Отмена приходит, пока сбор ждёт ответ на service index первого источника.
        await transport.Entered.WaitAsync(TimeSpan.FromSeconds(30));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collecting);

        var snapshot = CollectorScenario.Open(directory.CacheRoot, options);
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.All(
            feed.SourceConfigs,
            source => Assert.Equal(
                (MetadataUnavailableReason.TemporaryFailure, "источник не опрошен: сбор отменён"),
                (Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(source.ToSource())).Reason, Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(source.ToSource())).Detail)));
        Assert.Equal(0, feed.Count);
    }

    [Fact]
    public async Task A_token_cancelled_before_the_call_throws_without_touching_the_cache_or_the_network()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Chain(1));
        var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var options = Options(directory.CacheRoot, feed);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CollectorScenario.Collect(RootA(), options, cancellation.Token));

        Assert.Equal(0, feed.Count);
        Assert.False(Directory.Exists(directory.CacheRoot));
    }

    // ---- Параллелизм ----

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task MaxParallelism_bounds_the_simultaneous_requests(int maxParallelism)
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(Chain(6));
        var gated = new CollectorScenario.GatedTransport(feed, IsContent, maxParallelism);
        var options = CollectorScenario.Options(directory.CacheRoot, gated, feed.SourceConfigs, maxParallelism: maxParallelism);

        // В первом раунде шесть проб; тест отпускает их, когда число одновременных достигает предела.
        var collecting = CollectorScenario.Collect(RootA(), options);
        await gated.Reached.WaitAsync(TimeSpan.FromSeconds(30));
        gated.ReleaseAll();
        var report = await collecting;

        Assert.Equal(maxParallelism, gated.MaxInFlight);
        Assert.Equal(new AvailabilityCounts(18, 0, 0), report.Availability);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    [Fact]
    public async Task Parallel_and_sequential_collection_write_the_same_cache_and_report_the_same_counts()
    {
        using var sequential = new CacheTestDirectory();
        using var parallel = new CacheTestDirectory();
        var clock = new FakeClock(CollectorScenario.Started);
        var one = new FakeV3Feed(Chain(3));
        var many = new FakeV3Feed(Chain(3));

        var sequentialReport = await CollectorScenario.Collect(RootA(), CollectorScenario.Options(sequential.CacheRoot, one, one.SourceConfigs, clock, maxParallelism: 1));
        var parallelReport = await CollectorScenario.Collect(RootA(), CollectorScenario.Options(parallel.CacheRoot, many, many.SourceConfigs, clock, maxParallelism: 4));

        Assert.Equal(sequential.TreeImage(sequential.CacheRoot), parallel.TreeImage(parallel.CacheRoot));
        Assert.Equal((sequentialReport.Requests, sequentialReport.Availability, sequentialReport.Rounds, sequentialReport.Result), (parallelReport.Requests, parallelReport.Availability, parallelReport.Rounds, parallelReport.Result));
    }

    // ---- Повторы ----

    [Fact]
    public async Task Retries_are_bounded_per_resource_even_when_the_feed_keeps_failing()
    {
        using var directory = new CacheTestDirectory();
        var feed = new FakeV3Feed(new SnapshotBuilder("net8.0")
            .Package("A", p => p.Versions("1.0.0", "2.0.0"))
            .Package("B", p => p.Version("1.0.0"))
            .BuildRepository());
        feed.OnGet(feed.FlatIndexUrl("nuget.org", "A"), FakeResponse.Status(429, ("retry-after", "2")));
        feed.OnGet(feed.ContentUrl("nuget.org", "B", "1.0.0"), FakeResponse.Status(503, ("retry-after", "3")));
        var delay = new FakeDelay();
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, delay: delay);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*"), ("B", "*")).Build(), options);

        // Ни один ресурс не получает больше запросов, чем разрешает политика, и повторы ждут своё Retry-After.
        Assert.Equal(3, feed.RequestCount(feed.FlatIndexUrl("nuget.org", "A")));
        Assert.Equal(3, feed.RequestCount(feed.ContentUrl("nuget.org", "B", "1.0.0")));
        Assert.Equal(new RequestCounts(1, 5, 3), report.Requests);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)], delay.Delays);
        Assert.Equal(2, report.Failures.Count);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
    }

    // ---- Помощники ----

    private static Requirements RootA() => TestRequirements.Roots(("A", "*")).Build();

    private static CollectorOptions Options(string cacheRoot, ITransport transport, int? maxRounds = null) =>
        CollectorScenario.Options(cacheRoot, transport, [new SourceConfig(FixtureDefaults.NuGetOrg, new Uri(FixtureDefaults.NuGetOrgUrl), false)], maxRounds: maxRounds);

    private static CollectorOptions Options(string cacheRoot, IReadOnlyList<SourceConfig> sources, ITransport transport) =>
        CollectorScenario.Options(cacheRoot, transport, sources);

    // A → B → C: цепочка глубины три; у каждого пакета по count версий 1.0.0, 2.0.0, …; каждая версия A зависит
    // от B [1.0.0,), каждая версия B — от C [1.0.0,).
    private static FixtureRepository Chain(int count) =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => WithVersions(p, count, "B"))
            .Package("B", p => WithVersions(p, count, "C"))
            .Package("C", p => WithVersions(p, count, null))
            .BuildRepository();

    private static void WithVersions(PackageBuilder package, int count, string? dependsOn)
    {
        for (var index = 1; index <= count; index++)
        {
            var version = index + ".0.0";
            package.Version(version, versionBuilder =>
            {
                if (dependsOn is not null)
                {
                    versionBuilder.DependsOn(dependsOn, "[1.0.0,)");
                }
            });
        }
    }
}
