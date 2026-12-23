using NuGetResolver.Domain;
using NuGetResolver.Storage;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Атомарная запись кеша (ТЗ §9.3; задача 4, этап 1): временный файл в том же каталоге, затем переименование с
/// заменой; потоки закрыты до переименования; прерванная запись оставляет прежнюю запись читаемой.
/// </summary>
public sealed class CacheAtomicWriteTests
{
    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageId A = PackageId.Create("A");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageVersion Two = PackageVersion.Parse("2.0.0");

    // ---- Прерванная запись ----

    [Fact]
    public void T23_Interrupted_write_leaves_the_previous_record_readable()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);

        // Сбой посреди записи нового индекса: недописанный временный файл остался, переименования не было.
        var temp = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", $"index.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, """{ "id": "A", "source": "nuget.org", "versions": [ "1.0.0", "2.0""");

        var snapshot = Open(directory.CacheRoot);

        Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
        Assert.Empty(snapshot.CorruptedFiles);
    }

    [Fact]
    public void Interrupted_first_write_leaves_no_record_and_no_damage()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        File.Delete(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "index.json"));
        File.WriteAllText(
            Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", $"index.json.{Guid.NewGuid():N}.tmp"),
            """{ "id": "A", "source": "nuget.org", "ver""");

        var snapshot = Open(directory.CacheRoot);

        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, A));
        Assert.Empty(snapshot.CorruptedFiles);
    }

    // ---- Неудачная запись не портит соседей и не оставляет временных файлов ----

    [Fact]
    public void Failed_write_keeps_neighbouring_records_and_leaves_no_temp_file()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var indexPath = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "index.json");
        File.Delete(indexPath);
        Directory.CreateDirectory(indexPath);

        Assert.Throws<CacheException>(() => CacheWriter.Open(directory.CacheRoot).WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, [One, Two])));

        Assert.DoesNotContain(directory.EntriesUnder(directory.CacheRoot), entry => entry.EndsWith(".tmp", StringComparison.Ordinal));
        var snapshot = Open(directory.CacheRoot);
        Assert.True(Assert.IsType<DependencyGroupSet.Known>(CacheTestRead.Found(snapshot, NuGetOrg, "A", One).DependencyGroups).HasNoDependencies);
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, A, One)).IsConfirmed);
    }

    // ---- Замена записи целиком ----

    [Fact]
    public void T21_Rewriting_a_record_replaces_it_as_a_whole_and_leaves_a_single_file()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var writer = CacheWriter.Open(directory.CacheRoot);

        writer.WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, [One, Two]));

        Assert.Equal([One, Two], Open(directory.CacheRoot).GetVersionIndex(NuGetOrg, A)!.Versions);
        Assert.Equal(
            ["1.0.0.json", "index.json"],
            Directory.GetFiles(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // ---- Читатель никогда не видит частичную запись ----

    [Fact]
    public async Task Atomic_write_never_shows_a_partially_written_record_to_a_concurrent_reader()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var rewriting = Task.Run(() =>
        {
            var writer = CacheWriter.Open(directory.CacheRoot);
            for (var round = 0; round < 40; round++)
            {
                writer.WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, round % 2 == 0 ? [One, Two] : [One]));
            }
        });

        for (var round = 0; round < 20; round++)
        {
            var snapshot = Open(directory.CacheRoot);
            var versions = snapshot.GetVersionIndex(NuGetOrg, A)!.Versions;

            Assert.True(versions.SequenceEqual([One]) || versions.SequenceEqual([One, Two]), string.Join(", ", versions));
            Assert.Empty(snapshot.CorruptedFiles);
        }

        await rewriting;

        // Последняя итерация (номер 39) пишет индекс из одной версии.
        Assert.Equal([One], Open(directory.CacheRoot).GetVersionIndex(NuGetOrg, A)!.Versions);
    }

    // Временный файл лежит в каталоге итогового файла (переименование не пересекает файловые системы): каталог,
    // закрытый на запись, не принимает новую запись, а прежняя остаётся читаемой.
    [Fact]
    public void Temp_file_is_created_in_the_directory_of_its_target_so_a_locked_directory_keeps_the_old_record()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var packageDirectory = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a");
        var before = File.ReadAllBytes(Path.Combine(packageDirectory, "index.json"));
        File.SetAttributes(packageDirectory, FileAttributes.ReadOnly);
        try
        {
            if (CanWriteInto(packageDirectory))
            {
                // Права не действуют (например, процесс запущен от root): проверка ничего не доказывает.
                return;
            }

            Assert.Throws<CacheException>(
                () => CacheWriter.Open(directory.CacheRoot).WriteVersionIndex(CacheTestWrite.StandardIndex(NuGetOrg, [One, Two])));

            Assert.Equal(before, File.ReadAllBytes(Path.Combine(packageDirectory, "index.json")));
            Assert.Equal([One], Open(directory.CacheRoot).GetVersionIndex(NuGetOrg, A)!.Versions);
        }
        finally
        {
            File.SetAttributes(packageDirectory, FileAttributes.Normal);
        }
    }

    private static bool CanWriteInto(string directory)
    {
        var probe = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---- Потоки закрыты до переименования: после записи файл можно открыть на запись и прочитать целиком ----

    [Fact]
    public void Written_files_are_closed_after_the_write()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);

        foreach (var relative in directory.FilesUnder(directory.CacheRoot))
        {
            using var stream = new FileStream(Path.Combine(directory.CacheRoot, relative), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(stream.Length > 0, relative);
        }
    }

    private static FileMetadataSnapshot Open(string cacheRoot) => CacheStore.OpenSnapshot(cacheRoot, CacheTestWrite.AnonymousPolicy());
}
