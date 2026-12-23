using NuGetResolver.Collector;
using NuGetResolver.Commands;
using NuGetResolver.Domain;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Collector;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Commands;

/// <summary>
/// Команда <c>cache verify</c> через <see cref="Runner.Run"/> (задача 9; ТЗ §12): осмотр кеша без сети на кешах,
/// собранных командой <c>collect</c> из имитаций feed, и её коды выхода — 0 целый кеш, 3 неполные данные с файлом
/// требований, 6 повреждённые файлы или другая схема, 5 неверный ввод. Команда ничего не пишет и не создаёт транспорт.
/// </summary>
public sealed class CacheVerifyCommandTests
{
    private const string RootA = """{"targetFramework":"net8.0","packages":{"A":"*"}}""";

    private const string T06Pin = """{"targetFramework":"net8.0","packages":{"A":"*"},"constraints":{"C":"[2.10.0,)"}}""";

    private const string T06Impossible = """{"targetFramework":"net8.0","packages":{"A":"*"},"constraints":{"C":"[3.0.0,)"}}""";

    private const string T17Minimal = """{"targetFramework":"net8.0","optimization":"minimal","packages":{"A":"*","B":"*"},"constraints":{"C":"[2.10.0,)"}}""";

    private const string RootV = """{"targetFramework":"net8.0","packages":{"V":"*"}}""";

    private const string RootR = """{"targetFramework":"net8.0","packages":{"R":"*"}}""";

    private const string Alice = "user:alice";

    private const string DamagedManifest = """{ "schemaVersion": 2, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""";

    private static readonly InvalidOperationException NoTransport = new("cache verify не должен создавать транспорт.");

    // ---- Целый кеш ----

    [Fact]
    public async Task An_intact_cache_is_exit_code_0_with_the_inventory_on_stdout_and_nothing_on_stderr()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;
        var transports = harness.FactoryCalls;
        harness.TransportFailure = NoTransport;

