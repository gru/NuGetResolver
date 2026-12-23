using System.Globalization;
using NuGetResolver.Collector;
using NuGetResolver.Commands;
using NuGetResolver.Tests.Collector;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Commands;

/// <summary>
/// Сценарии ТЗ §13 end-to-end через <see cref="Runner.Run"/> (задача 7): T18 — повторный запуск, T20 — offline без
/// обращений к сети, T23 — сетевая ошибка, повреждённый кеш и невалидный JSON, T35 — две закрытых feeds и одна пара
/// учётных данных, T39 — отмена во время задержки повтора.
/// </summary>
public sealed class CliScenarioTests
{
    private const string RootA = """{"targetFramework":"net8.0","packages":{"A":"*"}}""";

    private const string T17Latest = """{"targetFramework":"net8.0","optimization":"latest","packages":{"A":"*","B":"*"},"constraints":{"C":"[2.10.0,)"}}""";

    // ---- T18: повторный запуск ----

    [Theory]
    [InlineData("")]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public async Task T18_A_second_offline_resolve_on_the_same_cache_writes_a_byte_identical_file(string culture)
    {
        using var harness = new CliHarness(new FakeV3Feed(RepositoryFixtures.Load("t17-minimal-vs-latest.json")));
        var requirements = harness.Requirements(T17Latest);
        Assert.Equal(ExitCodes.Success, (await harness.RunAsync("collect", requirements, "--cache", harness.CachePath)).Code);
        var report = Path.Combine(harness.TestRoot, "report.json");
        var first = await ResolveAsync(harness, requirements, "--report", report);
        Assert.Equal(ExitCodes.Success, first.Code);
        var firstReport = File.ReadAllBytes(report);
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture.Length == 0 ? saved : CultureInfo.GetCultureInfo(culture);
            var second = await ResolveAsync(harness, requirements, "--report", report);

            Assert.Equal(ExitCodes.Success, second.Code);
            Assert.Equal(first.Out, second.Out);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }

