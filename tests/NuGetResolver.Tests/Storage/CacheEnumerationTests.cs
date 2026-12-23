using NuGetResolver.Domain;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Перечисление кеша (задача 9; команда <c>cache verify</c>): <see cref="FileMetadataSnapshot.Packages"/> отдаёт всё,
/// что snapshot прочитал, — по пакету на пару «источник + ID» с индексом или хоть одной записью; источники в порядке
/// приоритета, затем ID; версии пакета по возрастанию; доступность каждой версии — тот же ответ, что
/// <see cref="FileMetadataSnapshot.GetAvailability"/> по её адресу.
/// </summary>
public sealed class CacheEnumerationTests
{
    private const string Alice = "user:alice";

    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageSource FeedA = new("feed-a", "https://feed-a.example/v3/index.json");

    private static readonly PackageSource FeedB = new("feed-b", "https://feed-b.example/v3/index.json");

    private static readonly PackageId A = PackageId.Create("A");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageVersion Two = PackageVersion.Parse("2.0.0");

    private static readonly PackageVersion Three = PackageVersion.Parse("3.0.0");

    public static IEnumerable<object?[]> FixtureNames() =>
        [.. RepositoryFixtureTests.ValidFiles.Select(name => new object?[] { name })];

    // ---- Что входит в перечисление и в каком порядке ----

    [Fact]
    public void Packages_go_by_source_priority_then_by_id_and_versions_ascending()
    {
        using var directory = new CacheTestDirectory();
        // Источники объявлены так, что порядок приоритета не совпадает с алфавитным; пакет A есть в обоих.
        var repository = CacheTestWrite.Repository(builder => builder
            .Source(FeedB.Name, FeedB.Url.ToString())
            .Source(FeedA.Name, FeedA.Url.ToString())
            .Package("C", package => package.From(FeedA.Name, block => block.Versions("1.0.0")))
            .Package("A", package => package.Versions("2.0.0", "1.0.0").From(FeedA.Name, block => block.Versions("1.0.0")))
            .Package("B", package => package.Versions("1.0.0")));
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var packages = CacheTestWrite.Open(directory.CacheRoot, repository).Packages;

        Assert.Equal(
            [(FeedB, "A"), (FeedB, "B"), (FeedA, "A"), (FeedA, "C")],
            packages.Select(package => (package.Source, package.Id.Value)));
        Assert.Equal([One, Two], packages[0].Versions.Select(version => version.Identity.Version));
        Assert.All(packages, static package => Assert.True(package.Versions.SequenceEqual(package.Versions.OrderBy(static version => version.Identity.Version))));
    }