        var result = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Equal(string.Empty, result.Err);
        Assert.Equal(transports, harness.FactoryCalls);
        Assert.Equal(
            [
                $"Кеш: {harness.CachePath}",
                "Схема: 1; источников: 1; пакетов: 1; версий: 3.",
                "Источник nuget.org: доступен.",
                "Доступность версий: Available 3, Unavailable 0, Unknown 0 — из них истёкших 0, другого контекста доступа 0, не проверялась 0.",
                "Повреждённых файлов: 0.",
                "Кеш цел: схема и записи в порядке.",
            ],
            Inventory(result.Out));
    }

    [Fact]
    public async Task With_requirements_and_complete_data_it_is_exit_code_0_and_prints_the_search_status()
    {
        var collected = await CollectedAsync("t06-pin-c-minimum.json", T06Pin);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;

        var result = await harness.RunAsync("cache", "verify", collected.Requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Equal(string.Empty, result.Err);
        var lines = Inventory(result.Out);
        var status = Assert.Single(lines, static line => line.StartsWith("Статус: Optimal; стратегия minimal; состояний оценено ", StringComparison.Ordinal));
        Assert.EndsWith(".", status, StringComparison.Ordinal);
        Assert.Equal("Недостающее: 0.", lines[Array.IndexOf(lines, status) + 1]);
        Assert.Equal("Кеш цел: схема и записи в порядке.", lines[^1]);
        Assert.Empty(Directory.GetFiles(harness.TestRoot, "*.props", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(harness.ReportPath), "команда ничего не пишет — ни props, ни отчёт");
    }

    // Код описывает кеш, а не решение: доказанная невозможность при полных данных — не дефект кеша.
    [Fact]
    public async Task Unsatisfiable_on_complete_data_is_exit_code_0_and_says_there_is_no_solution()
    {
        var collected = await CollectedAsync("t06-pin-c-minimum.json", T06Impossible);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;

        var result = await harness.RunAsync("cache", "verify", collected.Requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("Статус: Unsatisfiable; стратегия minimal;", result.Out, StringComparison.Ordinal);
        Assert.Contains("решения для требований нет — почему, печатает resolve.", result.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_search_options_of_the_command_reach_the_search()
    {
        var collected = await CollectedAsync("t17-minimal-vs-latest.json", T17Minimal);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;

        var result = await harness.RunAsync("cache", "verify", collected.Requirements, "--cache", harness.CachePath, "--strategy", "latest", "--max-states", "500", "--time-limit", "30s");

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("Статус: Optimal; стратегия latest;", result.Out, StringComparison.Ordinal);
    }

    // ---- Неполные данные с файлом требований: код 3 ----

    // T38: доступность транзитивной версии не подтверждена — статус IncompleteMetadata, недостающее названо в выводе.
    [Fact]
    public async Task T19_T38_Missing_data_for_the_requirements_is_exit_code_3_and_names_what_is_missing()
    {
        var collected = await CollectedAsync("t19-unknown-availability.json", RootV);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;

        var result = await harness.RunAsync("cache", "verify", collected.Requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.IncompleteMetadata, result.Code);
        var lines = Inventory(result.Out);
        Assert.Equal(
            [
                "Статус: IncompleteMetadata; стратегия minimal; состояний оценено 0.",
                "Недостающее: 1.",
                "  AvailabilityUnknown:",
            ],
            lines[^6..^3]);
        Assert.StartsWith("    ", lines[^3], StringComparison.Ordinal);
        Assert.Contains("V 1.0.0", lines[^3], StringComparison.Ordinal);
        Assert.Contains("nuget.org", lines[^3], StringComparison.Ordinal);
        Assert.Contains("TemporaryFailure", lines[^3], StringComparison.Ordinal);
        Assert.Equal(
            [
                "      V (, ) — requirements.json (packages)",
                "Данных кеша для требований недостаточно.",
            ],
            lines[^2..]);
        Assert.Contains("Ошибка: Данных кеша недостаточно", result.Err, StringComparison.Ordinal);
        Assert.Contains("Выполните collect", result.Err, StringComparison.Ordinal);
    }

    // Список недостающего бывает и у Feasible: по букве задачи это тоже код 3.
    [Fact]
    public async Task Feasible_with_something_missing_is_exit_code_3_as_well()
    {
        var collected = await CollectedAsync("t19-unknown-availability.json", RootR);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;

        var result = await harness.RunAsync("cache", "verify", collected.Requirements, "--cache", harness.CachePath);

        Assert.Contains("Статус: Feasible;", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Недостающее: 0.", result.Out, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.IncompleteMetadata, result.Code);
    }

    // Без файла требований та же неполнота — не дефект кеша: код 0, список недостающего не печатается.
    [Fact]
    public async Task Without_requirements_the_cache_itself_is_whatever_its_records_are()
    {
        var collected = await CollectedAsync("t19-unknown-availability.json", RootV);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;

        var result = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.DoesNotContain("Статус:", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Недостающее", result.Out, StringComparison.Ordinal);
        Assert.Contains("Unknown 1 — из них истёкших 0", result.Out, StringComparison.Ordinal);
    }

    // ---- Повреждённый кеш и чужая схема: код 6 ----

    [Fact]
    public async Task T23_A_damaged_record_is_exit_code_6_naming_the_file_and_leaving_the_neighbours_intact()
    {
        var collected = await CollectedAsync("t01-root-no-dependencies.json", RootA);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;
        File.WriteAllText(Path.Combine(harness.CachePath, "packages", "nuget.org", "a", "1.0.0.json"), "{ \"id\": \"A\"");

        var result = await harness.RunAsync("cache", "verify", collected.Requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        // Соседние записи целы: источник доступен, версии и их доступность сосчитаны, назван один повреждённый файл.
        Assert.Equal(
            [
                $"Кеш: {harness.CachePath}",
                "Схема: 1; источников: 1; пакетов: 1; версий: 3.",
                "Источник nuget.org: доступен.",
                "Доступность версий: Available 3, Unavailable 0, Unknown 0 — из них истёкших 0, другого контекста доступа 0, не проверялась 0.",
                "Повреждённых файлов: 1.",
                "  packages/nuget.org/a/1.0.0.json",
            ],
            Inventory(result.Out)[..6]);
        Assert.Contains("Кеш повреждён.", Inventory(result.Out), StringComparer.Ordinal);
        Assert.Contains("Ошибка: Кеш повреждён", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_manifest_of_another_schema_is_exit_code_6_naming_the_manifest()
    {
        using var harness = new CliHarness { TransportFailure = NoTransport };
        CacheTestWrite.WriteStandard(harness.CachePath);
        File.WriteAllText(Path.Combine(harness.CachePath, "manifest.json"), DamagedManifest);

        var result = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Equal(string.Empty, result.Out);
        Assert.Contains("схем", result.Err, StringComparison.Ordinal);
        Assert.Contains("manifest.json", result.Err, StringComparison.Ordinal);
        Assert.Equal(0, harness.FactoryCalls);
    }

    [Fact]
    public async Task A_cache_that_was_never_collected_is_exit_code_6_with_a_hint_to_collect()
    {
        using var harness = new CliHarness { TransportFailure = NoTransport };

        var result = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Contains("не найден", result.Err, StringComparison.Ordinal);
        Assert.Contains("Выполните collect заново", result.Err, StringComparison.Ordinal);
        Assert.Equal(0, harness.FactoryCalls);
    }

    // Повреждённый кеш важнее неполноты: с файлом требований и с испорченной записью — 6, а не 3.
    [Fact]
    public async Task A_damaged_cache_wins_over_missing_data()
    {
        var collected = await CollectedAsync("t19-unknown-availability.json", RootV);
        using var harness = collected.Harness;
        harness.TransportFailure = NoTransport;
        File.WriteAllText(Path.Combine(harness.CachePath, "sources", "nuget.org.json"), "{ damaged");

        var result = await harness.RunAsync("cache", "verify", collected.Requirements, "--cache", harness.CachePath);

        Assert.Equal(ExitCodes.CollectionFailed, result.Code);
        Assert.Contains("  sources/nuget.org.json", result.Out, StringComparison.Ordinal);
    }

    // ---- Неверный ввод: код 5, кеш не открывается ----

    [Fact]
    public async Task A_missing_or_invalid_requirements_file_is_exit_code_5_before_the_cache_is_opened()
    {
        using var harness = new CliHarness { TransportFailure = NoTransport };
        var missing = Path.Combine(harness.TestRoot, "no-such-file.json");
        var invalid = harness.Requirements("{ not json");

        var noFile = await harness.RunAsync("cache", "verify", missing, "--cache", harness.CachePath);
        var badFile = await harness.RunAsync("cache", "verify", invalid, "--cache", harness.CachePath);

        Assert.Equal((ExitCodes.InvalidInput, string.Empty), (noFile.Code, noFile.Out));
        Assert.Equal((ExitCodes.InvalidInput, string.Empty), (badFile.Code, badFile.Out));
        Assert.Contains(missing, noFile.Err, StringComparison.Ordinal);
        Assert.Equal(0, harness.FactoryCalls);
    }

    // ---- Контекст доступа и срок актуальности (T37) ----

    // Записи, проверенные «сейчас»: A — подтверждена (206), B — подтверждённо недоступна (403),
    // C — Unknown/TemporaryFailure (429), D — подтверждена в контексте «user:alice», E — записи нет.
    [Fact]
    public async Task T37_A_record_of_another_access_context_is_counted_and_named_for_both_contexts()
    {
        using var harness = new CliHarness { TransportFailure = NoTransport };
        WritePolicyCache(harness.CachePath, harness.Clock.Read());

        var anonymous = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath);
        var alice = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath, "--access-context", Alice);

        Assert.Equal(ExitCodes.Success, anonymous.Code);
        Assert.Contains(
            "Доступность версий: Available 1, Unavailable 1, Unknown 3 — из них истёкших 0, другого контекста доступа 1, не проверялась 1.",
            anonymous.Out,
            StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Success, alice.Code);
        Assert.Contains(
            "Доступность версий: Available 1, Unavailable 0, Unknown 4 — из них истёкших 0, другого контекста доступа 3, не проверялась 1.",
            alice.Out,
            StringComparison.Ordinal);
    }

    // По умолчанию срок актуальности — 24 ч: через сутки с лишним собственные записи истекли, чужая осталась чужой.
    [Fact]
    public async Task T37_A_record_past_the_ttl_is_counted_as_expired()
    {
        using var harness = new CliHarness { TransportFailure = NoTransport };
        WritePolicyCache(harness.CachePath, harness.Clock.Read());
        harness.Clock.Now = harness.Clock.Now.AddHours(25);

        var expired = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath);
        var longerTtl = await harness.RunAsync("cache", "verify", "--cache", harness.CachePath, "--availability-ttl", "48h");

        Assert.Equal(ExitCodes.Success, expired.Code);
        Assert.Contains(
            "Доступность версий: Available 0, Unavailable 0, Unknown 5 — из них истёкших 3, другого контекста доступа 1, не проверялась 1.",
            expired.Out,
            StringComparison.Ordinal);
        Assert.Contains("истёкших 0, другого контекста доступа 1, не проверялась 1.", longerTtl.Out, StringComparison.Ordinal);
    }

    // ---- Отмена и справка ----

    [Fact]
    public async Task A_token_cancelled_before_the_call_is_exit_code_130_and_touches_nothing()
    {
        using var harness = new CliHarness { TransportFailure = NoTransport };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await harness.RunAsync(["cache", "verify", "--cache", harness.CachePath], cancellation.Token);

        Assert.Equal(ExitCodes.Cancelled, result.Code);
        Assert.Contains("Отменено.", result.Err, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task Help_is_requested_from_the_cache_command_too_and_names_verify()
    {
        using var harness = new CliHarness { TransportFailure = NoTransport };

        var result = await harness.RunAsync("cache", "--help");

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("nuget-resolver cache verify [<requirements.json>]", result.Out, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Err);
    }

    private static async Task<(CliHarness Harness, string Requirements)> CollectedAsync(string fixture, string requirements)
    {
        var harness = new CliHarness(new FakeV3Feed(RepositoryFixtures.Load(fixture)));
        var file = harness.Requirements(requirements);
        var collected = await harness.RunAsync("collect", file, "--cache", harness.CachePath);
        Assert.True(collected.Code == ExitCodes.Success, collected.Out + collected.Err);
        return (harness, file);
    }

    private static void WritePolicyCache(string cacheRoot, DateTimeOffset now)
    {
        var source = CacheTestWrite.NuGetOrg;
        var anonymous = AccessContext.Anonymous;
        (string Id, DownloadAvailability? Stored)[] records =
        [
            ("A", DownloadAvailability.Available(1, 206, now, anonymous)),
            ("B", DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, now, anonymous)),
            ("C", DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, 429, now, anonymous)),
            ("D", DownloadAvailability.Available(1, 200, now, AccessContext.Create(Alice))),
            ("E", null),
        ];

        var writer = CacheWriter.Open(cacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(source, 0)]));
        writer.WriteSourceState(source, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        foreach (var (id, stored) in records)
        {
            var identity = new SourcedPackageIdentity(source, PackageId.Create(id), PackageVersion.Parse("1.0.0"));
            writer.WriteVersionIndex(new PackageVersionIndex(source, identity.Id, [identity.Version], Completeness.Complete, CacheTestWrite.WrittenAt));
            writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(identity));
            if (stored is not null)
            {
                writer.WriteAvailability(identity, stored);
            }
        }
    }

    private static string[] Lines(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => line.TrimEnd('\r'))];

    // Строки вывода без SnapshotId: он зависит от времени открытия и проверяется отдельно — 64 шестнадцатеричных цифры.
    private static string[] Inventory(string output)
    {
        var lines = Lines(output);
        Assert.Matches(@"^SnapshotId: [0-9a-f]{64}$", Assert.Single(lines, static line => line.StartsWith("SnapshotId: ", StringComparison.Ordinal)));
        return [.. lines.Where(static line => !line.StartsWith("SnapshotId: ", StringComparison.Ordinal))];
    }
}
