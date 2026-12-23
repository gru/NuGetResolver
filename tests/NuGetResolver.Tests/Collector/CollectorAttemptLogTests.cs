using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Журнал попыток (ТЗ §9.6: «логировать попытки, задержки, номер попытки и окончательный результат без раскрытия
/// credentials»): каждый обмен, шедший не с первой попытки, оставляет след — в отчёте и в приёмнике вызывающего кода.
/// До исправления успешный обмен после повторов не оставлял следа ни в кеше, ни в отчёте.
/// </summary>
public sealed class CollectorAttemptLogTests
{
    private const string Registration = "https://api.nuget.org/v3-registration5-gz-semver2/a/index.json";

    private const string VersionList = "https://api.nuget.org/v3-flatcontainer/a/index.json";

    private const string Content = "https://api.nuget.org/v3-flatcontainer/a/1.0.0/a.1.0.0.nupkg";

    // A с одной версией 1.0.0 — корень.
    private static FixtureRepository Repository() =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0")).BuildRepository();

    [Fact]
    public async Task T33_A_successful_exchange_after_retries_is_logged_with_each_attempt_its_delay_and_the_final_result()
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var feed = new FakeV3Feed(Repository());
        feed.OnGet(feed.FlatIndexUrl("nuget.org", "A"), FakeResponse.Status(503), FakeResponse.Status(503), FakeResponse.Json(200, """{"versions":["1.0.0"]}"""));
        var sink = new List<CollectLogEntry>();
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, logSink: sink.Add);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options);

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal(new RequestCounts(1, 4, 1), report.Requests);
        Assert.Equal(
            new[]
            {
                new CollectLogEntry(CollectLogKind.Retry, HttpEndpointKind.PackageMetadata, 1, 503, TimeSpan.FromMilliseconds(500), VersionList, null),
                new CollectLogEntry(CollectLogKind.Retry, HttpEndpointKind.PackageMetadata, 2, 503, TimeSpan.FromSeconds(1), VersionList, null),
                new CollectLogEntry(CollectLogKind.Completed, HttpEndpointKind.PackageMetadata, 3, 200, null, VersionList, null),
            },
            report.Log);
        Assert.Equal(report.Log, sink);
    }

    [Fact]
    public async Task T34_An_exchange_that_exhausted_its_retries_is_logged_with_the_final_failure()
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var feed = new FakeV3Feed(Repository());
        feed.OnGet(Content, FakeResponse.Status(503, ("retry-after", "2")));
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options);

        Assert.Equal(
            new[]
            {
                new CollectLogEntry(CollectLogKind.Retry, HttpEndpointKind.PackageContent, 1, 503, TimeSpan.FromSeconds(2), Content, null),
                new CollectLogEntry(CollectLogKind.Retry, HttpEndpointKind.PackageContent, 2, 503, TimeSpan.FromSeconds(2), Content, null),
                new CollectLogEntry(CollectLogKind.Failed, HttpEndpointKind.PackageContent, 3, 503, null, Content, "исчерпаны попытки (3): временная ошибка HTTP 503"),
            },
            report.Log);
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
    }

    [Fact]
    public async Task T32_The_plain_get_fallback_and_the_credentials_retry_are_logged_too()
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var feed = new FakeV3Feed(Repository());
        feed.RequireAuthentication("nuget.org");
        feed.OnGet(Content, FakeResponse.Status(416), FakeResponse.Package(200));
        var options = CollectorScenario.Options(
            directory.CacheRoot,
            feed,
            feed.SourceConfigs,
            credentials: CollectorTest.Credentials(),
            accessContext: CollectorScenario.Alice);

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options);

        Assert.Equal(
            new[]
            {
                // Закрытый feed: первый запрос анонимный (401), второй — с общей парой, без задержки.
                new CollectLogEntry(CollectLogKind.Credentials, HttpEndpointKind.ServiceIndex, 1, 401, null, feed.ServiceIndexUrl("nuget.org"), null),
                new CollectLogEntry(CollectLogKind.Completed, HttpEndpointKind.ServiceIndex, 2, 200, null, feed.ServiceIndexUrl("nuget.org"), null),
                // Сервер отказал Range: один обычный GET без задержки.
                new CollectLogEntry(CollectLogKind.PlainGet, HttpEndpointKind.PackageContent, 1, 416, null, Content, null),
                new CollectLogEntry(CollectLogKind.Completed, HttpEndpointKind.PackageContent, 2, 200, null, Content, null),
            },
            report.Log);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        CollectorTest.AssertNoSecrets([.. report.Log.Select(static entry => entry.ToString()), report.ToString()]);
    }

    [Fact]
    public async Task Exchanges_that_succeed_on_the_first_attempt_leave_no_log_entries()
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var feed = new FakeV3Feed(Repository());

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs));

        Assert.Empty(report.Log);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
    }

    // Приёмник журнала — сторонний наблюдатель: его исключение не прерывает сбор и не выходит из Collector.Collect
    // (контракт перечисляет только ArgumentNullException, OperationCanceledException и CacheException); строки журнала
    // остаются в отчёте.
    [Fact]
    public async Task An_exception_of_the_log_sink_does_not_break_the_collect_and_the_journal_stays_in_the_report()
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var feed = new FakeV3Feed(Repository());
        feed.OnGet(VersionList, FakeResponse.Status(503), FakeResponse.Status(503), FakeResponse.Json(200, """{"versions":["1.0.0"]}"""));
        var seen = 0;
        var options = CollectorScenario.Options(
            directory.CacheRoot,
            feed,
            feed.SourceConfigs,
            logSink: _ =>
            {
                seen++;
                throw new InvalidOperationException("sink boom");
            });

        var report = await CollectorScenario.Collect(TestRequirements.Roots(("A", "*")).Build(), options);

        Assert.Equal(3, seen);
        Assert.Equal(3, report.Log.Count);
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Empty(report.Failures);
    }

    // Отмена во время ожидания повтора: строка повтора с задержкой не остаётся без окончательного результата —
    // обмен завершается строкой «отменено» (ТЗ §9.6; §13 T39).
    [Fact]
    public async Task T39_Cancellation_during_a_retry_delay_ends_the_journal_with_a_cancelled_entry()
    {
        using var directory = new NuGetResolver.Tests.Storage.CacheTestDirectory();
        var feed = new FakeV3Feed(Repository());
        feed.OnGet(Content, FakeResponse.Status(503));
        var delay = new FakeDelay { BlockUntilCancelled = true };
        var sink = new List<CollectLogEntry>();
        var cancellation = new CancellationTokenSource();
        var collecting = CollectorScenario.Collect(
            TestRequirements.Roots(("A", "*")).Build(),
            CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, delay: delay, logSink: sink.Add),
            cancellation.Token);
        await delay.Entered.WaitAsync(TimeSpan.FromSeconds(30));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collecting);

        Assert.Equal(
            new[]
            {
                new CollectLogEntry(CollectLogKind.Retry, HttpEndpointKind.PackageContent, 1, 503, TimeSpan.FromMilliseconds(500), Content, null),
                new CollectLogEntry(CollectLogKind.Cancelled, HttpEndpointKind.PackageContent, 1, 503, null, Content, null),
            },
            sink);
    }

    [Fact]
    public void A_log_entry_prints_the_attempt_the_status_the_delay_and_a_safe_text()
    {
        var entry = new CollectLogEntry(CollectLogKind.Retry, HttpEndpointKind.PackageMetadata, 2, 503, TimeSpan.FromMilliseconds(750), Registration, null);

        Assert.Equal("[PackageMetadata] попытка 2: HTTP 503 — временная ошибка, повтор, задержка 750 мс, " + Registration, entry.ToString());
        Assert.Equal("[PackageContent] попытка 3: нет ответа — неудача, " + Content, new CollectLogEntry(CollectLogKind.Failed, HttpEndpointKind.PackageContent, 3, null, null, Content, null).ToString());
    }
}
