using System.Text.Json;
using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Round-trip файлового кеша (задача 4, этап 1; ТЗ §9.2): записанное через <see cref="CacheWriter"/> читается через
/// <see cref="CacheStore.OpenSnapshot"/> без потерь — ответы файлового snapshot'а и in-memory snapshot'а одного
/// репозитория равны по доменному равенству записей. Отдельно прослежены <see cref="PackageVersion"/>,
/// <see cref="DateTimeOffset"/>, имя TFM группы и четыре состояния dependency groups.
/// </summary>
public sealed class CacheRoundTripTests
{
    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly NuGetFramework Net8 = TargetFrameworks.ParseInput("net8.0");

    public static IEnumerable<object?[]> FixtureNames() =>
        [.. RepositoryFixtureTests.ValidFiles.Select(name => new object?[] { name })];

    // ---- Все фикстуры: поэлементное сравнение с in-memory snapshot ----

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void Every_fixture_round_trips_through_the_file_cache(string fileName)
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load(fileName);
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var policy = new SnapshotPolicy(repository.AccessContext, availabilityTtl: null, CacheTestWrite.Now, repository.SourcePriority);

        var snapshot = CacheStore.OpenSnapshot(directory.CacheRoot, policy);

        Assert.Equal(
            CacheTestExpectation.OnFile(CacheTestRead.All(repository.Snapshot, repository), repository, policy),
            CacheTestRead.All(snapshot, repository));
        Assert.Empty(snapshot.CorruptedFiles);
    }

    // ---- Версия восстанавливается из нормализованной строки ----

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.0.0.0")]
    [InlineData("01.0.0")]
    [InlineData("2.10.0")]
    [InlineData("1.0.0.5")]
    [InlineData("1.0.0-beta.1")]
    [InlineData("1.0.0-Beta.1+build.5")]
    public void Version_round_trips_from_its_normalized_string_under_every_spelling(string text)
    {
        using var directory = new CacheTestDirectory();
        var version = PackageVersion.Parse(text);
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p.Versions(text))));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        var id = PackageId.Create("A");

        Assert.Equal([version], snapshot.GetVersionIndex(NuGetOrg, id)!.Versions);
        Assert.Equal(version, CacheTestRead.Found(snapshot, NuGetOrg, "a", version).Identity.Version);
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, id, version)).IsConfirmed);
    }

    // ---- DateTimeOffset: ISO-8601 «O», смещение сохраняется ----

    [Theory]
    [InlineData(5, 30)]
    [InlineData(-8, 0)]
    [InlineData(0, 0)]
    [InlineData(13, 45)]
    [InlineData(14, 0)]
    public void DateTimeOffset_keeps_its_offset_through_the_file(int hours, int minutes)
    {
        using var directory = new CacheTestDirectory();
        var offset = new TimeSpan(hours, minutes, 0);
        var at = new DateTimeOffset(2026, 4, 5, 6, 7, 8, offset).AddTicks(1234567);
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From(FixtureDefaults.NuGetOrg, block => block.UpdatedAt(at).Version("1.0.0", v => v.RetrievedAt(at).CheckedAt(at).Available())))));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        var identity = new SourcedPackageIdentity(NuGetOrg, PackageId.Create("A"), PackageVersion.Parse("1.0.0"));

        Assert.Equal(at, snapshot.GetVersionIndex(NuGetOrg, identity.Id)!.UpdatedAt);
        Assert.Equal(at, CacheTestRead.Found(snapshot, NuGetOrg, "A", identity.Version).RetrievedAt);
        Assert.Equal(at, snapshot.GetAvailability(identity).CheckedAt);
        Assert.Equal(offset, snapshot.GetAvailability(identity).CheckedAt!.Value.Offset);
    }

    // ---- Имя TFM группы проходит как есть ----

    [Theory]
    [InlineData("net8.0", "net8.0")]
    [InlineData(".NETCoreApp,Version=v8.0", ".NETCoreApp,Version=v8.0")]
    [InlineData("NET8.0", "NET8.0")]
    [InlineData("any", "any")]
    [InlineData("", "any")]
    [InlineData("agnostic", "agnostic")]
    [InlineData("someunknownplatform", "someunknownplatform")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile111", ".NETPortable,Version=v4.5,Profile=Profile111")]
    [InlineData("net8.0-windows10.0.19041", "net8.0-windows10.0.19041")]
    public void FrameworkName_passes_through_as_the_feed_gave_it(string feedName, string expectedName)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p
            .Version("1.0.0", v => v.Group(feedName).DependsOn("B", "[1.0.0,)")))));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(
            CacheTestRead.Found(snapshot, NuGetOrg, "A", PackageVersion.Parse("1.0.0")).DependencyGroups).Groups);

        Assert.Equal(expectedName, group.FrameworkName);
        Assert.Equal(TargetFrameworks.ParseFromFeed(feedName), group.Framework);
    }

    // ---- Четыре состояния dependency groups после round-trip различимы (ТЗ §9.2) ----

    [Theory]
    [InlineData("group-absent", typeof(ApplicableDependencyGroup.Absent))]
    [InlineData("group-empty", typeof(ApplicableDependencyGroup.Empty))]
    [InlineData("metadata-unknown", typeof(ApplicableDependencyGroup.Unknown))]
    [InlineData("no-dependencies", typeof(ApplicableDependencyGroup.NoDependencies))]
    [InlineData("group-with-dependencies", typeof(ApplicableDependencyGroup.WithDependencies))]
    public void Dependency_group_states_stay_distinguishable_after_the_round_trip(string state, Type expected)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, GroupsRepository(state));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        var selection = ApplicableGroupSelector.Select(
            CacheTestRead.Found(snapshot, NuGetOrg, "A", PackageVersion.Parse("1.0.0")), Net8);

        Assert.IsType(expected, selection.Group);
    }

    // То же в файле: группа отсутствует — массив без net8.0, пустая группа — пустой массив зависимостей,
    // неизвестные метаданные — объект unknown, подтверждённое отсутствие — пустой массив групп.
    [Theory]
    [InlineData("group-absent", """[ { "framework": "net9.0", "dependencies": [ { "id": "B", "range": "[1.0.0, )" } ] } ]""")]
    [InlineData("group-empty", """[ { "framework": "net8.0", "dependencies": [] } ]""")]
    [InlineData("metadata-unknown", """{ "unknown": { "reason": "NotCollected", "detail": null } }""")]
    [InlineData("no-dependencies", "[]")]
    public void Dependency_group_states_are_written_as_four_different_shapes(string state, string expectedJson)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, GroupsRepository(state));

        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "1.0.0.json")));

        Assert.Equal(Compact(expectedJson), Compact(document.RootElement.GetProperty("dependencyGroups").GetRawText()));
    }

    // ---- Assets ----

    [Theory]
    [InlineData("net8.0")]
    [InlineData("netstandard2.0")]
    [InlineData("net461")]
    [InlineData("portable-net45+win8")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile111")]
    [InlineData(".NETPortable,Version=v4.0")]
    [InlineData("net8.0-windows10.0.19041")]
    [InlineData("any")]
    [InlineData("someunknownplatform")]
    public void Asset_frameworks_survive_the_round_trip(string frameworkName)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p
            .Version("1.0.0", v => v.NoAssets().Lib(frameworkName).AssetFolder("runtimes")))));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal(
            PackageAssets.FromFolders(
            [
                new PackageAssetFolder("lib", [TargetFrameworks.ParseFromFeed(frameworkName)]),
                new PackageAssetFolder("runtimes", []),
            ]),
            CacheTestRead.Found(snapshot, NuGetOrg, "A", PackageVersion.Parse("1.0.0")).Assets);
    }

    // ---- Диапазоны зависимостей ----

    [Theory]
    [InlineData("*")]
    [InlineData("[1.0.0,)")]
    [InlineData("(2.0.0,)")]
    [InlineData("(,3.0.0)")]
    [InlineData("[2.0.0,3.0.0)")]
    [InlineData("[2.10.0]")]
    [InlineData("1.5.0")]
    [InlineData("[1.0.0-beta,2.0.0)")]
    public void Dependency_range_survives_the_round_trip(string text)
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p
            .Version("1.0.0", v => v.Group("net8.0").DependsOn("dep-b", text)))));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(
            CacheTestRead.Found(snapshot, NuGetOrg, "A", PackageVersion.Parse("1.0.0")).DependencyGroups).Groups);
        var dependency = Assert.Single(group.Dependencies);

        Assert.Equal(PackageVersionRange.Parse(text), dependency.Range);
        Assert.Equal(PackageId.Create("dep-b"), dependency.Id);
    }

    // ---- Прочие поля метаданных версии ----

    [Fact]
    public void Listed_status_content_hash_and_retrieved_time_survive_the_round_trip()
    {
        using var directory = new CacheTestDirectory();
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(3));
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p
            .Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.SourceAccessDenied, "registration unavailable").Listed(false).ContentHash("sha512-QUJD").RetrievedAt(at)))));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        var metadata = CacheTestRead.Found(snapshot, NuGetOrg, "A", PackageVersion.Parse("1.0.0"));

        Assert.Equal(ListedStatus.Unlisted, metadata.Listed);
        Assert.Equal("sha512-QUJD", metadata.ContentHash);
        Assert.Equal(at, metadata.RetrievedAt);
        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.SourceAccessDenied, "registration unavailable"), metadata.Assets);
    }

    // ---- Индекс и состояния ----

    [Fact]
    public void Empty_complete_index_stays_a_confirmed_absence()
    {
        using var directory = new CacheTestDirectory();
        var repository = CacheTestWrite.Repository(b => b.Source(FixtureDefaults.NuGetOrg).Package("A", p => p.From(FixtureDefaults.NuGetOrg, block => block.Versions())));
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var index = CacheTestWrite.Open(directory.CacheRoot, repository).GetVersionIndex(NuGetOrg, PackageId.Create("A"));

        Assert.Empty(index!.Versions);
        Assert.True(index.Completeness.IsComplete);
    }

    [Fact]
    public void Incomplete_index_keeps_its_reason_and_detail()
    {
        using var directory = new CacheTestDirectory();
        var repository = CacheTestWrite.Repository(b => b
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.IndexIncomplete(FixtureDefaults.NuGetOrg, MetadataUnavailableReason.TemporaryFailure, "429 after 3 attempts").Versions("1.0.0")));
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var completeness = CacheTestWrite.Open(directory.CacheRoot, repository).GetVersionIndex(NuGetOrg, PackageId.Create("A"))!.Completeness;

        Assert.Equal(Completeness.Incomplete(MetadataUnavailableReason.TemporaryFailure, "429 after 3 attempts"), completeness);
    }

    [Fact]
    public void Unavailable_source_state_keeps_its_reason_and_detail()
    {
        using var directory = new CacheTestDirectory();
        var source = new PackageSource("internal", "https://feeds.example.com/internal/v3/index.json");
        var repository = new SnapshotBuilder("net8.0").Source("internal", state: SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"))
            .Package("A", p => p.From("internal", block => block.Versions("1.0.0")))
            .BuildRepository();
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var state = CacheTestWrite.Open(directory.CacheRoot, repository).GetSourceState(source);

        Assert.Equal(SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"), state);
    }

    // Метаданные версии, которой нет в индексе (unlisted), читаются по её адресу, но в индекс не попадают.
    [Fact]
    public void Metadata_of_a_version_missing_from_the_index_is_still_read_by_its_address()
    {
        using var directory = new CacheTestDirectory();
        var repository = CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0")));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var unlisted = PackageVersion.Parse("2.0.0");
        var identity = new SourcedPackageIdentity(NuGetOrg, PackageId.Create("A"), unlisted);
        CacheWriter.Open(directory.CacheRoot).WriteVersionMetadata(
            new PackageVersionMetadata(identity, DependencyGroupSet.NoDependencies(), new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), ListedStatus.Unlisted));

        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);

        Assert.Equal([PackageVersion.Parse("1.0.0")], snapshot.GetVersionIndex(NuGetOrg, identity.Id)!.Versions);
        Assert.Equal(ListedStatus.Unlisted, CacheTestRead.Found(snapshot, NuGetOrg, "A", unlisted).Listed);
    }

    // ---- Источники и стабильность ----

    [Fact]
    public void GetSources_returns_every_source_in_priority_order_source_mappings_are_not_stored()
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load("state-indexes-and-sources.json");
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);

        Assert.Equal(snapshot.Sources, snapshot.GetSources(PackageId.Create("PackageB")));
        Assert.Equal(
            [new PackageSource("nuget.org", FixtureDefaults.NuGetOrgUrl), new PackageSource("internal", "https://feeds.example.com/internal/v3/index.json"), new PackageSource("mirror", "https://feeds.example.com/mirror/v3/index.json")],
            snapshot.Sources);
    }

    [Fact]
    public void Repeated_reads_of_one_address_give_identical_answers_for_the_whole_life_of_the_snapshot()
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load("t09-diamond-intersecting.json");
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var source = snapshot.Sources[0];
        var id = PackageId.Create("packagea");
        var version = PackageVersion.Parse("1.0.0");
        var identity = new SourcedPackageIdentity(source, id, version);

        for (var round = 0; round < 3; round++)
        {
            Assert.Same(snapshot.GetVersionIndex(source, id), snapshot.GetVersionIndex(source, id));
            Assert.Same(snapshot.GetVersionMetadata(identity), snapshot.GetVersionMetadata(identity));
            Assert.Same(snapshot.GetAvailability(identity), snapshot.GetAvailability(identity));
            Assert.Same(snapshot.GetSourceState(source), snapshot.GetSourceState(source));
            Assert.Same(snapshot.Sources, snapshot.Sources);
        }
    }

    // Snapshot — фиксированный набор данных (ТЗ §9.3): пока он открыт, изменения кеша на диске на него не влияют;
    // новые данные видит только следующий открытый snapshot.
    [Fact]
    public void An_open_snapshot_keeps_answering_from_memory_after_the_cache_changes_on_disk()
    {
        using var directory = new CacheTestDirectory();
        var repository = CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0")));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var opened = CacheTestWrite.Open(directory.CacheRoot, repository);

        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0", "2.0.0"))));

        Assert.Equal([PackageVersion.Parse("1.0.0")], opened.GetVersionIndex(NuGetOrg, PackageId.Create("A"))!.Versions);
        Assert.Equal([PackageVersion.Parse("1.0.0"), PackageVersion.Parse("2.0.0")], CacheTestWrite.Open(directory.CacheRoot, repository).GetVersionIndex(NuGetOrg, PackageId.Create("A"))!.Versions);
    }

    [Fact]
    public void An_open_snapshot_holds_no_dependency_on_the_cache_directory()
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load("t09-diamond-intersecting.json");
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var idBefore = snapshot.SnapshotId;
        var id = PackageId.Create("PackageA");

        Directory.Delete(directory.CacheRoot, recursive: true);

        Assert.Equal(idBefore, snapshot.SnapshotId);
        Assert.Equal([PackageVersion.Parse("1.0.0")], snapshot.GetVersionIndex(NuGetOrg, id)!.Versions);
        Assert.Equal(DependencyGroupSet.FromGroups([new DependencyGroup(TargetFrameworks.ParseFromFeed("net8.0"), [new PackageDependency(PackageId.Create("PackageB"), PackageVersionRange.Parse("[1.0.0,)"), TargetFrameworks.ParseFromFeed("net8.0")), new PackageDependency(PackageId.Create("PackageC"), PackageVersionRange.Parse("[1.0.0,)"), TargetFrameworks.ParseFromFeed("net8.0"))])]), CacheTestRead.Found(snapshot, NuGetOrg, "PackageA", PackageVersion.Parse("1.0.0")).DependencyGroups);
    }

    [Fact]
    public void Answers_of_an_unaddressed_or_uncollected_place_are_the_ones_of_the_contract()
    {
        using var directory = new CacheTestDirectory();
        var repository = CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0")));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var context = AccessContext.Create("user:alice");
        var snapshot = CacheStore.OpenSnapshot(directory.CacheRoot, new SnapshotPolicy(context, null, CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority));
        var source = snapshot.Sources[0];
        var probe = new SourcedPackageIdentity(source, PackageId.Create("A"), PackageVersion.Parse("9.9.9"));

        Assert.Null(snapshot.GetVersionIndex(source, PackageId.Create("Never.Collected")));
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(probe));
        Assert.Equal(DownloadAvailability.NotChecked(context), snapshot.GetAvailability(probe));
    }

    [Fact]
    public void GetSourceState_of_a_source_outside_the_manifest_is_a_programming_error()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0"))));
        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Throws<ArgumentException>(
            () => snapshot.GetSourceState(new PackageSource("not.in.manifest", "https://feeds.example.com/other/v3/index.json")));
    }

    private static string Compact(string json) => string.Concat(json.Where(static c => !char.IsWhiteSpace(c)));

    private static FixtureRepository GroupsRepository(string state) => state switch
    {
        // Группы только для более новых платформ: для net8.0 подходящей группы нет и fallback на них не действует.
        "group-absent" => CacheTestWrite.Repository(b => b.Package("A", p => p.Version("1.0.0", v => v.Group("net9.0").DependsOn("B", "[1.0.0,)")))),
        "group-empty" => CacheTestWrite.Repository(b => b.Package("A", p => p.Version("1.0.0", v => v.EmptyGroup("net8.0")))),
        "metadata-unknown" => CacheTestWrite.Repository(b => b.Package("A", p => p.Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected)))),
        "no-dependencies" => CacheTestWrite.Repository(b => b.Package("A", p => p.Version("1.0.0", v => v.NoGroups()))),
        "group-with-dependencies" => CacheTestWrite.Repository(b => b.Package("A", p => p.Version("1.0.0", v => v.Group("net8.0").DependsOn("B", "[1.0.0,)")))),
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Неизвестное состояние групп."),
    };
}
