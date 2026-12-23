using System.Text.Json.Nodes;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Повреждённые записи кеша (ТЗ §9.3, §13 T23; задача 4, этап 1): битый JSON, не та схема, невалидные значения
/// не роняют процесс — индекс считается отсутствующим, метаданные версии — <c>Missing(Corrupted)</c>, результат
/// проверки — <c>Unknown(Corrupted)</c>, состояние источника — <c>Unavailable(Corrupted)</c>; путь попадает в
/// <c>CorruptedFiles</c>, соседние записи не затрагиваются.
/// </summary>
public sealed class CacheCorruptionTests
{
    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageId A = PackageId.Create("A");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    /// <summary>Виды записей: путь файла и адрес ответа в пробнике.</summary>
    public static readonly IReadOnlyDictionary<string, (string Path, string Address)> Kinds =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["index"] = ("packages/nuget.org/a/index.json", "index[nuget.org][A]"),
            ["metadata"] = ("packages/nuget.org/a/1.0.0.json", "metadata[nuget.org][A][1.0.0]"),
            ["availability"] = ("availability/anonymous/nuget.org/a/1.0.0.json", "availability[nuget.org][A][1.0.0]"),
            ["source-state"] = ("sources/nuget.org.json", "state[nuget.org]"),
        };

    /// <summary>Виды повреждений — по одному на каждый класс причины из ТЗ.</summary>
    public static readonly string[] Damages =
    [
        "битый JSON",
        "неизвестное поле",
        "нет обязательного поля",
        "неверный тип поля",
        "другой вид записи",
        "невалидное значение",
        "повтор ключа",
        "запись не по своему адресу",
    ];

    public static IEnumerable<object?[]> Corruptions() =>
        [.. from kind in Kinds.Keys from damage in Damages select new object?[] { kind, damage }];

    // ---- Повреждённая запись распознана, соседи целы ----

    [Theory]
    [MemberData(nameof(Corruptions))]
    public void T23_A_damaged_record_is_read_as_missing_with_Corrupted_and_leaves_every_other_record_intact(string kind, string damage)
    {
        using var directory = new CacheTestDirectory();
        var repository = RichRepository();
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var intact = CacheTestRead.All(CacheTestWrite.OpenAnonymous(directory.CacheRoot), repository);
        var (relative, address) = Kinds[kind];
        var path = Path.Combine(directory.CacheRoot, relative);
        File.WriteAllText(path, Damaged(kind, damage, File.ReadAllText(path)));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        AssertDamaged(kind, Answer(snapshot, repository, address));
        Assert.Equal([relative], snapshot.CorruptedFiles);
        Assert.Equal(
            intact.Where(item => item.Address != address),
            CacheTestRead.All(snapshot, repository).Where(item => item.Address != address));
    }

    // Источник объявлен в манифесте, а записи состояния нет: состояние источника неизвестно.
    [Fact]
    public void T23_Source_without_a_state_record_is_Unavailable_Corrupted_and_the_expected_path_is_listed()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.Delete(Path.Combine(directory.CacheRoot, "sources", "nuget.org.json"));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal(MetadataUnavailableReason.Corrupted, Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(NuGetOrg)).Reason);
        Assert.Equal(["sources/nuget.org.json"], snapshot.CorruptedFiles);
    }

    // Запись состояния описывает другой адрес источника, чем манифест: состоянию доверять нельзя.
    [Fact]
    public void T23_State_record_whose_url_disagrees_with_the_manifest_is_a_corrupted_state_record()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var path = Path.Combine(directory.CacheRoot, "sources", "nuget.org.json");
        File.WriteAllText(
            path,
            File.ReadAllText(path).Replace(FixtureDefaults.NuGetOrgUrl, "https://feeds.example.com/other/v3/index.json", StringComparison.Ordinal));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal(MetadataUnavailableReason.Corrupted, Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(NuGetOrg)).Reason);
        Assert.Equal(["sources/nuget.org.json"], snapshot.CorruptedFiles);
        Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
    }

    [Fact]
    public void T23_CorruptedFiles_is_sorted_and_uses_forward_slashes()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, RichRepository());
        foreach (var relative in new[] { "sources/nuget.org.json", "packages/nuget.org/b/1.0.0.json", "packages/nuget.org/a/index.json" })
        {
            var path = Path.Combine(directory.CacheRoot, relative);
            File.WriteAllText(path, "{ \"id\": \"A\"");
        }

        Assert.Equal(
            ["packages/nuget.org/a/index.json", "packages/nuget.org/b/1.0.0.json", "sources/nuget.org.json"],
            CacheTestWrite.OpenAnonymous(directory.CacheRoot).CorruptedFiles);
    }

    // ---- Недопустимое имя источника в записи ----

    // «Невалидные значения» — повреждение записи (правила этапа 1), а не сырое исключение конструктора Domain: имя,
    // которое PackageSource не принимает, не роняет ни открытие snapshot'а, ни запись, ни collect.
    [Theory]
    [InlineData("")]
    [InlineData(" nuget.org")]
    [InlineData("nuget.org ")]
    [InlineData("nuget.org\\u0001")]
    public void T23_A_state_record_with_an_invalid_source_name_is_a_corrupted_record_and_is_repaired_by_the_next_write(string name)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var path = Path.Combine(directory.CacheRoot, "sources", "nuget.org.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"name\": \"nuget.org\"", "\"name\": \"" + name + "\"", StringComparison.Ordinal));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal(["sources/nuget.org.json"], snapshot.CorruptedFiles);
        Assert.Equal(MetadataUnavailableReason.Corrupted, Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(NuGetOrg)).Reason);
        Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);

        // Запись поверх повреждённой не бросает и лечит кеш.
        CacheWriter.Open(directory.CacheRoot).WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);

        var repaired = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        Assert.Empty(repaired.CorruptedFiles);
        Assert.Equal(SourceState.IsAvailable(), repaired.GetSourceState(NuGetOrg));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" nuget.org")]
    [InlineData("nuget.org\\u0001")]
    public void T23_A_manifest_with_an_invalid_source_name_is_a_CacheException_and_the_next_collect_rebuilds_it(string name)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var path = Path.Combine(directory.CacheRoot, "manifest.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"name\": \"nuget.org\"", "\"name\": \"" + name + "\"", StringComparison.Ordinal));

        // Открытие чтением: повреждённый манифест — CacheException (а не ArgumentException наружу) с путём.
        var exception = Assert.Throws<CacheException>(() => CacheTestWrite.OpenAnonymous(directory.CacheRoot));
        Assert.Equal("manifest.json", exception.Path);
        Assert.DoesNotContain("\u0001", exception.Message, StringComparison.Ordinal);

        // Запись: открытие не бросает, первый же WriteManifest перезаписывает манифест, и кеш снова открывается.
        CacheWriter.Open(directory.CacheRoot).WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));

        Assert.Equal([NuGetOrg], CacheTestWrite.OpenAnonymous(directory.CacheRoot).Sources);
    }

    // Пустое или пробельное поле source в индексе и в метаданных версии — повреждение записи (такое имя не годится
    // и ключом пути), а не ArgumentException из построителя ключа наружу.
    [Theory]
    [InlineData("packages/nuget.org/a/index.json", "index[nuget.org][A]", "")]
    [InlineData("packages/nuget.org/a/index.json", "index[nuget.org][A]", " ")]
    [InlineData("packages/nuget.org/a/index.json", "index[nuget.org][A]", "\\t")]
    [InlineData("packages/nuget.org/a/1.0.0.json", "metadata[nuget.org][A][1.0.0]", "\\t")]
    public void T23_A_blank_source_field_is_a_corrupted_record_and_the_next_write_repairs_it(string record, string address, string source)
    {
        using var directory = new CacheTestDirectory();
        var repository = RichRepository();
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var intact = CacheTestRead.All(CacheTestWrite.OpenAnonymous(directory.CacheRoot), repository);
        var path = Path.Combine(directory.CacheRoot, record);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"source\": \"nuget.org\"", "\"source\": \"" + source + "\"", StringComparison.Ordinal));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal([record], snapshot.CorruptedFiles);
        AssertDamaged(record.EndsWith("index.json", StringComparison.Ordinal) ? "index" : "metadata", CacheTestRead.All(snapshot, repository).Single(item => item.Address == address).Result);
        Assert.Equal(
            intact.Where(item => item.Address != address),
            CacheTestRead.All(snapshot, repository).Where(item => item.Address != address));

        // Запись поверх повреждённой не бросает и лечит кеш.
        var block = repository.Package(A).Blocks[0];
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteVersionIndex(block.Index);
        writer.WriteVersionMetadata(Assert.IsType<PackageVersionMetadataState.Found>(block.Versions[0].Metadata).Metadata);

        Assert.Empty(CacheTestWrite.OpenAnonymous(directory.CacheRoot).CorruptedFiles);
    }

    // Файл, не являющийся записью кеша, — не повреждённая запись.
    [Fact]
    public void Files_that_are_not_cache_records_are_ignored_and_not_reported_as_corrupted()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "1.0.0.txt"), "x");
        Directory.CreateDirectory(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "b", "c"));
        File.WriteAllText(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "b", "c", "d.json"), "{}");

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Empty(snapshot.CorruptedFiles);
        Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
    }

    // Запись источника, которого нет в манифесте, snapshot не показывает и повреждённой не считает.
    [Fact]
    public void Data_of_a_source_missing_from_the_manifest_is_not_shown_by_the_snapshot()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, "sources", "orphan.json"), "{ not json");

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Empty(snapshot.CorruptedFiles);
        Assert.Equal([NuGetOrg], snapshot.Sources);
    }

    // ---- Поиск по кешу с повреждённой записью ----

    // Метаданные root повреждены: поиск сообщает устраняемую пересбором неполноту с причиной Corrupted, а не отказ.
    [Fact]
    public void T23_Search_over_a_cache_with_a_damaged_record_reports_collectable_incompleteness_and_no_false_verdict()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, RichRepository());
        File.WriteAllText(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "1.0.0.json"), "{ \"id\": \"A\"");
        var requirements = TestRequirements.Roots(("A", "[1.0.0]")).Build();

        var result = CacheTestWrite.Search(CacheTestWrite.OpenAnonymous(directory.CacheRoot), requirements);

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        var item = Assert.Single(result.Incompleteness);
        Assert.Equal(IncompletenessKind.VersionMetadataMissing, item.Kind);
        Assert.Equal(MetadataUnavailableReason.Corrupted, item.Diagnostic.MetadataReason);
        Assert.True(item.IsCollectable);
    }

    // Повреждённый индекс root: то же — «индекс не собран», пересбор устраняет.
    [Fact]
    public void T23_Search_over_a_cache_with_a_damaged_index_asks_to_collect_the_index()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, RichRepository());
        File.WriteAllText(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "index.json"), "[]");
        var requirements = TestRequirements.Roots(("A", "[1.0.0]")).Build();

        var result = CacheTestWrite.Search(CacheTestWrite.OpenAnonymous(directory.CacheRoot), requirements);

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Contains(result.Incompleteness, static item => item.Kind == IncompletenessKind.IndexNotCollected && item.IsCollectable);
    }

    private static object? Answer(FileMetadataSnapshot snapshot, FixtureRepository repository, string address) =>
        CacheTestRead.All(snapshot, repository).Single(item => item.Address == address).Result;

    private static void AssertDamaged(string kind, object? answer)
    {
        switch (kind)
        {
            case "index":
                Assert.Null(answer);
                break;
            case "metadata":
                Assert.Equal(MetadataUnavailableReason.Corrupted, Assert.IsType<PackageVersionMetadataState.Missing>(answer).Reason);
                break;
            case "availability":
                var availability = Assert.IsType<DownloadAvailability>(answer);
                Assert.Equal((AvailabilityStatus.Unknown, AvailabilityReason.Corrupted), (availability.Status, availability.Reason));
                break;
            case "source-state":
                Assert.Equal(MetadataUnavailableReason.Corrupted, Assert.IsType<SourceState.Unavailable>(answer).Reason);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Неизвестный вид записи.");
        }
    }

    private static FixtureRepository RichRepository() => CacheTestWrite.Repository(b => b
        .Package("A", p => p
            .Version("1.0.0", v => v.Available(httpStatus: 206))
            .Version("2.0.0", v => v.Group("net8.0").DependsOn("B", "[1.0.0,)").Unavailable(403)))
        .Package("B", p => p.Version("1.0.0", v => v.Available(httpStatus: 200, attempts: 2))));

    /// <summary>Текст повреждённой записи: исходный текст, испорченный указанным способом.</summary>
    private static string Damaged(string kind, string damage, string original)
    {
        var required = kind switch
        {
            "index" => "versions",
            "metadata" => "assets",
            "availability" => "status",
            "source-state" => "name",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Неизвестный вид записи."),
        };

        switch (damage)
        {
            case "битый JSON":
                return original[..(original.Length / 2)];
            case "повтор ключа":
                return "{ \"extra\": 1, \"extra\": 2," + original[1..];
            case "другой вид записи":
                return "[]";
        }

        var node = Assert.IsType<JsonObject>(JsonNode.Parse(original));
        switch (damage)
        {
            case "неизвестное поле":
                node["extra"] = 1;
                break;
            case "нет обязательного поля":
                node.Remove(required);
                break;
            case "неверный тип поля":
                node[required] = kind switch
                {
                    "index" => JsonValue.Create("1.0.0"),
                    "metadata" => JsonValue.Create(42),
                    "availability" => JsonValue.Create("one"),
                    "source-state" => JsonValue.Create(5),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Неизвестный вид записи."),
                };
                break;
            case "невалидное значение":
                switch (kind)
                {
                    case "index":
                        // «1.0.0» и «1.0.0.0» — одна версия по NuGet: повтор в списке.
                        node["versions"] = new JsonArray("1.0.0", "1.0.0.0");
                        break;
                    case "metadata":
                        // ID вне синтаксиса NuGet.
                        node["dependencyGroups"] = new JsonArray(new JsonObject
                        {
                            ["framework"] = "net8.0",
                            ["dependencies"] = new JsonArray(new JsonObject { ["id"] = "bad/id", ["range"] = "*" }),
                        });
                        break;
                    case "availability":
                        // Подтверждённая доступность с HTTP 403 — противоречивая запись.
                        node["status"] = "Available";
                        node["reason"] = "Confirmed";
                        node["httpStatus"] = 403;
                        break;
                    case "source-state":
                        // Недоступный источник с причиной «ещё не собирали».
                        node["state"] = "Unavailable";
                        node["reason"] = "NotCollected";
                        break;
                }

                break;
            case "запись не по своему адресу":
                switch (kind)
                {
                    case "index":
                        node["source"] = "other";
                        break;
                    case "metadata":
                        node["version"] = "3.0.0";
                        break;
                    case "availability":
                        node["accessContext"] = "someone:else";
                        break;
                    case "source-state":
                        node["name"] = "other";
                        break;
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(damage), damage, "Неизвестное повреждение.");
        }

        return node.ToJsonString();
    }
}
