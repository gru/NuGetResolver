using NuGetResolver.Domain;
using NuGetResolver.Storage;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Конфликт регистра (ТЗ §9.2, задача 4): два разных имени, дающих один ключ кеша (отличие только регистром), —
/// <see cref="CacheException"/>, а не слияние. Обнаруживается и при записи поверх чужого ключа, и при открытии.
/// </summary>
public sealed class CacheCaseCollisionTests
{
    private const string UpperUrl = "https://feeds.example.com/upper/v3/index.json";

    private static readonly PackageSource Lower = CacheTestWrite.NuGetOrg;

    private static readonly PackageSource Mixed = new("NuGet.org", UpperUrl);

    private static readonly PackageId A = PackageId.Create("A");

    private static readonly PackageId B = PackageId.Create("B");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    // ---- Запись поверх чужого ключа: манифест уже называет источник «nuget.org» ----

    [Theory]
    [InlineData("manifest")]
    [InlineData("source-state")]
    [InlineData("index")]
    [InlineData("version-metadata")]
    [InlineData("availability")]
    public void Writing_over_a_key_taken_by_a_name_in_another_case_is_a_CacheException_and_writes_nothing(string what)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var before = directory.TreeImage(directory.CacheRoot);
        var writer = CacheWriter.Open(directory.CacheRoot);

        var exception = Assert.Throws<CacheException>(() => WriteInAnotherCase(writer, what));

