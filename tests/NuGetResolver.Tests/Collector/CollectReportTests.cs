using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Отчёт сбора (задача 4, этап 3): неизменяемое значение с обязательными сведениями — состояние источников, запросы
/// по видам, счётчики доступности, число раундов, повреждённые файлы и итоговый поиск — и краткая запись для
/// журналов без адресов и секретов.
/// </summary>
public sealed class CollectReportTests
{
    [Fact]
    public void The_report_copies_its_lists_so_later_changes_do_not_reach_it()
    {
        var sources = new List<SourceReport> { new(SourceConfig.NuGetOrg, SourceState.IsAvailable()) };
        var corrupted = new List<string> { "packages/x/a/index.json" };
        var failures = new List<CollectFailure> { Failure() };
        var log = new List<CollectLogEntry> { new(CollectLogKind.Retry, HttpEndpointKind.PackageContent, 1, 503, TimeSpan.FromSeconds(1), "https://feeds.example.com/a.nupkg", null) };

        var report = new CollectReport(sources, new RequestCounts(1, 2, 3), new AvailabilityCounts(4, 5, 6), rounds: 2, CollectStopReason.Completed, corrupted, failures, "abc", Result(), log);

        sources.Clear();
        corrupted.Clear();
        failures.Clear();
        log.Clear();

        Assert.Single(report.Sources);
        Assert.Equal(["packages/x/a/index.json"], report.CorruptedFiles);
        Assert.Single(report.Failures);
        Assert.Single(report.Log);
    }

    [Fact]
    public void Without_a_log_the_report_holds_an_empty_one()
    {
        var report = new CollectReport([], new RequestCounts(0, 0, 0), new AvailabilityCounts(0, 0, 0), 0, CollectStopReason.Completed, [], [], "abc", Result());

        Assert.Empty(report.Log);
    }

    [Theory]
    [InlineData("sources")]
    [InlineData("corruptedFiles")]
    [InlineData("failures")]
    public void A_null_list_member_is_refused(string list)
    {
        List<SourceReport>? sources = [];
        List<string>? corrupted = [];
        List<CollectFailure>? failures = [];
        switch (list)
        {
            case "sources":
                sources.Add(null!);
                break;
            case "corruptedFiles":
                corrupted.Add(null!);
                break;
            default:
                failures.Add(null!);
                break;
        }

        Assert.Throws<ArgumentException>(() => new CollectReport(sources, new RequestCounts(0, 0, 0), new AvailabilityCounts(0, 0, 0), 0, CollectStopReason.Completed, corrupted, failures, "abc", Result()));
    }

    [Fact]
    public void Null_arguments_negative_numbers_and_an_unknown_stop_reason_are_refused()
    {
        var empty = Array.Empty<SourceReport>();
        var none = Array.Empty<string>();
        var noFailures = Array.Empty<CollectFailure>();

        Assert.Throws<ArgumentNullException>(() => new CollectReport(empty, null!, new AvailabilityCounts(0, 0, 0), 0, CollectStopReason.Completed, none, noFailures, "abc", Result()));
        Assert.Throws<ArgumentNullException>(() => new CollectReport(empty, new RequestCounts(0, 0, 0), null!, 0, CollectStopReason.Completed, none, noFailures, "abc", Result()));
        Assert.Throws<ArgumentNullException>(() => new CollectReport(empty, new RequestCounts(0, 0, 0), new AvailabilityCounts(0, 0, 0), 0, CollectStopReason.Completed, none, noFailures, null!, Result()));
        Assert.Throws<ArgumentNullException>(() => new CollectReport(empty, new RequestCounts(0, 0, 0), new AvailabilityCounts(0, 0, 0), 0, CollectStopReason.Completed, none, noFailures, "abc", null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CollectReport(empty, new RequestCounts(0, 0, 0), new AvailabilityCounts(0, 0, 0), -1, CollectStopReason.Completed, none, noFailures, "abc", Result()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CollectReport(empty, new RequestCounts(0, -1, 0), new AvailabilityCounts(0, 0, 0), 0, CollectStopReason.Completed, none, noFailures, "abc", Result()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CollectReport(empty, new RequestCounts(0, 0, 0), new AvailabilityCounts(0, 0, -1), 0, CollectStopReason.Completed, none, noFailures, "abc", Result()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CollectReport(empty, new RequestCounts(0, 0, 0), new AvailabilityCounts(0, 0, 0), 0, (CollectStopReason)42, none, noFailures, "abc", Result()));
    }

    [Fact]
    public void Counters_sum_their_kinds()
    {
        Assert.Equal(6, new RequestCounts(1, 2, 3).Total);
        Assert.Equal(15, new AvailabilityCounts(4, 5, 6).Total);
        Assert.Equal(new RequestCounts(1, 2, 3), new RequestCounts(1, 2, 3));
        Assert.NotEqual(new RequestCounts(1, 2, 3), new RequestCounts(3, 2, 1));
    }

    [Theory]
    [InlineData(CollectStopReason.Completed, "завершён")]
    [InlineData(CollectStopReason.RoundLimit, "остановлен по пределу раундов")]
    [InlineData(CollectStopReason.TimedOut, "остановлен по пределу времени")]
    public void ToString_quotes_the_counts_and_the_stop_reason_but_no_addresses(CollectStopReason reason, string expected)
    {
        var failure = new CollectFailure(
            CollectStage.ContentProbe,
            new PackageSource("internal", "https://feeds.example.com/internal/v3/index.json"),
            PackageId.Create("A"),
            PackageVersion.Parse("1.0.0"),
            "ProtocolError",
            200,
            1,
            "https://user:QUERY-SECRET@feeds.example.com/a/1.0.0/a.1.0.0.nupkg?sig=QUERY-SECRET");
        var sources = new[]
        {
            new SourceReport(SourceConfig.NuGetOrg, SourceState.IsAvailable()),
            new SourceReport(new SourceConfig("down", new Uri("https://feeds.example.com/down/v3/index.json"), false), SourceState.IsUnavailable(MetadataUnavailableReason.TemporaryFailure)),
        };

        var result = Result();
        var report = new CollectReport(sources, new RequestCounts(2, 7, 5), new AvailabilityCounts(3, 1, 1), rounds: 4, reason, ["packages/x/index.json"], [failure], "snapshot-id", result);

        var text = report.ToString();

        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Contains("раундов 4", text, StringComparison.Ordinal);
        Assert.Contains("источников 2, доступных 1", text, StringComparison.Ordinal);
        Assert.Contains("запросов 14 (service index 2, метаданные 7, содержимое 5)", text, StringComparison.Ordinal);
        Assert.Contains("Available 3, Unavailable 1, Unknown 1", text, StringComparison.Ordinal);
        Assert.Contains("неудач сбора 1, повреждённых файлов 1", text, StringComparison.Ordinal);
        Assert.Contains(result.Status.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain("QUERY-SECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", text, StringComparison.Ordinal);
    }

    private static SearchResult Result() =>
        new SearchResolver(new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0")).Build(), TargetFrameworks.ParseInput("net8.0"), PrereleasePolicy.Disallowed)
            .Search(TestRequirements.Roots(("A", "[2.0.0]")).Build());

    private static CollectFailure Failure() =>
        new(CollectStage.VersionIndex, new PackageSource("internal", "https://feeds.example.com/internal/v3/index.json"), PackageId.Create("A"), null, "TemporaryFailure", 503, 3, "PackageMetadata: HTTP 503, попыток: 3");
}
