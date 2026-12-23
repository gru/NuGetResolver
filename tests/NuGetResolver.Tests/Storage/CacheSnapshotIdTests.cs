using System.Text.RegularExpressions;
using NuGetResolver.Domain;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Идентификатор snapshot'а (задача 4, этап 1): SHA-256 по отсортированным парам (относительный путь, содержимое)
/// всех файлов кеша и по политике. Одинаковое содержимое — одинаковый идентификатор; любое изменение — другой.
/// </summary>
public sealed class CacheSnapshotIdTests
{
    private static readonly Regex LowerHex = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageId A = PackageId.Create("A");

    private static readonly SourcedPackageIdentity Identity = new(NuGetOrg, A, PackageVersion.Parse("1.0.0"));

    [Fact]
    public void SnapshotId_is_64_lower_case_hex_characters()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);

        Assert.Matches(LowerHex, Open(directory.CacheRoot).SnapshotId);
    }

    // ---- Одинаковое содержимое → одинаковый идентификатор ----

    [Fact]
    public void Identical_trees_give_the_same_SnapshotId_whatever_the_cache_location()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        CacheTestWrite.WriteStandard(directory.OtherCacheRoot);

        Assert.Equal(Open(directory.OtherCacheRoot).SnapshotId, Open(directory.CacheRoot).SnapshotId);
    }

    // Повторная запись тех же данных (повторный collect без изменений) не меняет идентификатор.
    [Fact]
    public void T21_Rewriting_the_same_records_keeps_the_SnapshotId()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var before = Open(directory.CacheRoot).SnapshotId;

        CacheTestWrite.WriteStandard(directory.CacheRoot);

        Assert.Equal(before, Open(directory.CacheRoot).SnapshotId);
    }

    [Fact]
    public void Reopening_the_same_tree_gives_the_same_SnapshotId()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);

        Assert.Equal(Open(directory.CacheRoot).SnapshotId, Open(directory.CacheRoot).SnapshotId);
    }

    // ---- Любое изменение → другой идентификатор ----

    [Theory]
    [InlineData("manifest")]
    [InlineData("source-state")]
    [InlineData("index")]
    [InlineData("version-metadata")]
    [InlineData("availability")]
    [InlineData("extra-unknown-file")]
    [InlineData("removed-file")]
    public void Any_change_to_any_file_gives_a_different_SnapshotId(string changed)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var before = Open(directory.CacheRoot).SnapshotId;

        Change(directory.CacheRoot, changed);

        Assert.NotEqual(before, Open(directory.CacheRoot).SnapshotId);
    }

    [Theory]
    [InlineData("access-context")]
    [InlineData("availability-ttl")]
    [InlineData("source-priority")]
    public void Any_change_to_the_policy_gives_a_different_SnapshotId(string changed)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var before = Open(directory.CacheRoot).SnapshotId;

        var policy = changed switch
        {
            "access-context" => new SnapshotPolicy(AccessContext.Create("user:alice"), null, CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority),
            "availability-ttl" => new SnapshotPolicy(AccessContext.Anonymous, TimeSpan.FromHours(24), CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority),
            "source-priority" => new SnapshotPolicy(AccessContext.Anonymous, null, CacheTestWrite.Now, SourcePriorityPolicy.Unordered),
            _ => throw new ArgumentOutOfRangeException(nameof(changed), changed, "Неизвестное изменение политики."),
        };

        Assert.NotEqual(before, CacheStore.OpenSnapshot(directory.CacheRoot, policy).SnapshotId);
    }

    // Без срока актуальности момент времени ни на что не влияет и идентификатор не меняет; со сроком — входит в него.
    [Fact]
    public void Now_is_part_of_the_SnapshotId_only_when_a_ttl_is_set()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var atNine = CacheTestWrite.Now;
        var atTen = atNine.AddHours(1);

        Assert.Equal(
            CacheStore.OpenSnapshot(directory.CacheRoot, new SnapshotPolicy(AccessContext.Anonymous, null, atTen, SourcePriorityPolicy.ExplicitPriority)).SnapshotId,
            CacheStore.OpenSnapshot(directory.CacheRoot, new SnapshotPolicy(AccessContext.Anonymous, null, atNine, SourcePriorityPolicy.ExplicitPriority)).SnapshotId);
        Assert.NotEqual(
            CacheStore.OpenSnapshot(directory.CacheRoot, new SnapshotPolicy(AccessContext.Anonymous, TimeSpan.FromHours(24), atTen, SourcePriorityPolicy.ExplicitPriority)).SnapshotId,
            CacheStore.OpenSnapshot(directory.CacheRoot, new SnapshotPolicy(AccessContext.Anonymous, TimeSpan.FromHours(24), atNine, SourcePriorityPolicy.ExplicitPriority)).SnapshotId);
    }

    // ---- Временный файл после сбоя ----

    // Прерванная запись: в каталоге остался временный файл с недописанным содержимым.
    [Fact]
    public void T23_A_leftover_temp_file_is_ignored_by_the_snapshot_and_does_not_change_the_SnapshotId()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var before = Open(directory.CacheRoot).SnapshotId;
        var temp = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", $"index.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, """{ "id": "A", "source": "nuget.org", "versions": [ "1.0.0", "2.0""");

        var snapshot = Open(directory.CacheRoot);

        Assert.Equal(before, snapshot.SnapshotId);
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.Equal([PackageVersion.Parse("1.0.0")], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
    }

    // Чтение кеш не меняет: идущий в другом процессе сбор не должен лишиться своего временного файла.
    [Fact]
    public void Opening_a_snapshot_does_not_delete_a_temp_file()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var temp = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", $"index.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, "{");

        Open(directory.CacheRoot);

        Assert.True(File.Exists(temp), temp);
    }

    [Fact]
    public void A_leftover_temp_file_is_removed_when_the_cache_is_opened_for_writing()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var temp = Path.Combine(directory.CacheRoot, $"manifest.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, "{");

        CacheWriter.Open(directory.CacheRoot);

        Assert.False(File.Exists(temp), temp);
    }

    // Идентификатор — SHA-256 содержимого дерева и политики: фиксированное дерево даёт одно и то же значение
    // от запуска к запуску (закреплено значением, вычисленным при введении формата).
    [Fact]
    public void SnapshotId_of_a_fixed_tree_is_reproducible_across_runs()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);

        Assert.Equal(CacheTestSupportValues.StandardTreeSnapshotId, Open(directory.CacheRoot).SnapshotId);
    }

    private static FileMetadataSnapshot Open(string cacheRoot) => CacheStore.OpenSnapshot(cacheRoot, CacheTestWrite.AnonymousPolicy());

    private static void Change(string cacheRoot, string changed)
    {
        var writer = CacheWriter.Open(cacheRoot);
        switch (changed)
        {
            case "manifest":
                writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt.AddMinutes(1), SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));
                break;
            case "source-state":
                writer.WriteSourceState(NuGetOrg, SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied), CacheTestWrite.WrittenAt);
                break;
            case "index":
                writer.WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, [PackageVersion.Parse("1.0.0"), PackageVersion.Parse("2.0.0")]));
                break;
            case "version-metadata":
                writer.WriteVersionMetadata(new PackageVersionMetadata(
                    Identity,
                    DependencyGroupSet.FromGroups(
                    [
                        new DependencyGroup(TargetFrameworks.ParseFromFeed("net8.0"), [new PackageDependency(PackageId.Create("B"), PackageVersionRange.Parse("[1.0.0,)"), TargetFrameworks.ParseFromFeed("net8.0"))]),
                    ]),
                    new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected)));
                break;
            case "availability":
                writer.WriteAvailability(Identity, DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CacheTestWrite.WrittenAt, AccessContext.Anonymous));
                break;
            case "extra-unknown-file":
                File.WriteAllText(Path.Combine(cacheRoot, "notes.txt"), "not a cache record");
                break;
            case "removed-file":
                File.Delete(Path.Combine(cacheRoot, "availability", "anonymous", "nuget.org", "a", "1.0.0.json"));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(changed), changed, "Неизвестное изменение.");
        }
    }
}

/// <summary>Закреплённые значения формата, вычисленные при его введении.</summary>
internal static class CacheTestSupportValues
{
    /// <summary>
    /// SnapshotId стандартного кеша (<see cref="CacheTestWrite.WriteStandard"/>) в анонимной политике без срока —
    /// значение, полученное в отдельном процессе при введении формата. Любое изменение сериализации записей или
    /// состава хеша меняет его: тогда значение пересчитывается тем же способом, а изменение отмечается в отчёте.
    /// </summary>
    public const string StandardTreeSnapshotId = "3ab49aa737ffdcf74494101a3993487b0496608657482c4f4c087ec0ab8f5f15";
}
