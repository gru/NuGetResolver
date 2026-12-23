using NuGetResolver.Collector;
using NuGetResolver.Commands;
using NuGetResolver.Domain;
using NuGetResolver.Tests.Collector;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Commands;

/// <summary>
/// Команда <c>resolve</c> через <see cref="Runner.Run"/> на кешах, собранных командой <c>collect</c> из имитаций
/// feed: таблица exit codes, файл результата и отчёт, переопределение стратегии, контекст доступа, режим
/// <c>--refresh</c>, предел времени поиска.
/// </summary>
public sealed class ResolveCommandTests
{
    private const string RootA = """{"targetFramework":"net8.0","packages":{"A":"*"}}""";

    private const string T06Pin = """{"targetFramework":"net8.0","packages":{"A":"*"},"constraints":{"C":"[2.10.0,)"}}""";

    private const string T06Impossible = """{"targetFramework":"net8.0","packages":{"A":"*"},"constraints":{"C":"[3.0.0,)"}}""";

    private const string T17Minimal = """{"targetFramework":"net8.0","optimization":"minimal","packages":{"A":"*","B":"*"},"constraints":{"C":"[2.10.0,)"}}""";

    private const string RootV = """{"targetFramework":"net8.0","packages":{"V":"*"}}""";

    // ---- Таблица exit codes ----

    [Theory]
    [InlineData(SearchStatus.Optimal, ExitCodes.Success)]
    [InlineData(SearchStatus.Feasible, ExitCodes.Feasible)]
    [InlineData(SearchStatus.Unsatisfiable, ExitCodes.Unsatisfiable)]
    [InlineData(SearchStatus.IncompleteMetadata, ExitCodes.IncompleteMetadata)]
    [InlineData(SearchStatus.SearchLimitReached, ExitCodes.SearchLimitReached)]
    [InlineData(SearchStatus.InvalidInput, ExitCodes.InvalidInput)]
    [InlineData(SearchStatus.CollectionFailed, ExitCodes.CollectionFailed)]
    [InlineData(SearchStatus.ValidationFailed, ExitCodes.ValidationFailed)]
    public void Every_search_status_has_its_own_exit_code(SearchStatus status, int code) =>
        Assert.Equal(code, ExitCodes.Of(status));

    [Fact]
    public void The_exit_codes_are_those_of_the_task()
    {
        Assert.Equal(0, ExitCodes.Success);
        Assert.Equal(1, ExitCodes.Feasible);
        Assert.Equal(2, ExitCodes.Unsatisfiable);
        Assert.Equal(3, ExitCodes.IncompleteMetadata);
        Assert.Equal(4, ExitCodes.SearchLimitReached);
        Assert.Equal(5, ExitCodes.InvalidInput);
        Assert.Equal(6, ExitCodes.CollectionFailed);
        Assert.Equal(7, ExitCodes.ValidationFailed);
        Assert.Equal(8, ExitCodes.UnexpectedError);
        Assert.Equal(130, ExitCodes.Cancelled);
    }

    [Theory]
    [InlineData("t01-root-no-dependencies.json", RootA, "", SearchStatus.Optimal, ExitCodes.Success)]
    [InlineData("t17-minimal-vs-latest.json", T17Minimal, "--max-states 2", SearchStatus.Feasible, ExitCodes.Feasible)]
    [InlineData("t06-pin-c-minimum.json", T06Pin, "", SearchStatus.Optimal, ExitCodes.Success)]
    [InlineData("t06-pin-c-minimum.json", T06Impossible, "", SearchStatus.Unsatisfiable, ExitCodes.Unsatisfiable)]
    [InlineData("t19-unknown-availability.json", RootV, "", SearchStatus.IncompleteMetadata, ExitCodes.IncompleteMetadata)]
    [InlineData("t06-pin-c-minimum.json", T06Pin, "--max-states 1", SearchStatus.SearchLimitReached, ExitCodes.SearchLimitReached)]
    public async Task Every_search_status_reached_on_a_feed_becomes_its_exit_code(string fixture, string requirements, string arguments, SearchStatus status, int code)
    {
        var collected = await CollectedAsync(fixture, requirements);
        using var harness = collected.Harness;

        var result = await ResolveAsync(harness, collected.Requirements, Arguments(arguments));

        Assert.Equal(code, result.Code);
        Assert.StartsWith($"Статус: {status}", result.Out, StringComparison.Ordinal);
    }