    [Fact]
    public void Versions_are_the_union_of_the_index_the_metadata_and_the_availability_records()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(Manifest());
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        writer.WriteVersionIndex(new PackageVersionIndex(NuGetOrg, A, [One, Two], Completeness.Complete, CacheTestWrite.WrittenAt));
        writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(Identity(One)));
        writer.WriteAvailability(Identity(One), DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Anonymous));

        // Версия без индекса и без метаданных — только запись проверки.
        writer.WriteAvailability(Identity(Three), DownloadAvailability.Unavailable(AvailabilityReason.NotFound, 1, 404, CacheTestWrite.WrittenAt, AccessContext.Anonymous));

        var versions = Assert.Single(CacheTestWrite.OpenAnonymous(directory.CacheRoot).Packages).Versions;

        Assert.Equal([One, Two, Three], versions.Select(version => version.Identity.Version));
        Assert.Equal([true, true, false], versions.Select(version => version.Listed));
        Assert.True(versions[0].Availability.IsConfirmed);
        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), versions[1].Availability);
        Assert.Equal(AvailabilityReason.NotFound, versions[2].Availability.Reason);
    }

    // Версия, которую индекс не перечисляет (unlisted после исключения из индекса), остаётся в кеше записью
    // метаданных — и в перечислении она есть, но unlisted.
    [Fact]
    public void A_version_the_index_does_not_list_is_enumerated_from_its_metadata_as_unlisted()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(Manifest());
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        writer.WriteVersionIndex(new PackageVersionIndex(NuGetOrg, A, [One], Completeness.Complete, CacheTestWrite.WrittenAt));
        writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(Identity(One)));
        writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(Identity(Two)));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
        var versions = Assert.Single(snapshot.Packages).Versions;
        Assert.Equal([One, Two], versions.Select(version => version.Identity.Version));
        Assert.Equal([true, false], versions.Select(static version => version.Listed));
        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), versions[1].Availability);
    }

    // Подтверждённое отсутствие пакета в feed — пустой полный индекс; пакет в перечислении есть, версий нет.
    [Fact]
    public void A_package_with_an_empty_index_is_enumerated_without_versions()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(Manifest());
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        writer.WriteVersionIndex(new PackageVersionIndex(NuGetOrg, A, [], Completeness.Complete, CacheTestWrite.WrittenAt));

        var package = Assert.Single(CacheTestWrite.OpenAnonymous(directory.CacheRoot).Packages);

        Assert.Equal((NuGetOrg, A), (package.Source, package.Id));
        Assert.Empty(package.Versions);
    }

    [Fact]
    public void An_empty_cache_has_no_packages()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(Manifest());
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Empty(snapshot.Packages);
        Assert.Empty(snapshot.CorruptedFiles);
    }

    // ---- Перечисление и ответы по адресу — об одном и том же ----

    // Ожидание построено по репозиторию независимо от перечисления: версии индекса плюс версии с записью
    // метаданных или проверки, источники в порядке объявления, ID и версии по возрастанию.
    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void Every_fixture_enumerates_exactly_the_versions_the_cache_keeps_a_record_of(string fileName)
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load(fileName);
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);

        var actual = snapshot.Packages.SelectMany(static package => package.Versions, (package, version) => (package.Source, package.Id, version.Identity.Version, version.Listed));

        Assert.Equal(ExpectedOf(repository), actual);
    }

    [Fact]
    public void Every_enumerated_version_answers_what_the_snapshot_answers_by_its_address()
    {
        using var directory = new CacheTestDirectory();
        WritePolicyRecords(directory.CacheRoot);

        foreach (var ttl in new TimeSpan?[] { null, PolicyAge - TimeSpan.FromHours(1) })
        {
            var snapshot = Open(directory.CacheRoot, ttl);
            foreach (var package in snapshot.Packages)
            {
                foreach (var version in package.Versions)
                {
                    Assert.Equal(package.Source, version.Identity.Source);
                    Assert.Equal(package.Id, version.Identity.Id);
                    Assert.Equal(snapshot.GetAvailability(version.Identity), version.Availability);
                    Assert.Equal(
                        snapshot.GetVersionIndex(package.Source, package.Id)?.Versions.Contains(version.Identity.Version) ?? false,
                        version.Listed);
                }
            }
        }
    }

    // ---- Контекст доступа, срок актуальности, повреждённые записи ----

    // Записи: A — подтверждена (206), B — подтверждённо недоступна (403), C — Unknown/TemporaryFailure (429),
    // D — подтверждена, но в контексте «user:alice», E — записи нет.
    [Fact]
    public void T37_Another_access_context_and_an_expired_record_are_told_apart_by_the_reason_of_the_enumerated_availability()
    {
        using var directory = new CacheTestDirectory();
        WritePolicyRecords(directory.CacheRoot);

        var fresh = Versions(Open(directory.CacheRoot));
        var expired = Versions(Open(directory.CacheRoot, PolicyAge - TimeSpan.FromHours(1)));

        Assert.Equal(
            [AvailabilityStatus.Available, AvailabilityStatus.Unavailable, AvailabilityStatus.Unknown, AvailabilityStatus.Unknown, AvailabilityStatus.Unknown],
            fresh.Select(static version => version.Availability.Status));
        Assert.Equal(
            [AvailabilityReason.Confirmed, AvailabilityReason.Forbidden, AvailabilityReason.TemporaryFailure, AvailabilityReason.AccessContextMismatch, AvailabilityReason.NotChecked],
            fresh.Select(static version => version.Availability.Reason));
        Assert.Equal(
            [AvailabilityReason.Expired, AvailabilityReason.Expired, AvailabilityReason.Expired, AvailabilityReason.AccessContextMismatch, AvailabilityReason.NotChecked],
            expired.Select(static version => version.Availability.Reason));

        // Пять записей — пять пакетов с одной версией, в порядке ID.
        static List<CachedVersion> Versions(FileMetadataSnapshot snapshot) =>
            [.. snapshot.Packages.SelectMany(static package => package.Versions)];
    }

    // Индекс не читается: пакет остаётся в перечислении по своим записям версий, версии — unlisted.
    [Fact]
    public void T23_A_damaged_index_leaves_the_package_enumerated_from_its_version_records()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(builder => builder.Package("A", package => package.Versions("1.0.0", "2.0.0"))));
        Truncate(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "index.json"));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal(["packages/nuget.org/a/index.json"], snapshot.CorruptedFiles);
        var package = Assert.Single(snapshot.Packages);
        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, A));
        Assert.Equal([One, Two], package.Versions.Select(version => version.Identity.Version));
        Assert.Equal([false, false], package.Versions.Select(static version => version.Listed));
        Assert.All(package.Versions, static version => Assert.True(version.Availability.IsConfirmed));
    }

    // Запись проверки не читается: версия остаётся listed, её доступность — Unknown(Corrupted), как и по адресу.
    [Fact]
    public void T23_A_damaged_availability_record_is_enumerated_as_Unknown_Corrupted()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(builder => builder.Package("A", package => package.Versions("1.0.0", "2.0.0"))));
        Truncate(Path.Combine(directory.CacheRoot, "availability", "anonymous", "nuget.org", "a", "1.0.0.json"));

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        var package = Assert.Single(snapshot.Packages);

        Assert.Equal(["availability/anonymous/nuget.org/a/1.0.0.json"], snapshot.CorruptedFiles);
        Assert.Equal([true, true], package.Versions.Select(static version => version.Listed));
        Assert.Equal((AvailabilityStatus.Unknown, AvailabilityReason.Corrupted), (package.Versions[0].Availability.Status, package.Versions[0].Availability.Reason));
        Assert.Equal(snapshot.GetAvailability(package.Versions[0].Identity), package.Versions[0].Availability);
        Assert.True(package.Versions[1].Availability.IsConfirmed);
    }

    private static TimeSpan PolicyAge => CacheTestWrite.Now - CacheTestWrite.WrittenAt;

    private static CacheManifest Manifest() =>
        new(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]);

    private static SourcedPackageIdentity Identity(PackageVersion version) => new(NuGetOrg, A, version);

    private static FileMetadataSnapshot Open(string cacheRoot, TimeSpan? ttl = null) =>
        CacheStore.OpenSnapshot(cacheRoot, new SnapshotPolicy(AccessContext.Anonymous, ttl, CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority));

    private static void Truncate(string path)
    {
        var text = File.ReadAllText(path);
        File.WriteAllText(path, text[..(text.Length / 2)]);
    }

    // Те же пять записей, что в CacheAvailabilityPolicyTests: по пакету на запись, версия 1.0.0.
    private static void WritePolicyRecords(string cacheRoot)
    {
        var writer = CacheWriter.Open(cacheRoot);
        writer.WriteManifest(Manifest());
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        foreach (var (id, stored) in CacheAvailabilityPolicyTests.Records)
        {
            var identity = new SourcedPackageIdentity(NuGetOrg, PackageId.Create(id), One);
            writer.WriteVersionIndex(new PackageVersionIndex(NuGetOrg, identity.Id, [One], Completeness.Complete, CacheTestWrite.WrittenAt));
            writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(identity));
            if (stored is not null)
            {
                writer.WriteAvailability(identity, stored);
            }
        }
    }

    private static List<(PackageSource Source, PackageId Id, PackageVersion Version, bool Listed)> ExpectedOf(FixtureRepository repository)
    {
        var expected = new List<(PackageSource, PackageId, PackageVersion, bool)>();
        foreach (var source in repository.Sources.Select(static entry => entry.Source))
        {
            foreach (var package in repository.Packages.OrderBy(static package => package.Id, Comparer<PackageId>.Default))
            {
                if (package.Blocks.FirstOrDefault(block => block.Source.Equals(source)) is not { } block)
                {
                    continue;
                }

                var listed = block.Index.Versions.ToHashSet();
                var recorded = block.Versions
                    .Where(static version => version.Metadata is PackageVersionMetadataState.Found || IsStored(version.Availability))
                    .Select(static version => version.Version);
                foreach (var version in listed.Concat(recorded).Distinct().OrderBy(static version => version, Comparer<PackageVersion>.Default))
                {
                    expected.Add((source, package.Id, version, listed.Contains(version)));
                }
            }
        }

        return expected;
    }

    // Запись проверки хранится в файле, если проверка была — так же, как их пишет CacheTestWrite.
    private static bool IsStored(DownloadAvailability? availability) =>
        availability is { Status: not AvailabilityStatus.Unknown } or { Reason: not AvailabilityReason.NotChecked };
}
