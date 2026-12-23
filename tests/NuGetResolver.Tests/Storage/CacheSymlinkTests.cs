using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Факт с символическими ссылками: пропускается, если платформа не даёт их создавать (Windows без прав разработчика).
/// </summary>
internal sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute()
    {
        if (!Symlinks.AreSupported())
        {
            Skip = "Символические ссылки недоступны на этой платформе.";
        }
    }
}

/// <summary>Проверка поддержки символических ссылок — один раз на запуск набора, во временном каталоге.</summary>
internal static class Symlinks
{
    private static readonly Lazy<bool> Supported = new(static () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "nuget-resolver-symlink-probe", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "target"));
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), Path.Combine(root, "target"));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Временный каталог прибирает операционная система.
            }
        }
    });

    public static bool AreSupported() => Supported.Value;
}

/// <summary>
/// Символические ссылки в кеше (ТЗ §9.2 «не допускать path traversal», §9.3 «выявление повреждённых записей»; задача 4:
/// «ни один путь не выходит за пределы корня кеша»). Запись не следует по ссылке — файл не появляется за пределами
/// корня; чтение ссылку не обходит и не читает, а ссылку на месте записи или её каталога сообщает как повреждение.
/// </summary>
public sealed class CacheSymlinkTests
{
    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageId A = PackageId.Create("A");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageVersion Two = PackageVersion.Parse("2.0.0");

