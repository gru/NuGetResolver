using NuGetResolver.Collector;
using NuGetResolver.Commands;
using NuGetResolver.Tests.Collector;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Commands;

/// <summary>
/// Команда <c>collect</c> через <see cref="Runner.Run"/> на имитации V3 feed: коды выхода 0, 5, 6, 8 и 130, журнал
/// попыток и прогресс в stderr, опции попыток и таймаутов доходят до Collector'а.
/// </summary>
public sealed class CollectCommandTests
{
    private const string RootA = """{"targetFramework":"net8.0","packages":{"A":"*"}}""";

    private static FakeV3Feed Feed(string fixture = "t01-root-no-dependencies.json") => new(RepositoryFixtures.Load(fixture));

    [Fact]
    public async Task Collect_fills_the_cache_and_exits_with_zero_when_the_source_is_available()
    {
        var feed = Feed();
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(RootA);

        var result = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("Сбор: завершён", result.Out, StringComparison.Ordinal);
        Assert.Contains("поиск: Optimal", result.Out, StringComparison.Ordinal);
        Assert.Contains($"Источник {SourceConfig.NuGetOrg}: доступен.", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Ошибка:", result.Err, StringComparison.Ordinal);
        Assert.NotEmpty(Directory.GetFiles(harness.CachePath, "*", SearchOption.AllDirectories));
        Assert.NotEqual(0, feed.Count);
        Assert.Equal([HttpClientTransport.DefaultRequestTimeout], harness.RequestTimeouts);
    }

    [Fact]
    public async Task The_transport_is_created_once_per_command_with_the_configured_request_timeout()
    {
        using var harness = new CliHarness(Feed());
        var requirements = harness.Requirements(RootA);

        await harness.RunAsync("collect", requirements, "--cache", harness.CachePath, "--request-timeout", "45s");
        await harness.RunAsync("collect", requirements, "--cache", harness.CachePath, "--request-timeout=15s");

        Assert.Equal([TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(15)], harness.RequestTimeouts);
    }

    [Fact]
    public async Task The_option_for_attempts_bounds_the_retries_and_the_journal_shows_them()
    {
        var feed = Feed();
        feed.OnGet(feed.ServiceIndexUrl("nuget.org"), FakeResponse.Status(503));
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(RootA);

        var result = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath, "--max-attempts", "2");

        Assert.Equal(2, feed.RequestCount(feed.ServiceIndexUrl("nuget.org")));
        Assert.Contains("попытка 1: HTTP 503", result.Err, StringComparison.Ordinal);
        Assert.Contains("попытка 2: HTTP 503", result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("попытка 3", result.Err, StringComparison.Ordinal);
        var delay = Assert.Single(harness.Delay.Delays);
        Assert.InRange(delay, RetryPolicy.DefaultInitialDelay * RetryPolicy.JitterFloor, RetryPolicy.DefaultInitialDelay);
    }

    [Fact]
    public async Task T23_A_missing_requirements_file_is_exit_code_5_before_any_transport_is_created()
    {
        using var harness = new CliHarness(Feed());
        var missing = Path.Combine(harness.TestRoot, "no-such-file.json");

        var result = await harness.RunAsync("collect", missing, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.InvalidInput, result.Code);
        Assert.Contains(missing, result.Err, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Out);
        Assert.Equal(0, harness.FactoryCalls);
    }

    [Fact]
    public async Task T23_An_invalid_requirements_file_is_exit_code_5_before_any_transport_is_created()
    {
        using var harness = new CliHarness(Feed());
        var requirements = harness.Requirements("{ not json");

        var result = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.InvalidInput, result.Code);
        Assert.Contains(requirements, result.Err, StringComparison.Ordinal);
        Assert.Equal(0, harness.FactoryCalls);
        Assert.False(Directory.Exists(harness.CachePath));
    }