        Assert.Equal(
            "<Project>\r\n  <PropertyGroup>\r\n    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\r\n" +
            "    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>\r\n  </PropertyGroup>\r\n" +
            "  <ItemGroup Label=\"Pins\">\r\n    <PackageVersion Include=\"C\" Version=\"2.10.0\" />\r\n  </ItemGroup>\r\n" +
            "  <ItemGroup>\r\n    <PackageVersion Include=\"A\" Version=\"5.0.0\" />\r\n    <PackageVersion Include=\"B\" Version=\"4.0.0\" />\r\n  </ItemGroup>\r\n</Project>",
            File.ReadAllText(harness.PropsPath));
        Assert.Equal(firstReport, File.ReadAllBytes(report));
    }

    // ---- T20: offline-режим ----

    [Fact]
    public async Task T20_Offline_resolve_never_asks_for_a_transport_even_on_an_incomplete_cache()
    {
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json"));
        using var harness = new CliHarness(feed);
        Assert.Equal(ExitCodes.Success, (await harness.RunAsync("collect", harness.Requirements(RootA), "--cache", harness.CachePath)).Code);
        var requests = feed.Count;
        var before = harness.Directory.TreeImage(harness.CachePath);
        harness.Transport = null;
        harness.TransportFailure = new InvalidOperationException("Путь --offline не должен создавать транспорт.");
        var unknown = harness.Requirements("""{"targetFramework":"net8.0","packages":{"Z":"*"}}""", "unknown.json");

        var result = await harness.RunAsync("resolve", unknown, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath);

        Assert.Equal(ExitCodes.IncompleteMetadata, result.Code);
        Assert.Equal(1, harness.FactoryCalls);
        Assert.Equal(requests, feed.Count);
        Assert.Equal(before, harness.Directory.TreeImage(harness.CachePath));
        Assert.Contains("[Warning] MetadataMissing:", result.Err, StringComparison.Ordinal);
        Assert.Contains("Индекс версий", result.Err, StringComparison.Ordinal);
        Assert.Contains("Z", result.Err, StringComparison.Ordinal);
        Assert.Contains("Выполните collect", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T20_Offline_resolve_on_a_cache_that_was_never_collected_is_a_reported_error_not_a_request()
    {
        using var harness = new CliHarness { TransportFailure = new InvalidOperationException("Путь --offline не должен создавать транспорт.") };
        var requirements = harness.Requirements(RootA);

        var result = await harness.RunAsync("resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Equal(0, harness.FactoryCalls);
        Assert.Contains("Выполните collect", result.Err, StringComparison.Ordinal);
    }

    // ---- T23: сетевая ошибка, повреждённый кеш, невалидный JSON ----

    [Fact]
    public async Task T23_A_network_error_in_collect_is_exit_code_6_and_the_earlier_result_stays_whole()
    {
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t17-minimal-vs-latest.json"));
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(T17Latest);
        Assert.Equal(ExitCodes.Success, (await harness.RunAsync("collect", requirements, "--cache", harness.CachePath)).Code);
        Assert.Equal(ExitCodes.Success, (await ResolveAsync(harness, requirements)).Code);
        var earlier = File.ReadAllBytes(harness.PropsPath);
        feed.OnGet(feed.ServiceIndexUrl("nuget.org"), FakeResponse.Status(503));

        var failed = await harness.RunAsync("collect", requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.CollectionFailed, failed.Code);
        Assert.Contains($"Источник {SourceConfig.NuGetOrg}: недоступен", failed.Out, StringComparison.Ordinal);
        Assert.Contains("TemporaryFailure", failed.Err, StringComparison.Ordinal);
        Assert.Equal(earlier, File.ReadAllBytes(harness.PropsPath));

        // Кеш цел: offline-разрешение то же самое — но источник теперь записан как недоступный, поэтому
        // оптимальность не доказана (Feasible), а файл побайтово прежний.
        var after = await ResolveAsync(harness, requirements);
        Assert.Equal(ExitCodes.Feasible, after.Code);
        Assert.Equal(earlier, File.ReadAllBytes(harness.PropsPath));
    }

    [Fact]
    public async Task T23_Invalid_json_and_a_damaged_cache_leave_the_earlier_result_whole()
    {
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json"));
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(RootA);
        Assert.Equal(ExitCodes.Success, (await harness.RunAsync("collect", requirements, "--cache", harness.CachePath)).Code);
        Assert.Equal(ExitCodes.Success, (await ResolveAsync(harness, requirements)).Code);
        var earlier = File.ReadAllBytes(harness.PropsPath);
        var invalid = harness.Requirements("""{"targetFramework":"net8.0","packages":{"A":"[1.0.0"}""", "invalid.json");

        var parseError = await harness.RunAsync("collect", invalid, "--cache", harness.CachePath);
        var refreshError = await harness.RunAsync("resolve", invalid, "--refresh", "--cache", harness.CachePath, "--output", harness.PropsPath);
        File.WriteAllText(Path.Combine(harness.CachePath, "manifest.json"), "{ damaged");
        var damaged = await ResolveAsync(harness, requirements);

        Assert.Equal(ExitCodes.InvalidInput, parseError.Code);
        Assert.Equal(ExitCodes.InvalidInput, refreshError.Code);
        Assert.Equal(ExitCodes.CollectionFailed, damaged.Code);
        Assert.Contains("manifest.json", damaged.Err, StringComparison.Ordinal);
        Assert.Equal(earlier, File.ReadAllBytes(harness.PropsPath));
        Assert.Empty(Directory.GetFiles(harness.TestRoot, "*.tmp", SearchOption.AllDirectories));
    }

    // ---- T35: две закрытых feeds, одна пара учётных данных, публичный feed ----

    [Fact]
    public async Task T35_The_pair_from_the_command_line_reaches_the_closed_feeds_and_no_canary_leaves_the_process()
    {
        var feed = ClosedFeeds.Create();
        // Содержимое A отдает посторонний хост: заголовок туда уходить не должен.
        feed.OnGet(feed.ContentUrl("feed-a", "A", "1.0.0"), FakeResponse.Redirect(302, ClosedFeeds.Foreign));
        feed.OnGet(ClosedFeeds.Foreign, FakeResponse.Package(206));
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(ClosedFeeds.RequirementsJson);

        var collect = await harness.RunAsync(
            ["collect", requirements, "--cache", harness.CachePath, .. ClosedFeeds.SourceOptions,
             "--username", CollectorTest.CanaryUser, "--password", CollectorTest.CanaryPassword, "--access-context", "user:alice"]);
        var resolve = await harness.RunAsync("resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath, "--access-context", "user:alice", "--report", harness.ReportPath);

        Assert.Equal(ExitCodes.Success, collect.Code);
        Assert.Equal(ExitCodes.Success, resolve.Code);
        var header = RequestAuthenticator.AuthorizationHeader;
        var requests = feed.Transport.Requests;
        Assert.Contains(requests, static request => request.Uri.Host == "foreign.example");
        Assert.All(requests.Where(static request => request.Uri.Host is "feed-a.example" or "feed-b.example"), request => Assert.Equal("Basic " + CollectorTest.BasicToken, request.Header(header)));
        Assert.All(requests.Where(static request => request.Uri.Host is "api.nuget.org" or "foreign.example"), request => Assert.Null(request.Header(header)));
        Assert.Contains("NUGET_RESOLVER_PASSWORD", collect.Err, StringComparison.Ordinal);

        var props = File.Exists(harness.PropsPath) ? File.ReadAllText(harness.PropsPath) : string.Empty;
        var report = File.ReadAllText(harness.ReportPath);
        Assert.Contains("<PackageVersion Include=\"A\" Version=\"1.0.0\" />", props, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(collect.Out, collect.Err, resolve.Out, resolve.Err, props, report);
        CollectorScenario.AssertNoSecretsInCache(harness.TestRoot);
    }

    [Fact]
    public async Task T35_The_pair_from_the_environment_variables_works_too_and_is_never_printed()
    {
        var feed = ClosedFeeds.Create();
        using var harness = new CliHarness(feed);
        harness.Variables[CommandLineParser.UsernameVariable] = CollectorTest.CanaryUser;
        harness.Variables[CommandLineParser.PasswordVariable] = CollectorTest.CanaryPassword;
        harness.Variables[CommandLineParser.AccessContextVariable] = "user:alice";
        var requirements = harness.Requirements(ClosedFeeds.RequirementsJson);

        var collect = await harness.RunAsync(["collect", requirements, "--cache", harness.CachePath, .. ClosedFeeds.SourceOptions]);
        var resolve = await harness.RunAsync("resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath, "--report", harness.ReportPath);

        Assert.Equal(ExitCodes.Success, collect.Code);
        Assert.Equal(ExitCodes.Success, resolve.Code);
        Assert.DoesNotContain("Пароль задан в командной строке", collect.Err, StringComparison.Ordinal);
        var header = RequestAuthenticator.AuthorizationHeader;
        Assert.Contains(feed.Transport.Requests, request => request.Uri.Host == "feed-b.example" && request.Header(header) == "Basic " + CollectorTest.BasicToken);
        Assert.Equal("user:alice", harness.Variables[CommandLineParser.AccessContextVariable]);
        CollectorTest.AssertNoSecrets(collect.Out, collect.Err, resolve.Out, resolve.Err, File.ReadAllText(harness.PropsPath), File.ReadAllText(harness.ReportPath));
        CollectorScenario.AssertNoSecretsInCache(harness.TestRoot);
    }

    [Fact]
    public async Task T35_Canaries_put_in_the_wrong_place_are_repeated_in_no_message()
    {
        var feed = ClosedFeeds.Create();
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(ClosedFeeds.RequirementsJson);

        var inAddress = await harness.RunAsync(
            "collect", requirements, "--cache", harness.CachePath,
            "--source", "feed-a=https://user:" + CollectorTest.CanaryPassword + "@feed-a.example/v3/index.json?token=" + CollectorTest.CanaryPassword);
        var inContext = await harness.RunAsync(
            ["collect", requirements, "--cache", harness.CachePath, .. ClosedFeeds.SourceOptions,
             "--username", CollectorTest.CanaryUser, "--password", CollectorTest.CanaryPassword, "--access-context", CollectorTest.CanaryPassword]);
        var withoutContext = await harness.RunAsync(
            ["collect", requirements, "--cache", harness.CachePath, .. ClosedFeeds.SourceOptions,
             "--username", CollectorTest.CanaryUser, "--password", CollectorTest.CanaryPassword]);

        Assert.Equal(ExitCodes.InvalidInput, inAddress.Code);
        Assert.Equal(ExitCodes.InvalidInput, inContext.Code);
        Assert.Equal(ExitCodes.InvalidInput, withoutContext.Code);
        Assert.Contains("не должен содержать пароль", inContext.Err, StringComparison.Ordinal);
        Assert.Contains("--access-context", withoutContext.Err, StringComparison.Ordinal);
        Assert.Contains("«feed-a»", inAddress.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("feed-a.example", inAddress.Err, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(inAddress.Out, inAddress.Err, inContext.Out, inContext.Err, withoutContext.Out, withoutContext.Err);
        Assert.Equal(0, feed.Count);
        Assert.False(Directory.Exists(harness.CachePath));
    }

    // ---- T39: отмена во время задержки повтора ----

    [Fact]
    public async Task T39_Cancellation_during_a_retry_delay_ends_the_command_with_130_and_the_cache_stays_readable()
    {
        var feed = new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json"));
        feed.OnGet(feed.ServiceIndexUrl("nuget.org"), FakeResponse.Status(503));
        using var harness = new CliHarness(feed);
        harness.Delay.BlockUntilCancelled = true;
        var requirements = harness.Requirements(RootA);
        using var cancellation = new CancellationTokenSource();

        var running = harness.RunAsync(["collect", requirements, "--cache", harness.CachePath], cancellation.Token);
        await harness.Delay.Entered.WaitAsync(TimeSpan.FromSeconds(30));
        cancellation.Cancel();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(ExitCodes.Cancelled, result.Code);
        Assert.Contains("Отменено.", result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("Непредвиденная ошибка", result.Err, StringComparison.Ordinal);
        Assert.NotEqual(0, feed.Count);

        // Кеш остаётся читаемым: это ошибка данных (3), а не «кеш непригоден» (6).
        var after = await harness.RunAsync("resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath);
        Assert.Equal(ExitCodes.IncompleteMetadata, after.Code);
        Assert.DoesNotContain("Кеш непригоден", after.Err, StringComparison.Ordinal);
    }

    private static Task<CliResult> ResolveAsync(CliHarness harness, string requirements, params string[] extra) =>
        harness.RunAsync(["resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath, .. extra]);
}
