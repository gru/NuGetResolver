using System.Text.Json;
using System.Text.RegularExpressions;
using NuGetResolver.Domain;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Раскладка кеша версии схемы 1 (задача 4, этап 1): пять видов файлов в предписанных местах, имена файлов — только
/// безопасные ключи, содержимое файлов — предписанные поля и ничего лишнего.
/// </summary>
public sealed class CacheLayoutTests
{
    private static readonly Regex SafeName = new("^(?:[a-z0-9._-]|%[0-9a-f]{2})+$", RegexOptions.CultureInvariant);

    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageId Serilog = PackageId.Create("Serilog");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly SourcedPackageIdentity Identity = new(NuGetOrg, Serilog, One);

    // ---- Места пяти видов файлов ----

    [Fact]
    public void Written_cache_consists_of_exactly_the_five_kinds_of_files_in_their_places()
    {
        using var directory = new CacheTestDirectory();
        var writer = WriteEverything(directory.CacheRoot);

        Assert.Equal(
            [
                "availability/anonymous/nuget.org/serilog/1.0.0.json",
                "manifest.json",
                "packages/nuget.org/serilog/1.0.0.json",
                "packages/nuget.org/serilog/index.json",
                "sources/nuget.org.json",
            ],
            directory.FilesUnder(directory.CacheRoot));
    }