    // ---- Режимы ----

    [Fact]
    public async Task Resolve_without_a_mode_is_offline_with_a_hint_and_no_second_transport()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;

        var result = await harness.RunAsync("resolve", collected.Requirements, "--cache", harness.CachePath, "--output", harness.PropsPath);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("Предупреждение: Режим не указан", result.Err, StringComparison.Ordinal);
        Assert.Contains("--offline", result.Err, StringComparison.Ordinal);
        Assert.Equal(1, harness.FactoryCalls);
    }

    [Fact]
    public async Task Refresh_collects_first_and_then_resolves_with_the_same_options()
    {
        using var harness = new CliHarness(new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json")));
        var requirements = harness.Requirements(RootA);

        var first = await harness.RunAsync("resolve", requirements, "--refresh", "--cache", harness.CachePath, "--output", harness.PropsPath, "--report", harness.ReportPath);
        var second = await harness.RunAsync("resolve", requirements, "--refresh", "--cache", harness.CachePath, "--output", harness.PropsPath, "--report", harness.ReportPath);

        Assert.Equal(ExitCodes.Success, first.Code);
        Assert.Equal(2, harness.FactoryCalls);
        Assert.Contains("Сбор: завершён", first.Out, StringComparison.Ordinal);
        Assert.Contains("Статус: Optimal", first.Out, StringComparison.Ordinal);
        Assert.True(File.Exists(harness.PropsPath), "файл результата записан");
        Assert.Contains("\"mode\": \"refresh\"", File.ReadAllText(harness.ReportPath), StringComparison.Ordinal);
        Assert.Contains("\"httpMaxAttempts\": \"3\"", File.ReadAllText(harness.ReportPath), StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Success, second.Code);
    }

    // ---- Результат: каталог, файл, оговорка ----

    [Fact]
    public async Task The_result_prints_the_status_the_catalogue_the_file_and_the_caveat()
    {
        var collected = await CollectedAsync("t06-pin-c-minimum.json", T06Pin);
        using var harness = collected.Harness;

        var result = await ResolveAsync(harness, collected.Requirements);

        Assert.Equal(ExitCodes.Success, result.Code);
        var lines = result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("Статус: Optimal; стратегия minimal;", lines[0], StringComparison.Ordinal);
        Assert.Contains("  A 1.0.0", lines, StringComparer.Ordinal);
        Assert.Contains("  C 2.10.0 — pin (естественная версия нарушает ограничение из requirements.json)", lines, StringComparer.Ordinal);
        Assert.Equal($"Directory.Packages.props: {harness.PropsPath}", lines[^2]);
        Assert.Equal("Результат не проверен стандартным NuGet.", lines[^1]);
        var xml = File.ReadAllText(harness.PropsPath);
        Assert.Contains("<ItemGroup Label=\"Pins\">", xml, StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"C\" Version=\"2.10.0\" />", xml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_solution_the_props_file_is_untouched_and_the_conflict_is_printed()
    {
        var collected = await CollectedAsync("t06-pin-c-minimum.json", T06Impossible);
        using var harness = collected.Harness;
        File.WriteAllText(harness.PropsPath, "keep");

        var result = await ResolveAsync(harness, collected.Requirements);

        Assert.Equal(ExitCodes.Unsatisfiable, result.Code);
        Assert.Equal("keep", File.ReadAllText(harness.PropsPath));
        Assert.DoesNotContain("Directory.Packages.props:", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("не проверен стандартным NuGet", result.Out, StringComparison.Ordinal);
        Assert.Contains("Разрешение невозможно для net8.0.", result.Err, StringComparison.Ordinal);
        Assert.Contains("C [3.0.0, ) — requirements.json (constraints)", result.Err, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(harness.TestRoot, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Feasible_writes_the_file_and_names_the_reason_optimality_is_not_proven()
    {
        var collected = await CollectedAsync("t17-minimal-vs-latest.json", T17Minimal);
        using var harness = collected.Harness;

        var result = await ResolveAsync(harness, collected.Requirements, "--max-states", "2");

        Assert.Equal(ExitCodes.Feasible, result.Code);
        Assert.Contains("Статус: Feasible (StateLimit)", result.Out, StringComparison.Ordinal);
        Assert.Contains("Предупреждение: Оптимальность не доказана: достигнут предел состояний поиска (--max-states 2).", result.Err, StringComparison.Ordinal);
        Assert.Contains("Лучшее найденное решение записано.", result.Err, StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"A\" Version=\"5.0.0\" />", File.ReadAllText(harness.PropsPath), StringComparison.Ordinal);
        Assert.Contains("Результат не проверен стандартным NuGet.", result.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Incomplete_metadata_names_what_is_missing_and_how_to_get_it()
    {
        var collected = await CollectedAsync("t19-unknown-availability.json", RootV);
        using var harness = collected.Harness;

        var result = await ResolveAsync(harness, collected.Requirements);

        Assert.Equal(ExitCodes.IncompleteMetadata, result.Code);
        Assert.Contains("AvailabilityUnknown", result.Err, StringComparison.Ordinal);
        Assert.Contains("Ошибка: Данных кеша недостаточно", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(harness.PropsPath));
    }

    [Fact]
    public async Task A_search_stopped_by_a_limit_names_the_limit()
    {
        var collected = await CollectedAsync("t06-pin-c-minimum.json", T06Pin);
        using var harness = collected.Harness;

        var result = await ResolveAsync(harness, collected.Requirements, "--max-states", "1");

        Assert.Equal(ExitCodes.SearchLimitReached, result.Code);
        Assert.Contains("Поиск остановлен по лимиту, решение не найдено: достигнут предел состояний поиска (--max-states 1)", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(harness.PropsPath));
    }

    // ---- Стратегия ----

    [Fact]
    public async Task The_strategy_option_overrides_the_file_in_props_and_report()
    {
        var collected = await CollectedAsync("t17-minimal-vs-latest.json", T17Minimal);
        using var harness = collected.Harness;

        var minimal = await ResolveAsync(harness, collected.Requirements);
        var minimalXml = File.ReadAllText(harness.PropsPath);
        var latest = await ResolveAsync(harness, collected.Requirements, "--strategy", "latest", "--report", harness.ReportPath);

        Assert.Equal(ExitCodes.Success, minimal.Code);
        Assert.DoesNotContain("Pins", minimalXml, StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"B\" Version=\"3.0.0\" />", minimalXml, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Success, latest.Code);
        var xml = File.ReadAllText(harness.PropsPath);
        Assert.Contains("<PackageVersion Include=\"C\" Version=\"2.10.0\" />", xml, StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"B\" Version=\"4.0.0\" />", xml, StringComparison.Ordinal);
        var report = File.ReadAllText(harness.ReportPath);
        Assert.Contains("\"optimization\": \"latest\"", report, StringComparison.Ordinal);
        Assert.Contains("\"strategy\": \"latest\"", report, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.GetDirectoryName(harness.ReportPath)), "каталог отчёта создан");
    }

    // ---- Отчёт ----

    [Fact]
    public async Task The_report_is_written_with_and_without_a_solution_into_a_created_directory()
    {
        var optimal = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using (var harness = optimal.Harness)
        {
            var result = await ResolveAsync(harness, optimal.Requirements, "--report", harness.ReportPath);

            Assert.Equal(ExitCodes.Success, result.Code);
            Assert.Equal($"Отчёт: {harness.ReportPath}", result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
            var report = File.ReadAllText(harness.ReportPath);
            Assert.Contains("\"status\": \"Optimal\"", report, StringComparison.Ordinal);
            Assert.Contains("\"mode\": \"offline\"", report, StringComparison.Ordinal);
            Assert.Contains("\"strategy\": \"minimal\"", report, StringComparison.Ordinal);
            Assert.Contains("\"maxStates\": \"20000\"", report, StringComparison.Ordinal);
            Assert.Contains("\"timeLimit\": \"1m\"", report, StringComparison.Ordinal);
            Assert.Contains("\"availabilityTtl\": \"24h\"", report, StringComparison.Ordinal);
            Assert.DoesNotContain("httpMaxAttempts", report, StringComparison.Ordinal);
        }

        var unsatisfiable = await CollectedAsync("t06-pin-c-minimum.json", T06Impossible);
        using (var harness = unsatisfiable.Harness)
        {
            var result = await ResolveAsync(harness, unsatisfiable.Requirements, "--report", harness.ReportPath);

            Assert.Equal(ExitCodes.Unsatisfiable, result.Code);
            var report = File.ReadAllText(harness.ReportPath);
            Assert.Contains("\"status\": \"Unsatisfiable\"", report, StringComparison.Ordinal);
            Assert.Contains("\"roots\": []", report, StringComparison.Ordinal);
            Assert.Contains("\"nuGetValidation\": \"NotRun\"", report, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_report_holds_neither_the_access_context_nor_source_addresses()
    {
        var feed = ClosedFeeds.Create();
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(ClosedFeeds.RequirementsJson);
        var collected = await harness.RunAsync(
            ["collect", requirements, "--cache", harness.CachePath, .. ClosedFeeds.SourceOptions,
             "--username", CollectorTest.CanaryUser, "--password", CollectorTest.CanaryPassword, "--access-context", "user:alice"]);
        Assert.True(collected.Code == ExitCodes.Success, collected.Out + collected.Err);

        var result = await harness.RunAsync("resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath, "--access-context", "user:alice", "--report", harness.ReportPath);

        Assert.Equal(ExitCodes.Success, result.Code);
        var report = File.ReadAllText(harness.ReportPath);
        Assert.Contains("\"nuget.org\"", report, StringComparison.Ordinal);
        Assert.DoesNotContain("user:alice", report, StringComparison.Ordinal);
        Assert.DoesNotContain("feed-a.example", report, StringComparison.Ordinal);
        Assert.DoesNotContain("feed-b.example", report, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(report);
    }

    // ---- Контекст доступа и кеш ----

    [Fact]
    public async Task Offline_resolve_reads_the_availability_of_its_own_access_context()
    {
        var feed = ClosedFeeds.Create();
        using var harness = new CliHarness(feed);
        var requirements = harness.Requirements(ClosedFeeds.RequirementsJson);
        var collected = await harness.RunAsync(
            ["collect", requirements, "--cache", harness.CachePath, .. ClosedFeeds.SourceOptions,
             "--username", CollectorTest.CanaryUser, "--password", CollectorTest.CanaryPassword, "--access-context", "user:alice"]);
        Assert.True(collected.Code == ExitCodes.Success, collected.Out + collected.Err);

        var anonymous = await ResolveAsync(harness, requirements);
        var named = await ResolveAsync(harness, requirements, "--access-context", "user:alice");

        Assert.Equal(ExitCodes.IncompleteMetadata, anonymous.Code);
        Assert.Contains("AccessContextMismatch", anonymous.Err, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Success, named.Code);
        Assert.Contains("<PackageVersion Include=\"A\" Version=\"1.0.0\" />", File.ReadAllText(harness.PropsPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_never_collected_cache_is_exit_code_6_with_a_hint_to_collect()
    {
        using var harness = new CliHarness(new FakeV3Feed(RepositoryFixtures.Load("t01-root-no-dependencies.json")));
        var requirements = harness.Requirements(RootA);

        var result = await harness.RunAsync("resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Contains("Кеш непригоден", result.Err, StringComparison.Ordinal);
        Assert.Contains("Выполните collect", result.Err, StringComparison.Ordinal);
        Assert.Equal(0, harness.FactoryCalls);
        Assert.False(File.Exists(harness.PropsPath));
    }

    [Fact]
    public async Task A_damaged_manifest_is_exit_code_6_naming_the_file_and_leaving_the_result_alone()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;
        File.WriteAllText(harness.PropsPath, "keep");
        File.WriteAllText(Path.Combine(harness.CachePath, "manifest.json"), "{ damaged");

        var result = await ResolveAsync(harness, collected.Requirements);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Contains("manifest.json", result.Err, StringComparison.Ordinal);
        Assert.Equal("keep", File.ReadAllText(harness.PropsPath));
    }

    // ---- Запись результата ----

    [Fact]
    public async Task A_failed_write_is_exit_code_8_and_the_existing_file_stays()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;
        Directory.CreateDirectory(harness.PropsPath);
        File.WriteAllText(Path.Combine(harness.PropsPath, "marker"), "keep");

        var result = await ResolveAsync(harness, collected.Requirements);

        Assert.Equal(ExitCodes.UnexpectedError, result.Code);
        Assert.Contains("Не удалось записать результат", result.Err, StringComparison.Ordinal);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(harness.PropsPath, "marker")));
        Assert.Contains("Статус: Optimal", result.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_output_path_without_a_file_name_is_exit_code_5()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;

        var result = await harness.RunAsync("resolve", collected.Requirements, "--offline", "--cache", harness.CachePath, "--output", harness.TestRoot + Path.DirectorySeparatorChar);

        Assert.Equal(ExitCodes.InvalidInput, result.Code);
        Assert.Contains("Недопустимый путь файла результата", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_report_write_does_not_undo_the_props_file()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;
        var report = Path.Combine(harness.TestRoot, "report.json");
        Directory.CreateDirectory(report);

        var result = await ResolveAsync(harness, collected.Requirements, "--report", report);

        Assert.Equal(ExitCodes.UnexpectedError, result.Code);
        Assert.Contains("<PackageVersion Include=\"A\" Version=\"2.10.0\" />", File.ReadAllText(harness.PropsPath), StringComparison.Ordinal);
    }

    // ---- Предел времени ----

    [Fact]
    public async Task The_time_limit_reaches_the_search_and_explains_the_result()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;
        var reads = 0;
        harness.CreateElapsedClock = () => () => ++reads == 1 ? TimeSpan.Zero : TimeSpan.FromMinutes(10);

        var result = await ResolveAsync(harness, collected.Requirements);

        // Часы читаются в начале поиска и на каждом посещении состояния: второе чтение уже за пределом.
        Assert.Equal(ExitCodes.SearchLimitReached, result.Code);
        Assert.Contains("Статус: SearchLimitReached (TimeLimit)", result.Out, StringComparison.Ordinal);
        Assert.Contains("Поиск остановлен по лимиту, решение не найдено: достигнут предел времени поиска (--time-limit 1m).", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(harness.PropsPath));
    }

    [Fact]
    public async Task The_time_limit_option_changes_the_reported_limit()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;
        var reads = 0;
        harness.CreateElapsedClock = () => () => ++reads == 1 ? TimeSpan.Zero : TimeSpan.FromMinutes(10);

        var result = await ResolveAsync(harness, collected.Requirements, "--time-limit", "5s", "--report", harness.ReportPath);

        Assert.Equal(ExitCodes.SearchLimitReached, result.Code);
        Assert.Contains("--time-limit 5s", result.Err, StringComparison.Ordinal);
        Assert.Contains("\"timeLimit\": \"5s\"", File.ReadAllText(harness.ReportPath), StringComparison.Ordinal);
    }

    // ---- Справка и ошибка использования ----

    [Fact]
    public async Task Help_goes_to_stdout_with_zero_and_a_usage_error_to_stderr_with_five()
    {
        using var harness = new CliHarness();

        var help = await harness.RunAsync("--help");
        var usage = await harness.RunAsync("resolve");

        Assert.Equal(ExitCodes.Success, help.Code);
        Assert.Equal(CommandLineParser.Usage + Environment.NewLine, help.Out);
        Assert.Equal(string.Empty, help.Err);
        Assert.Equal(ExitCodes.InvalidInput, usage.Code);
        Assert.Equal(string.Empty, usage.Out);
        Assert.Contains("Не указан файл требований", usage.Err, StringComparison.Ordinal);
        Assert.Contains("--help", usage.Err, StringComparison.Ordinal);
        Assert.Equal(0, harness.FactoryCalls);
    }

    // ---- Помощники ----

    private static async Task<(CliHarness Harness, string Requirements)> CollectedAsync(string fixture, string requirements)
    {
        var harness = new CliHarness(new FakeV3Feed(RepositoryFixtures.Load(fixture)));
        var file = harness.Requirements(requirements);
        var collected = await harness.RunAsync("collect", file, "--cache", harness.CachePath);
        Assert.True(collected.Code == ExitCodes.Success, collected.Out + collected.Err);
        return (harness, file);
    }

    private static Task<CliResult> ResolveAsync(CliHarness harness, string requirements, params string[] extra) =>
        harness.RunAsync(["resolve", requirements, "--offline", "--cache", harness.CachePath, "--output", harness.PropsPath, .. extra]);

    private static string[] Arguments(string arguments) =>
        arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