    [Fact]
    public async Task A_cache_path_that_is_a_file_is_exit_code_6_and_the_file_stays()
    {
        using var harness = new CliHarness(Feed());
        File.WriteAllText(harness.CachePath, "not a cache");
        var requirements = harness.Requirements(RootA);

        var result = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Contains("Кеш непригоден", result.Err, StringComparison.Ordinal);
        Assert.Equal("not a cache", File.ReadAllText(harness.CachePath));
    }

    [Fact]
    public async Task An_unexpected_exception_is_exit_code_8_with_a_safe_message_and_no_trace()
    {
        using var harness = new CliHarness
        {
            TransportFailure = new InvalidOperationException("сбой внутри: " + CollectorTest.CanaryPassword),
        };
        var requirements = harness.Requirements(RootA);

        var result = await harness.RunAsync(
            "collect", requirements, "--cache", harness.CachePath,
            "--username", CollectorTest.CanaryUser, "--password", CollectorTest.CanaryPassword, "--access-context", "user:alice");

        Assert.Equal(ExitCodes.UnexpectedError, result.Code);
        Assert.Contains("Непредвиденная ошибка (InvalidOperationException): сбой внутри: ***", result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("\n   at ", result.Err, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Out);
        CollectorTest.AssertNoSecrets(result.Out, result.Err);
    }

    [Fact]
    public async Task A_secret_put_into_a_wrong_option_is_not_repeated_in_the_usage_error()
    {
        using var harness = new CliHarness(Feed());
        harness.Variables[CommandLineParser.PasswordVariable] = CollectorTest.CanaryPassword;
        var requirements = harness.Requirements(RootA);

        var result = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath, "--max-attempts", CollectorTest.CanaryPassword);

        Assert.Equal(ExitCodes.InvalidInput, result.Code);
        Assert.Contains("--max-attempts", result.Err, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(result.Out, result.Err);
        Assert.Equal(0, harness.FactoryCalls);
    }

    [Fact]
    public async Task A_token_cancelled_before_the_call_is_exit_code_130_and_touches_nothing()
    {
        var feed = Feed();
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(RootA);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await harness.RunAsync(["collect", requirements, "--cache", harness.CachePath], cancellation.Token);

        Assert.Equal(ExitCodes.Cancelled, result.Code);
        Assert.Contains("Отменено.", result.Err, StringComparison.Ordinal);
        Assert.Equal(0, harness.FactoryCalls);
        Assert.Equal(0, feed.Count);
        Assert.False(Directory.Exists(harness.CachePath));
    }

    [Fact]
    public async Task A_collect_stopped_by_its_overall_timeout_is_exit_code_6_and_says_so()
    {
        var feed = Feed("t09-diamond-intersecting.json");
        using var harness = new CliHarness();
        harness.Transport = new AdvancingTransport(feed, harness.Clock, TimeSpan.FromSeconds(2));
        var requirements = harness.Requirements("""{"targetFramework":"net8.0","packages":{"A":"*","B":"*"}}""");

        var result = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath, "--overall-timeout", "1s");

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Contains("остановлен по пределу времени", result.Out, StringComparison.Ordinal);
        Assert.Contains("--overall-timeout", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Progress_is_reported_every_twenty_five_requests()
    {
        var builder = new SnapshotBuilder("net8.0").Source(FixtureDefaults.NuGetOrg);
        var roots = new List<string>();
        for (var index = 0; index < 12; index++)
        {
            var root = $"R{index:00}";
            var child = $"D{index:00}";
            builder.Package(root, package => package.From(FixtureDefaults.NuGetOrg, block => block.Version("1.0.0", version => version.DependsOn(child, "[1.0.0,)"))));
            builder.Package(child, package => package.From(FixtureDefaults.NuGetOrg, block => block.Version("1.0.0")));
            roots.Add(root);
        }

        var feed = new FakeV3Feed(builder.BuildRepository());
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(
            """{"targetFramework":"net8.0","packages":{""" + string.Join(",", roots.Select(static root => $"\"{root}\":\"[1.0.0]\"")) + "}}");

        var result = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("[прогресс] запросов: 25", result.Err, StringComparison.Ordinal);
        Assert.Contains("[прогресс] запросов: 50", result.Err, StringComparison.Ordinal);
    }
}
