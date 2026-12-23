using NuGetResolver.Domain;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Данные источника и адрес, с которого они собраны (ТЗ §4.3, §9.2, §9.4 п. 1 и 5; §13 T22, T36): данные источника
/// лежат в кеше под ключом его имени, поэтому запись кеша сообщает, изменился ли адрес источника против кеша, и умеет
/// убрать данные источника целиком — иначе они читались бы как данные другого feed'а.
/// </summary>
public sealed class CacheSourceIdentityTests
{
    private const string OldAddress = "https://old.example/v3/index.json";

    private const string NewAddress = "https://new.example/v3/index.json";

    private static readonly PackageSource Internal = new("internal", OldAddress);

    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageId A = PackageId.Create("A");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    [Fact]
    public void The_same_address_is_not_a_change_even_where_the_cache_knows_nothing_about_the_source()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var writer = CacheWriter.Open(directory.CacheRoot);

        Assert.False(writer.HasSourceAddressChanged(NuGetOrg));
        Assert.False(writer.HasSourceAddressChanged(Internal));
    }

    // Манифест называет источник с прежним адресом: тот же ключ, другой адрес — другой feed.
    [Fact]
    public void A_changed_address_is_detected_from_the_manifest()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var writer = CacheWriter.Open(directory.CacheRoot);

        Assert.True(writer.HasSourceAddressChanged(new PackageSource("nuget.org", NewAddress)));

        // После записи нового манифеста кеш знает источник уже с новым адресом.
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(new PackageSource("nuget.org", NewAddress), 0)]));
        Assert.False(writer.HasSourceAddressChanged(new PackageSource("nuget.org", NewAddress)));
        Assert.True(writer.HasSourceAddressChanged(NuGetOrg));
    }

    // Источник уже убрали из манифеста, а его данные в кеше остались: адрес, с которым они собраны, помнит запись
    // состояния источника — по ней смена адреса и узнаётся, когда источник объявят снова.
    [Fact]
    public void A_changed_address_is_detected_from_the_state_record_of_a_source_that_left_the_manifest()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, TwoFeeds());
        CacheWriter.Open(directory.CacheRoot).WriteManifest(
            new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));
        Assert.Equal([NuGetOrg], CacheTestWrite.OpenAnonymous(directory.CacheRoot).Sources);

        var writer = CacheWriter.Open(directory.CacheRoot);

        Assert.False(writer.HasSourceAddressChanged(Internal));
        Assert.True(writer.HasSourceAddressChanged(new PackageSource("internal", NewAddress)));
    }

    // Под ключом источника в кеше нет ничего: адрес считать не с чего, и данных, которые могли бы оказаться чужими, нет.
    [Fact]
    public void A_source_the_cache_knows_nothing_about_is_not_a_change()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);

        Assert.False(writer.HasSourceAddressChanged(Internal));
        Assert.False(writer.HasSourceAddressChanged(new PackageSource("internal", NewAddress)));
    }

    // Под ключом источника лежат данные, а адрес, с которым они собраны, неизвестен — записи состояния нет или она не
    // читается: данные считаются чужими, их безопаснее пересобрать, чем принять за свои.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Data_under_a_key_whose_address_is_unknown_is_treated_as_another_feed(bool damagedStateRecord)
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));
        writer.WriteVersionIndex(new PackageVersionIndex(Internal, A, [One], Completeness.Complete, CacheTestWrite.WrittenAt));
        if (damagedStateRecord)
        {
            Directory.CreateDirectory(Path.Combine(directory.CacheRoot, "sources"));
            File.WriteAllText(Path.Combine(directory.CacheRoot, "sources", "internal.json"), "{ broken");
        }

        var later = CacheWriter.Open(directory.CacheRoot);

        Assert.True(later.HasSourceAddressChanged(Internal));
        Assert.True(later.HasSourceAddressChanged(new PackageSource("internal", NewAddress)));
        Assert.False(later.HasSourceAddressChanged(new PackageSource("fresh", NewAddress)));
        Assert.False(later.HasSourceAddressChanged(NuGetOrg));
    }

    [Fact]
    public void Removing_the_data_of_a_source_deletes_exactly_its_indexes_metadata_checks_and_state_record()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, TwoFeeds());
        var identity = new SourcedPackageIdentity(Internal, A, One);
        CacheWriter.Open(directory.CacheRoot).WriteAvailability(identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Create("user:alice")));
        var before = directory.FilesUnder(directory.CacheRoot);
        var internalFiles = before.Where(static path => path.Contains("/internal/", StringComparison.Ordinal) || path.StartsWith("sources/internal.json", StringComparison.Ordinal)).ToArray();
        Assert.Equal(
            ["availability/anonymous/internal/a/1.0.0.json", "availability/user%3aalice/internal/a/1.0.0.json", "packages/internal/a/1.0.0.json", "packages/internal/a/index.json", "sources/internal.json"],
            internalFiles);

        CacheWriter.Open(directory.CacheRoot).RemoveSourceData(Internal);

        Assert.Equal(before.Except(internalFiles), directory.FilesUnder(directory.CacheRoot));
        Assert.False(Directory.Exists(Path.Combine(directory.CacheRoot, "packages", "internal")));
        var reopened = CacheWriter.Open(directory.CacheRoot);
        Assert.False(reopened.HasSourceAddressChanged(Internal));
        Assert.False(reopened.HasSourceState(Internal));

        // Манифест не переписан: источник в нём остался, но без записи состояния и данных — snapshot честно называет запись отсутствующей.
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        Assert.Equal(MetadataUnavailableReason.Corrupted, Assert.IsType<SourceState.Unavailable>(snapshot.GetSourceState(Internal)).Reason);
        Assert.Equal(["sources/internal.json"], snapshot.CorruptedFiles);
        Assert.Null(snapshot.GetVersionIndex(Internal, A));
        Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
        Assert.True(CacheTestRead.Found(snapshot, NuGetOrg, "A", One).Identity.Source.Equals(NuGetOrg));
    }

    [Fact]
    public void Removing_the_data_of_a_source_the_cache_never_held_changes_nothing()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var before = directory.TreeImage(directory.CacheRoot);

        CacheWriter.Open(directory.CacheRoot).RemoveSourceData(Internal);

        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    // Отмена и предел времени сбора пишут запись «источник не опрошен» только там, где записи нет.
    [Fact]
    public void HasSourceState_follows_the_state_file()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));
        Assert.False(writer.HasSourceState(NuGetOrg));
        Assert.False(writer.HasSourceState(Internal));

        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);

        Assert.True(writer.HasSourceState(NuGetOrg));
        Assert.True(CacheWriter.Open(directory.CacheRoot).HasSourceState(NuGetOrg));

        // Повреждённая запись — тоже запись: сбор не станет заменять её выдуманной причиной, а её повреждение
        // сообщает snapshot (CorruptedFiles).
        File.WriteAllText(Path.Combine(directory.CacheRoot, "sources", "nuget.org.json"), "{ broken");
        Assert.True(CacheWriter.Open(directory.CacheRoot).HasSourceState(NuGetOrg));
    }

    [Fact]
    public void Removing_the_metadata_of_one_version_deletes_only_that_file_and_leaves_the_version_listed()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.WriteStandard(directory.CacheRoot);
        var identity = new SourcedPackageIdentity(NuGetOrg, A, One);

        CacheWriter.Open(directory.CacheRoot).RemoveVersionMetadata(identity);

        Assert.DoesNotContain("packages/nuget.org/a/1.0.0.json", directory.FilesUnder(directory.CacheRoot));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        Assert.Equal([One], snapshot.GetVersionIndex(NuGetOrg, A)!.Versions);
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(identity));
        Assert.Empty(snapshot.CorruptedFiles);

        // Отсутствующий файл — не ошибка.
        CacheWriter.Open(directory.CacheRoot).RemoveVersionMetadata(identity);
    }

    // internal (старый адрес) и nuget.org; A 1.0.0 в обоих, с проверками.
    private static FixtureRepository TwoFeeds() =>
        CacheTestWrite.Repository(b => b
            .Source("internal", OldAddress)
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p
                .From("internal", block => block.Version("1.0.0", v => v.Available(httpStatus: 206)))
                .From("nuget.org", block => block.Version("1.0.0", v => v.Available(httpStatus: 200)))));
}