    // Ни одно имя источника, ID, версии или контекста доступа не становится именем файла как есть.
    [Fact]
    public void Every_file_and_directory_name_under_the_cache_root_is_a_safe_key()
    {
        using var directory = new CacheTestDirectory();
        var source = new PackageSource("My Internal Feed", "https://feeds.example.com/internal/v3/index.json");
        var id = PackageId.Create("Company.Core");
        var version = PackageVersion.Parse("1.0.0-Beta.1");
        var identity = new SourcedPackageIdentity(source, id, version);
        var writer = CacheWriter.Open(directory.CacheRoot);

        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(source, 0)]));
        writer.WriteSourceState(source, SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"), CacheTestWrite.WrittenAt);
        writer.WriteVersionIndex(new PackageVersionIndex(source, id, [version], Completeness.Incomplete(MetadataUnavailableReason.TemporaryFailure), CacheTestWrite.WrittenAt));
        writer.WriteVersionMetadata(new PackageVersionMetadata(identity, DependencyGroupSet.NoDependencies(), new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected)));
        writer.WriteAvailability(identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Create("user:alice")));

        var names = Directory.GetFileSystemEntries(directory.CacheRoot, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Equal(13, names.Length);
        Assert.All(names, name => Assert.Matches(SafeName, name));
        Assert.Contains("my%20internal%20feed", names);
        Assert.Contains("user%3aalice", names);
    }

    [Fact]
    public void Files_are_UTF8_JSON_objects_without_BOM()
    {
        using var directory = new CacheTestDirectory();
        WriteEverything(directory.CacheRoot);

        foreach (var relative in directory.FilesUnder(directory.CacheRoot))
        {
            var bytes = File.ReadAllBytes(Path.Combine(directory.CacheRoot, relative));

            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"{relative}: BOM.");
            using var document = JsonDocument.Parse(bytes);
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        }
    }

    // ---- Содержимое файлов: предписанные поля и ничего лишнего ----

    [Fact]
    public void Manifest_file_holds_schema_version_creation_time_priority_policy_and_only_source_name_url_priority_and_authenticated_flag()
    {
        using var directory = new CacheTestDirectory();
        WriteEverything(directory.CacheRoot);

        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.CacheRoot, "manifest.json")));
        var root = document.RootElement;

        Assert.Equal(["schemaVersion", "createdAt", "sourcePriority", "sources"], root.EnumerateObject().Select(static property => property.Name));
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("ExplicitPriority", root.GetProperty("sourcePriority").GetString());

        var source = Assert.Single(root.GetProperty("sources").EnumerateArray());
        Assert.Equal(["name", "url", "priority", "authenticated"], source.EnumerateObject().Select(static property => property.Name));
        Assert.Equal("nuget.org", source.GetProperty("name").GetString());
        Assert.Equal(FixtureDefaults.NuGetOrgUrl, source.GetProperty("url").GetString());
        Assert.Equal(0, source.GetProperty("priority").GetInt32());
        Assert.True(source.GetProperty("authenticated").GetBoolean());
    }

    [Fact]
    public void Source_state_file_holds_name_url_state_reason_detail_and_check_time()
    {
        using var directory = new CacheTestDirectory();
        CacheWriter.Open(directory.CacheRoot)
            .WriteSourceState(NuGetOrg, SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"), CacheTestWrite.WrittenAt);

        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.CacheRoot, "sources", "nuget.org.json")));
        var root = document.RootElement;

        Assert.Equal(["name", "url", "state", "reason", "detail", "checkedAt"], root.EnumerateObject().Select(static property => property.Name));
        Assert.Equal("Unavailable", root.GetProperty("state").GetString());
        Assert.Equal("SourceAccessDenied", root.GetProperty("reason").GetString());
        Assert.Equal("service index", root.GetProperty("detail").GetString());
        Assert.Equal(CacheTestWrite.WrittenAt, root.GetProperty("checkedAt").GetDateTimeOffset());
    }

    [Fact]
    public void Index_file_holds_id_source_versions_completeness_reason_detail_and_update_time()
    {
        using var directory = new CacheTestDirectory();
        CacheWriter.Open(directory.CacheRoot).WriteVersionIndex(
            new PackageVersionIndex(NuGetOrg, Serilog, [One, PackageVersion.Parse("2.10.0")], Completeness.Incomplete(MetadataUnavailableReason.TemporaryFailure, "429"), CacheTestWrite.WrittenAt));

        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "serilog", "index.json")));
        var root = document.RootElement;

        Assert.Equal(
            ["id", "source", "versions", "completeness", "reason", "detail", "updatedAt"],
            root.EnumerateObject().Select(static property => property.Name));
        Assert.Equal("Serilog", root.GetProperty("id").GetString());
        Assert.Equal("nuget.org", root.GetProperty("source").GetString());
        Assert.Equal(["1.0.0", "2.10.0"], root.GetProperty("versions").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal("Incomplete", root.GetProperty("completeness").GetString());
        Assert.Equal("TemporaryFailure", root.GetProperty("reason").GetString());
        Assert.Equal("429", root.GetProperty("detail").GetString());
        Assert.Equal(CacheTestWrite.WrittenAt, root.GetProperty("updatedAt").GetDateTimeOffset());
    }

    [Fact]
    public void Version_file_holds_id_version_source_dependency_groups_assets_listed_hash_and_retrieved_time()
    {
        using var directory = new CacheTestDirectory();
        CacheWriter.Open(directory.CacheRoot).WriteVersionMetadata(new PackageVersionMetadata(
            Identity,
            DependencyGroupSet.FromGroups(
            [
                new DependencyGroup(TargetFrameworks.ParseFromFeed("net8.0"), [new PackageDependency(PackageId.Create("B"), PackageVersionRange.Parse("[1.0.0,)"), TargetFrameworks.ParseFromFeed("net8.0"))], "net8.0"),
            ]),
            PackageAssets.FromFolders([new PackageAssetFolder("lib", [TargetFrameworks.ParseFromFeed("net8.0")])]),
            ListedStatus.Unlisted,
            "sha512-QUJD",
            CacheTestWrite.WrittenAt));

        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "serilog", "1.0.0.json")));
        var root = document.RootElement;

        Assert.Equal(
            ["id", "version", "source", "dependencyGroups", "assets", "listed", "contentHash", "retrievedAt"],
            root.EnumerateObject().Select(static property => property.Name));
        Assert.Equal("Serilog", root.GetProperty("id").GetString());
        Assert.Equal("1.0.0", root.GetProperty("version").GetString());
        Assert.Equal("nuget.org", root.GetProperty("source").GetString());

        // dependencyGroups хранит строку TFM так, как её отдал feed.
        var group = Assert.Single(root.GetProperty("dependencyGroups").EnumerateArray());
        Assert.Equal("net8.0", group.GetProperty("framework").GetString());
        var dependency = Assert.Single(group.GetProperty("dependencies").EnumerateArray());
        Assert.Equal("B", dependency.GetProperty("id").GetString());
        Assert.Equal("[1.0.0, )", dependency.GetProperty("range").GetString());

        Assert.Equal(["net8.0"], root.GetProperty("assets").GetProperty("known").GetProperty("lib").EnumerateArray().Select(static item => item.GetString()));
        Assert.Equal("Unlisted", root.GetProperty("listed").GetString());
        Assert.Equal("sha512-QUJD", root.GetProperty("contentHash").GetString());
        Assert.Equal(CacheTestWrite.WrittenAt, root.GetProperty("retrievedAt").GetDateTimeOffset());
    }

    [Fact]
    public void Availability_file_holds_status_reason_attempts_http_status_check_time_and_access_context_id()
    {
        using var directory = new CacheTestDirectory();
        CacheWriter.Open(directory.CacheRoot).WriteAvailability(Identity, DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, 429, CacheTestWrite.WrittenAt, AccessContext.Create("user:alice")));

        using var document = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(directory.CacheRoot, "availability", "user%3aalice", "nuget.org", "serilog", "1.0.0.json")));
        var root = document.RootElement;

        Assert.Equal(
            ["status", "reason", "attempts", "httpStatus", "checkedAt", "accessContext"],
            root.EnumerateObject().Select(static property => property.Name));
        Assert.Equal("Unknown", root.GetProperty("status").GetString());
        Assert.Equal("TemporaryFailure", root.GetProperty("reason").GetString());
        Assert.Equal(3, root.GetProperty("attempts").GetInt32());
        Assert.Equal(429, root.GetProperty("httpStatus").GetInt32());
        Assert.Equal(CacheTestWrite.WrittenAt, root.GetProperty("checkedAt").GetDateTimeOffset());
        Assert.Equal("user:alice", root.GetProperty("accessContext").GetString());
    }

    [Fact]
    public void Absent_optional_values_are_written_as_explicit_null()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);

        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        writer.WriteVersionIndex(new PackageVersionIndex(NuGetOrg, Serilog, [], Completeness.Complete, CacheTestWrite.WrittenAt));
        writer.WriteVersionMetadata(new PackageVersionMetadata(Identity, new DependencyGroupSet.Unknown(MetadataUnavailableReason.NotCollected), new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected)));
        writer.WriteAvailability(Identity, DownloadAvailability.NotChecked(AccessContext.Anonymous));

        Assert.Contains("\"state\": \"Available\"", Read(directory, "sources/nuget.org.json"), StringComparison.Ordinal);
        Assert.Contains("\"reason\": null", Read(directory, "sources/nuget.org.json"), StringComparison.Ordinal);
        Assert.Contains("\"reason\": null", Read(directory, "packages/nuget.org/serilog/index.json"), StringComparison.Ordinal);
        Assert.Contains("\"versions\": []", Read(directory, "packages/nuget.org/serilog/index.json"), StringComparison.Ordinal);
        Assert.Contains("\"contentHash\": null", Read(directory, "packages/nuget.org/serilog/1.0.0.json"), StringComparison.Ordinal);
        Assert.Contains("\"retrievedAt\": null", Read(directory, "packages/nuget.org/serilog/1.0.0.json"), StringComparison.Ordinal);
        Assert.Contains("\"httpStatus\": null", Read(directory, "availability/anonymous/nuget.org/serilog/1.0.0.json"), StringComparison.Ordinal);
        Assert.Contains("\"checkedAt\": null", Read(directory, "availability/anonymous/nuget.org/serilog/1.0.0.json"), StringComparison.Ordinal);
    }

    // ---- Манифест ----

    [Fact]
    public void Manifest_keeps_sources_in_the_declared_order_with_their_priorities()
    {
        var first = new PackageSource("first", "https://feeds.example.com/first/v3/index.json");
        var second = new PackageSource("second", "https://feeds.example.com/second/v3/index.json");

        var manifest = new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.Unordered, [new(second, 5), new(first, 1)]);

        Assert.Equal([second, first], manifest.Sources.Select(static entry => entry.Source));
        Assert.Equal(CacheManifest.CurrentSchemaVersion, manifest.SchemaVersion);
    }

    [Fact]
    public void Manifest_rejects_two_sources_whose_names_differ_only_by_case()
    {
        var lower = new PackageSource("nuget.org", "https://api.nuget.org/v3/index.json");
        var mixed = new PackageSource("NuGet.org", "https://internal.example.com/v3/index.json");

        Assert.Throws<ArgumentException>(
            () => new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new(lower, 0), new(mixed, 1)]));
    }

    [Fact]
    public void Manifest_rejects_a_repeated_source()
    {
        var source = new PackageSource("nuget.org", "https://api.nuget.org/v3/index.json");

        Assert.Throws<ArgumentException>(
            () => new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new(source, 0), new(source, 1)]));
    }

    [Fact]
    public void Manifest_rejects_an_empty_source_list()
        => Assert.Throws<ArgumentException>(
            () => new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, []));

    // ---- Snapshot над манифестом ----

    [Fact]
    public void Snapshot_sources_follow_the_manifest_priority_then_the_declared_order()
    {
        using var directory = new CacheTestDirectory();
        var first = new PackageSource("first", "https://feeds.example.com/first/v3/index.json");
        var second = new PackageSource("second", "https://feeds.example.com/second/v3/index.json");
        var third = new PackageSource("third", "https://feeds.example.com/third/v3/index.json");
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new(second, 5), new(first, 1), new(third, 5)]));

        var snapshot = CacheStore.OpenSnapshot(directory.CacheRoot, new SnapshotPolicy(AccessContext.Anonymous, null, CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority));

        Assert.Equal([first, second, third], snapshot.Sources);
    }

    [Fact]
    public void Snapshot_priority_comes_from_the_policy_of_the_run_not_from_the_manifest()
    {
        using var directory = new CacheTestDirectory();
        CacheWriter.Open(directory.CacheRoot)
            .WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new(NuGetOrg, 0)]));

        var snapshot = CacheStore.OpenSnapshot(directory.CacheRoot, new SnapshotPolicy(AccessContext.Anonymous, null, CacheTestWrite.Now, SourcePriorityPolicy.Unordered));

        Assert.Equal(SourcePriorityPolicy.Unordered, snapshot.SourcePriority);
    }

    // ---- Открытие записи ----

    [Fact]
    public void Writer_open_creates_a_missing_cache_root_including_intermediate_directories()
    {
        using var directory = new CacheTestDirectory();
        var root = Path.Combine(directory.TestRoot, "deeply", "nested", "cache");

        var writer = CacheWriter.Open(root);

        Assert.Equal(Path.GetFullPath(root), writer.CacheRoot);
        Assert.True(Directory.Exists(root), root);
    }

    [Fact]
    public void Writer_rejects_a_path_that_is_a_file()
    {
        using var directory = new CacheTestDirectory();
        var file = Path.Combine(directory.TestRoot, "not-a-directory");
        File.WriteAllText(file, "x");

        Assert.Throws<CacheException>(() => CacheWriter.Open(file));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Writer_rejects_an_empty_path(string? path)
        => Assert.ThrowsAny<ArgumentException>(() => CacheWriter.Open(path!));

    private static CacheWriter WriteEverything(string cacheRoot)
    {
        var writer = CacheWriter.Open(cacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0, authenticated: true)]));
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        writer.WriteVersionIndex(new PackageVersionIndex(NuGetOrg, Serilog, [One], Completeness.Complete, CacheTestWrite.WrittenAt));
        writer.WriteVersionMetadata(new PackageVersionMetadata(Identity, DependencyGroupSet.NoDependencies(), new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected)));
        writer.WriteAvailability(Identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Anonymous));
        return writer;
    }

    private static string Read(CacheTestDirectory directory, string relative) =>
        File.ReadAllText(Path.Combine(directory.CacheRoot, relative));
}