    [SymlinkFact]
    public void Writing_through_a_symlinked_directory_is_refused_and_nothing_lands_outside_the_cache()
    {
        using var directory = new CacheTestDirectory();
        var outsidePackages = Path.Combine(directory.TestRoot, "outside-packages");
        var outsideAvailability = Path.Combine(directory.TestRoot, "outside-availability");
        Directory.CreateDirectory(outsidePackages);
        Directory.CreateDirectory(outsideAvailability);
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var package = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a");
        Directory.Delete(package, recursive: true);
        Directory.CreateSymbolicLink(package, outsidePackages);
        var availability = Path.Combine(directory.CacheRoot, "availability", "anonymous");
        Directory.Delete(availability, recursive: true);
        Directory.CreateSymbolicLink(availability, outsideAvailability);
        var identity = new SourcedPackageIdentity(NuGetOrg, A, One);
        var writer = CacheWriter.Open(directory.CacheRoot);

        var index = Assert.Throws<CacheException>(() => writer.WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, [One])));
        var metadata = Assert.Throws<CacheException>(() => writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(identity)));
        var probe = Assert.Throws<CacheException>(() => writer.WriteAvailability(identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Anonymous)));

        Assert.All(new[] { index, metadata, probe }, exception => Assert.Contains("символическая ссылка", exception.Message, StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(outsidePackages));
        Assert.Empty(Directory.GetFileSystemEntries(outsideAvailability));
    }

    // Ссылка на месте записи: за ней может быть что угодно, поэтому запись читается как повреждённая, а не
    // пропускается молча — читатель прежде не сообщал о ней вовсе.
    [SymlinkTheory]
    [MemberData(nameof(Records))]
    public void T23_A_symlink_in_place_of_a_record_is_reported_as_corrupted_and_read_as_missing(string kind)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var (relative, address) = CacheCorruptionTests.Kinds[kind];
        var target = Path.Combine(directory.TestRoot, "outside", Path.GetFileName(relative));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var path = Path.Combine(directory.CacheRoot, relative);
        File.Move(path, target);
        File.CreateSymbolicLink(path, target);

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal([relative], snapshot.CorruptedFiles);
        var repository = CacheTestWrite.Repository(b => b.Package("A", p => p.Version("1.0.0", v => v.Available(httpStatus: 206))));
        var answer = CacheTestRead.All(snapshot, repository).Single(item => item.Address == address).Result;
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
            default:
                Assert.Equal(MetadataUnavailableReason.Corrupted, Assert.IsType<SourceState.Unavailable>(answer).Reason);
                break;
        }
    }

    public static IEnumerable<object?[]> Records() => CacheCorruptionTests.Kinds.Keys.Select(kind => new object?[] { kind });

    [SymlinkFact]
    public void T23_A_manifest_that_is_a_symlink_is_a_CacheException()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var target = Path.Combine(directory.TestRoot, "outside-manifest.json");
        var path = Path.Combine(directory.CacheRoot, "manifest.json");
        File.Move(path, target);
        File.CreateSymbolicLink(path, target);

        var exception = Assert.Throws<CacheException>(() => CacheTestWrite.OpenAnonymous(directory.CacheRoot));

        Assert.Equal("manifest.json", exception.Path);
        Assert.Contains("символическая ссылка", exception.Message, StringComparison.Ordinal);
    }

    // Ссылка-каталог на месте каталога записей: всё, что за ней, для snapshot'а отсутствует, и путь ссылки назван.
    [SymlinkFact]
    public void T23_A_symlinked_package_directory_is_reported_and_what_is_behind_it_is_not_read()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var package = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a");
        var outside = Path.Combine(directory.TestRoot, "outside-packages");
        Directory.Move(package, outside);
        Directory.CreateSymbolicLink(package, outside);

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal(["packages/nuget.org/a"], snapshot.CorruptedFiles);
        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, A));
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(new SourcedPackageIdentity(NuGetOrg, A, One)));
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(NuGetOrg));
        var result = CacheTestWrite.Search(snapshot, TestRequirements.Roots(("A", "[1.0.0]")).Build());
        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Contains(result.Incompleteness, static item => item.Kind == IncompletenessKind.IndexNotCollected && item.IsCollectable);
    }

    // Файл-ссылка на месте записи заменяется целиком: переименование поверх неё, цель ссылки не трогается.
    [SymlinkFact]
    public void A_file_symlink_is_replaced_whole_by_the_next_write_and_its_target_stays_untouched()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var relative = "packages/nuget.org/a/index.json";
        var target = Path.Combine(directory.TestRoot, "outside", "index.json");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var path = Path.Combine(directory.CacheRoot, relative);
        File.Move(path, target);
        var targetBytes = File.ReadAllBytes(target);
        File.CreateSymbolicLink(path, target);

        CacheWriter.Open(directory.CacheRoot).WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, [One, Two]));

        Assert.Equal(targetBytes, File.ReadAllBytes(target));
        Assert.False(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.Equal([One, Two], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
    }

    // Удаление, как и запись, не следует по ссылке-каталогу на пути: иначе RemoveVersionMetadata удалял бы файл
    // за пределами корня кеша.
    [SymlinkFact]
    public void Removing_a_version_metadata_through_a_symlinked_package_directory_is_refused_and_nothing_is_deleted_outside()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var package = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a");
        var outside = Path.Combine(directory.TestRoot, "outside-packages");
        Directory.Move(package, outside);
        Directory.CreateSymbolicLink(package, outside);
        var outsideMetadata = Path.Combine(outside, "1.0.0.json");
        var before = File.ReadAllBytes(outsideMetadata);

        var exception = Assert.Throws<CacheException>(() => CacheWriter.Open(directory.CacheRoot).RemoveVersionMetadata(new SourcedPackageIdentity(NuGetOrg, A, One)));

        Assert.Equal("packages/nuget.org/a/1.0.0.json", exception.Path);
        Assert.Equal(before, File.ReadAllBytes(outsideMetadata));
        Assert.Equal(["1.0.0.json", "index.json"], [.. Directory.GetFiles(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal)]);
    }

    [SymlinkFact]
    public void Removing_source_data_through_a_symlinked_packages_directory_is_refused_and_nothing_is_deleted_outside()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var packages = Path.Combine(directory.CacheRoot, "packages");
        var outside = Path.Combine(directory.TestRoot, "outside-packages");
        Directory.Move(packages, outside);
        Directory.CreateSymbolicLink(packages, outside);
        var before = directory.TreeImage(outside);

        var exception = Assert.Throws<CacheException>(() => CacheWriter.Open(directory.CacheRoot).RemoveSourceData(NuGetOrg));

        Assert.Equal("packages/nuget.org", exception.Path);
        Assert.Equal(before, directory.TreeImage(outside));
        Assert.Equal(["nuget.org.json"], [.. Directory.GetFiles(Path.Combine(directory.CacheRoot, "sources")).Select(Path.GetFileName)]);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(directory.CacheRoot, "availability", "anonymous", "nuget.org", "a")));
    }

    // Сам удаляемый каталог источника — ссылка: удаляется только ссылка, цель не тронута.
    [SymlinkFact]
    public void Removing_source_data_whose_own_directory_is_a_symlink_removes_the_link_only()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var sourceDirectory = Path.Combine(directory.CacheRoot, "packages", "nuget.org");
        var outside = Path.Combine(directory.TestRoot, "outside-packages");
        Directory.Move(sourceDirectory, outside);
        Directory.CreateSymbolicLink(sourceDirectory, outside);
        var before = directory.TreeImage(outside);

        CacheWriter.Open(directory.CacheRoot).RemoveSourceData(NuGetOrg);

        Assert.False(Directory.Exists(sourceDirectory));
        Assert.Equal(before, directory.TreeImage(outside));
        Assert.Equal(["manifest.json"], directory.FilesUnder(directory.CacheRoot));
    }

    // Ссылка на месте записи меняет ответы snapshot'а (CorruptedFiles, Missing(Corrupted) вместо Missing(NotCollected))
    // — значит, меняет и идентификатор: кеш со ссылкой, кеш с записью и кеш без записи — три разных snapshot'а.
    [SymlinkFact]
    public void A_symlink_in_the_place_of_a_record_changes_the_SnapshotId_like_a_change_of_content()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var intact = CacheTestWrite.OpenAnonymous(directory.CacheRoot).SnapshotId;
        var relative = "packages/nuget.org/a/1.0.0.json";
        var target = Path.Combine(directory.TestRoot, "outside", "1.0.0.json");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var path = Path.Combine(directory.CacheRoot, relative);
        File.Move(path, target);
        File.CreateSymbolicLink(path, target);
        var linked = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        File.Delete(path);
        var missing = CacheTestWrite.OpenAnonymous(directory.CacheRoot).SnapshotId;

        Assert.NotEqual(intact, linked.SnapshotId);
        Assert.NotEqual(missing, linked.SnapshotId);
        Assert.NotEqual(intact, missing);
        Assert.Equal([relative], linked.CorruptedFiles);
    }

    // Кеш, открытый по пути-ссылке на сам корень, — легальный случай: ссылки внутри корня на него не распространяются.
    [SymlinkFact]
    public void The_cache_root_itself_may_be_opened_through_a_symlink()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var linkedRoot = Path.Combine(directory.TestRoot, "linked-cache");
        Directory.CreateSymbolicLink(linkedRoot, directory.CacheRoot);

        var writer = CacheWriter.Open(linkedRoot);
        writer.WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, [One, Two]));
        var snapshot = CacheStore.OpenSnapshot(linkedRoot, CacheTestWrite.AnonymousPolicy());

        Assert.Equal([NuGetOrg], snapshot.Sources);
        Assert.Empty(snapshot.CorruptedFiles);
        Assert.Equal([One, Two], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
    }
}

/// <summary>Теория с символическими ссылками: пропускается там, где их нельзя создать.</summary>
internal sealed class SymlinkTheoryAttribute : TheoryAttribute
{
    public SymlinkTheoryAttribute()
    {
        if (!Symlinks.AreSupported())
        {
            Skip = "Символические ссылки недоступны на этой платформе.";
        }
    }
}
