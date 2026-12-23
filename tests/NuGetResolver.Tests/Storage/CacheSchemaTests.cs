using NuGetResolver.Domain;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Версия схемы кеша и манифест (ТЗ §9.2: ввести версию схемы; задача 4, этап 1): несовпадение версии схемы в
/// <c>manifest.json</c> — <see cref="CacheException"/>, данные не портятся; без манифеста кеш не открывается.
/// </summary>
public sealed class CacheSchemaTests
{
    private const string ManifestPath = "manifest.json";

    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    [Fact]
    public void Current_schema_version_is_1_and_is_written_to_the_manifest()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);

        Assert.Equal(1, CacheManifest.CurrentSchemaVersion);
        Assert.Equal(1, new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]).SchemaVersion);
        Assert.Equal(1, SchemaVersionOf(directory.CacheRoot));
    }

    // ---- Несовпадение версии схемы ----

    [Theory]
    [InlineData("""{ "schemaVersion": 2, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "schemaVersion": 0, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "schemaVersion": -1, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "schemaVersion": "1", "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "schemaVersion": 1.5, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    public void Snapshot_refuses_a_manifest_of_another_or_unknown_schema_and_changes_nothing(string manifest)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, ManifestPath), manifest);
        var before = directory.TreeImage(directory.CacheRoot);

        var exception = Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(directory.CacheRoot, CacheTestWrite.AnonymousPolicy()));

        Assert.Contains("схем", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 2, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "schemaVersion": 7, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [ { "name": "nuget.org", "url": "https://api.nuget.org/v3/index.json", "priority": 0, "authenticated": false } ] }""")]
    public void Writer_refuses_a_cache_of_another_schema_and_writes_nothing(string manifest)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, ManifestPath), manifest);
        var before = directory.TreeImage(directory.CacheRoot);

        var exception = Assert.Throws<CacheException>(() => CacheWriter.Open(directory.CacheRoot));

        Assert.Contains("схем", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    [Fact]
    public void Schema_mismatch_message_names_the_found_and_the_supported_versions()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(
            Path.Combine(directory.CacheRoot, ManifestPath),
            """{ "schemaVersion": 2, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""");

        var exception = Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(directory.CacheRoot, CacheTestWrite.AnonymousPolicy()));

        Assert.Contains("2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("1", exception.Message, StringComparison.Ordinal);
    }

    // ---- Манифест отсутствует или повреждён ----

    [Fact]
    public void Snapshot_refuses_a_cache_directory_without_a_manifest()
    {
        using var directory = new CacheTestDirectory();
        Directory.CreateDirectory(directory.CacheRoot);

        Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(directory.CacheRoot, CacheTestWrite.AnonymousPolicy()));
    }

    [Fact]
    public void Snapshot_refuses_a_missing_cache_directory()
    {
        using var directory = new CacheTestDirectory();

        Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(directory.CacheRoot, CacheTestWrite.AnonymousPolicy()));
    }

    [Fact]
    public void Snapshot_refuses_a_path_that_is_a_file()
    {
        using var directory = new CacheTestDirectory();
        var file = Path.Combine(directory.TestRoot, "cache-file");
        File.WriteAllText(file, "x");

        Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(file, CacheTestWrite.AnonymousPolicy()));
    }

    [Theory]
    [InlineData("{ \"schemaVersion\": 1, \"createdAt\"")]
    [InlineData("[]")]
    [InlineData("""{ "schemaVersion": 1 }""")]
    [InlineData("""{ "schemaVersion": 1, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "schemaVersion": 1, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [ { "name": "nuget.org", "url": "https://api.nuget.org/v3/index.json", "priority": 0 } ] }""")]
    [InlineData("""{ "schemaVersion": 1, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [ { "name": "nuget.org", "url": "https://api.nuget.org/v3/index.json", "priority": 0, "authenticated": false } ], "extra": 1 }""")]
    public void Snapshot_refuses_a_damaged_manifest(string manifest)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, ManifestPath), manifest);

        var exception = Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(directory.CacheRoot, CacheTestWrite.AnonymousPolicy()));

        Assert.Contains("manifest.json", exception.Message, StringComparison.Ordinal);
        Assert.Equal(ManifestPath, exception.Path);
    }

    // Недопустимый адрес источника в манифесте не повторяется в сообщении об ошибке: в адресе могли быть учётные данные.
    [Theory]
    [InlineData("https://CANARY_USER:CANARY_PASSWORD@feeds.example.com/v3/index.json")]
    [InlineData("https://feeds.example.com/v3/index.json?token=CANARY_PASSWORD")]
    [InlineData("ftp://CANARY_USER:CANARY_PASSWORD@feeds.example.com/")]
    public void T35_An_invalid_source_url_in_the_manifest_is_reported_without_repeating_the_url(string url)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var path = Path.Combine(directory.CacheRoot, ManifestPath);
        File.WriteAllText(path, File.ReadAllText(path).Replace(FixtureDefaults.NuGetOrgUrl, url, StringComparison.Ordinal));

        var exception = Assert.Throws<CacheException>(() => CacheStore.OpenSnapshot(directory.CacheRoot, CacheTestWrite.AnonymousPolicy()));

        Assert.Contains("manifest.json", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("CANARY_", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(url, exception.Message, StringComparison.Ordinal);
    }

    // Повреждённый манифест — не «другая схема»: collect перезаписывает его первым шагом, и кеш снова открывается.
    [Fact]
    public void Writer_keeps_working_over_a_damaged_manifest_and_WriteManifest_replaces_it()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, ManifestPath), "{ \"schemaVersion\"");

        CacheWriter.Open(directory.CacheRoot).WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));

        Assert.Equal([NuGetOrg], CacheStore.OpenSnapshot(directory.CacheRoot, CacheTestWrite.AnonymousPolicy()).Sources);
    }

    // ---- Каталог без манифеста ----

    [Fact]
    public void Writer_refuses_a_directory_that_is_not_a_cache_and_changes_nothing()
    {
        using var directory = new CacheTestDirectory();
        Directory.CreateDirectory(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, "requirements.json"), "{}");

        Assert.Throws<CacheException>(() => CacheWriter.Open(directory.CacheRoot));

        Assert.Equal(["requirements.json"], directory.FilesUnder(directory.CacheRoot));
    }

    // Отказ ничего не удаляет — в том числе наши временные файлы: уборка идёт только после того, как каталог принят.
    [Fact]
    public void Writer_refuses_a_directory_that_is_not_a_cache_and_leaves_even_temp_files_untouched()
    {
        using var directory = new CacheTestDirectory();
        Directory.CreateDirectory(directory.CacheRoot);
        Directory.CreateDirectory(Path.Combine(directory.CacheRoot, "docs"));
        File.WriteAllText(Path.Combine(directory.CacheRoot, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(directory.CacheRoot, "docs", "user-data.0123456789abcdef0123456789abcdef.tmp"), "{");
        var before = directory.TreeImage(directory.CacheRoot);

        var exception = Assert.Throws<CacheException>(() => CacheWriter.Open(directory.CacheRoot));

        Assert.Contains("не кеш", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 2, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [] }""")]
    [InlineData("""{ "schemaVersion": 7, "createdAt": "2026-12-22T10:00:00+00:00", "sourcePriority": "ExplicitPriority", "sources": [ { "name": "nuget.org", "url": "https://api.nuget.org/v3/index.json", "priority": 0, "authenticated": false } ] }""")]
    public void Writer_refuses_a_cache_of_another_schema_and_leaves_temp_files_untouched(string manifest)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, ManifestPath), manifest);
        File.WriteAllText(Path.Combine(directory.CacheRoot, $"manifest.json.{Guid.NewGuid():N}.tmp"), "{");
        File.WriteAllText(Path.Combine(directory.CacheRoot, "sources", $"nuget.org.json.{Guid.NewGuid():N}.tmp"), "{");
        var before = directory.TreeImage(directory.CacheRoot);

        Assert.Throws<CacheException>(() => CacheWriter.Open(directory.CacheRoot));

        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    [Fact]
    public void Writer_accepts_an_empty_directory_and_one_holding_only_our_temp_files_or_hidden_files()
    {
        using var directory = new CacheTestDirectory();
        Directory.CreateDirectory(directory.CacheRoot);
        File.WriteAllText(Path.Combine(directory.CacheRoot, ".DS_Store"), "finder");
        File.WriteAllText(Path.Combine(directory.CacheRoot, $"manifest.json.{Guid.NewGuid():N}.tmp"), "{");

        CacheWriter.Open(directory.CacheRoot).WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));

        Assert.Equal([".DS_Store", "manifest.json"], directory.FilesUnder(directory.CacheRoot));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Snapshot_rejects_an_empty_cache_path(string? path)
        => Assert.ThrowsAny<ArgumentException>(() => CacheStore.OpenSnapshot(path!, CacheTestWrite.AnonymousPolicy()));

    [Fact]
    public void Snapshot_rejects_a_null_policy()
        => Assert.Throws<ArgumentNullException>(() => CacheStore.OpenSnapshot(Path.GetTempPath(), null!));

    // ---- Политика чтения ----

    [Fact]
    public void SnapshotPolicy_rejects_a_negative_ttl()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new SnapshotPolicy(AccessContext.Anonymous, TimeSpan.FromSeconds(-1), CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority));

    [Fact]
    public void SnapshotPolicy_rejects_an_unknown_source_priority()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new SnapshotPolicy(AccessContext.Anonymous, null, CacheTestWrite.Now, (SourcePriorityPolicy)42));

    [Fact]
    public void SnapshotPolicy_rejects_a_null_access_context()
        => Assert.Throws<ArgumentNullException>(() => new SnapshotPolicy(null!, null, CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority));

    private static int SchemaVersionOf(string cacheRoot)
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(cacheRoot, ManifestPath)));
        return document.RootElement.GetProperty("schemaVersion").GetInt32();
    }
}