        Assert.Contains("nuget.org", exception.Message, StringComparison.Ordinal);
        Assert.Contains("NuGet.org", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    // В том же написании — не конфликт: повторная запись того же источника обычна для каждого collect.
    [Fact]
    public void Writing_the_same_source_in_the_same_case_again_is_not_a_conflict()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var writer = CacheWriter.Open(cacheRoot: directory.CacheRoot);

        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(Lower, 0)]));
        writer.WriteSourceState(Lower, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        writer.WriteVersionIndex(CacheTestWrite.StandardIndex(Lower, [One]));
        writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(new SourcedPackageIdentity(Lower, A, One)));
        writer.WriteAvailability(new SourcedPackageIdentity(Lower, A, One), DownloadAvailability.Available(2, 200, CacheTestWrite.WrittenAt, AccessContext.Anonymous));

        Assert.Equal(2, Open(directory.CacheRoot).GetAvailability(new SourcedPackageIdentity(Lower, A, One)).Attempts);
    }

    // ---- Запись без манифеста: имена берутся из файла, который перезаписывается, и из каталога пакета ----

    [Fact]
    public void Without_a_manifest_the_conflict_is_detected_in_the_source_state_file_being_overwritten()
    {
        using var directory = new CacheTestDirectory();
        CacheWriter.Open(directory.CacheRoot).WriteSourceState(Lower, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        var before = File.ReadAllBytes(Path.Combine(directory.CacheRoot, "sources", "nuget.org.json"));

        Assert.Throws<CacheException>(
            () => CacheWriter.Open(directory.CacheRoot).WriteSourceState(Mixed, SourceState.IsAvailable(), CacheTestWrite.WrittenAt));

        Assert.Equal(before, File.ReadAllBytes(Path.Combine(directory.CacheRoot, "sources", "nuget.org.json")));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("version-metadata")]
    public void Without_a_manifest_the_conflict_is_detected_in_the_package_directory(string what)
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteVersionIndex(CacheTestWrite.StandardIndex(Lower, [One]));
        writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(new SourcedPackageIdentity(Lower, B, One)));
        var before = directory.TreeImage(directory.CacheRoot);

        Assert.Throws<CacheException>(() => WriteInAnotherCase(CacheWriter.Open(directory.CacheRoot), what));

        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    // ---- Открытие: записи кеша расходятся с манифестом регистром ----

    [Theory]
    [InlineData("sources/nuget.org.json", "\"name\": \"nuget.org\"", "\"name\": \"NuGet.org\"")]
    [InlineData("packages/nuget.org/a/index.json", "\"source\": \"nuget.org\"", "\"source\": \"NuGet.org\"")]
    [InlineData("packages/nuget.org/a/1.0.0.json", "\"source\": \"nuget.org\"", "\"source\": \"NuGet.org\"")]
    [InlineData("availability/anonymous/nuget.org/a/1.0.0.json", "\"accessContext\": \"anonymous\"", "\"accessContext\": \"Anonymous\"")]
    public void Opening_a_cache_whose_record_disagrees_with_the_rest_by_case_is_a_CacheException(string relative, string before, string after)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var path = Path.Combine(directory.CacheRoot, relative);
        File.WriteAllText(path, File.ReadAllText(path).Replace(before, after, StringComparison.Ordinal));

        var exception = Assert.Throws<CacheException>(() => Open(directory.CacheRoot));

        Assert.Contains(relative, exception.Message, StringComparison.Ordinal);
        Assert.Contains(NameOf(after), exception.Message, StringComparison.Ordinal);
        Assert.Contains(NameOf(before), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Opening_a_cache_whose_manifest_disagrees_with_a_record_by_case_names_the_manifest()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var path = Path.Combine(directory.CacheRoot, "sources", "nuget.org.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"name\": \"nuget.org\"", "\"name\": \"NuGet.org\"", StringComparison.Ordinal));

        var exception = Assert.Throws<CacheException>(() => Open(directory.CacheRoot));

        Assert.Contains("manifest.json", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Opening_a_cache_whose_manifest_lists_two_names_differing_only_by_case_is_a_CacheException()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var path = Path.Combine(directory.CacheRoot, "manifest.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var sources = (System.Text.Json.Nodes.JsonArray)manifest["sources"]!;
        var twin = (System.Text.Json.Nodes.JsonObject)sources[0]!.DeepClone();
        twin["name"] = "NuGet.org";
        twin["url"] = UpperUrl;
        twin["priority"] = 1;
        sources.Add(twin);
        File.WriteAllText(path, manifest.ToJsonString());

        var exception = Assert.Throws<CacheException>(() => Open(directory.CacheRoot));

        Assert.Contains("manifest.json", exception.Message, StringComparison.Ordinal);
    }

    // ---- ID пакетов: различие только регистром — тот же пакет ----

    [Fact]
    public void Package_ids_differing_only_by_case_are_one_package_in_the_cache()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(Lower, 0)]));
        writer.WriteVersionIndex(new PackageVersionIndex(Lower, PackageId.Create("Serilog"), [One], Completeness.Complete, CacheTestWrite.WrittenAt));
        var identity = new SourcedPackageIdentity(Lower, PackageId.Create("serilog"), One);
        writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(identity));
        writer.WriteAvailability(identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Anonymous));

        var snapshot = Open(directory.CacheRoot);
        var byUpper = new SourcedPackageIdentity(Lower, PackageId.Create("SERILOG"), One);

        Assert.Equal("Serilog", snapshot.GetVersionIndex(Lower, byUpper.Id)!.Id.Value);
        Assert.True(CacheTestRead.Found(snapshot, Lower, "Serilog", One).Identity.Id.Equals(byUpper.Id));
        Assert.True(snapshot.GetAvailability(byUpper).IsConfirmed);
    }

    // ---- Контексты доступа: «user:alice» и «User:Alice» — разные контексты, один ключ ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_access_context_ids_differing_only_by_case_do_not_merge(bool sameIdentity)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var alice = AccessContext.Create("user:alice");
        var otherAlice = AccessContext.Create("User:Alice");
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteAvailability(new SourcedPackageIdentity(Lower, A, One), DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, alice));

        Assert.Throws<CacheException>(
            () => writer.WriteAvailability(
                new SourcedPackageIdentity(Lower, sameIdentity ? A : B, One),
                DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, otherAlice)));

        Assert.Equal(
            ["anonymous/nuget.org/a/1.0.0.json", "user%3aalice/nuget.org/a/1.0.0.json"],
            directory.FilesUnder(Path.Combine(directory.CacheRoot, "availability")));
    }

    // Открытие в контексте, чей идентификатор отличается от записанного только регистром, — тот же конфликт:
    // результат «user:alice» не выдаётся за результат «User:Alice».
    [Fact]
    public void Opening_in_an_access_context_that_differs_from_the_cache_only_by_case_is_a_CacheException()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        CacheWriter.Open(directory.CacheRoot).WriteAvailability(
            new SourcedPackageIdentity(Lower, B, One), DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Create("user:alice")));
        var otherAlice = new SnapshotPolicy(AccessContext.Create("User:Alice"), null, CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority);

        var exception = Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(directory.CacheRoot, otherAlice));

        Assert.Contains("user:alice", exception.Message, StringComparison.Ordinal);
        Assert.Contains("User:Alice", exception.Message, StringComparison.Ordinal);
    }

    // Имя внутри записи: текст между последними кавычками.
    private static string NameOf(string text) => text[(text.LastIndexOf('"', text.Length - 2) + 1)..^1];

    private static FileMetadataSnapshot Open(string cacheRoot) => CacheStore.OpenSnapshot(cacheRoot, CacheTestWrite.AnonymousPolicy());

    private static void WriteInAnotherCase(CacheWriter writer, string what)
    {
        var identity = new SourcedPackageIdentity(Mixed, B, One);
        switch (what)
        {
            case "manifest":
                writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(Mixed, 0)]));
                break;
            case "source-state":
                writer.WriteSourceState(Mixed, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
                break;
            case "index":
                writer.WriteVersionIndex(new PackageVersionIndex(Mixed, B, [One], Completeness.Complete, CacheTestWrite.WrittenAt));
                break;
            case "version-metadata":
                writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(identity));
                break;
            case "availability":
                writer.WriteAvailability(identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Anonymous));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(what), what, "Неизвестная запись.");
        }
    }
}
