using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Файловые фикстуры синтетических репозиториев (задача 2, п. 1): каталог, загрузчик и то, что каждая фикстура
/// читается через контракт <see cref="IMetadataSnapshot"/> как ровно описанные состояния.
/// </summary>
/// <remarks>
/// Полный перечень файлов закреплён тестом <c>Fixture_directory_contains_exactly_the_expected_files</c>: новый
/// файл обязан получить тест, а удалённый — уйти из перечня (перечень пополняется в задачах 3 и 6).
/// </remarks>
public sealed class RepositoryFixtureTests
{
    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    /// <summary>Все корректные фикстуры каталога.</summary>
    public static readonly string[] ValidFiles = [.. EquivalentBuilders.All().Select(fixture => fixture.FileName)];

    /// <summary>Некорректная фикстура: где в JSON проблема и какие слова обязано назвать сообщение.</summary>
    private readonly record struct InvalidFixture(string Name, string? Path, string[] MessageAnchors);

    private static readonly InvalidFixture[] InvalidFiles =
        [
            new("invalid-unknown-field.json", "$.sources[0]", ["неизвестное поле", "priority"]),
            new("invalid-duplicate-dependency.json", """$.packages["PackageA"]["nuget.org"]["1.0.0"].groups["net8.0"]""", ["depa", "более одного раза"]),
            new("invalid-duplicate-framework.json", """$.packages["PackageA"]["nuget.org"]["1.0.0"].groups""", ["более одной dependency group"]),
            new("invalid-range.json", """$.packages["PackageA"]["nuget.org"]["1.0.0"].groups["net8.0"]["DepA"]""", ["floating", "1.2.*"]),
            new("invalid-malformed-json.json", null, ["некорректный JSON"]),
            new("invalid-duplicate-json-key.json", """$["snapshotId"]""", ["snapshotId", "более одного раза"]),
            new("invalid-contradictory-availability.json", """$.packages["PackageA"]["nuget.org"]["1.0.0"].availability""", ["противоречива", "403"]),
            new("invalid-incomplete-without-reason.json", """$.packages["PackageA"]["nuget.org"].completeness""", ["completenessReason"]),
            new("invalid-completeness-reason-with-complete.json", """$.packages["PackageA"]["nuget.org"].completenessReason""", ["Incomplete"]),
            new("invalid-duplicate-version.json", """$.packages["PackageA"]["nuget.org"].versions[1]""", ["более одного раза"]),
            new("invalid-record-not-listed.json", """$.packages["PackageA"]["nuget.org"]["2.0.0"]""", ["versions"]),
            new("invalid-unknown-source.json", """$.packages["PackageA"]["internal"]""", ["internal", "sources"]),
            new("invalid-wrong-type.json", """$.packages["PackageA"]["nuget.org"].versions""", ["массив"]),
            new("invalid-missing-versions.json", """$.packages["PackageA"]["nuget.org"].versions""", ["обязательное поле", "versions"]),
            new("invalid-unknown-version-field.json", """$.packages["PackageA"]["nuget.org"]["1.0.0"]""", ["неизвестное поле", "unknownRecordField"]),
            new("invalid-source-state-reason.json", "$.sources[0].state", ["NotCollected"]),
            new("invalid-source-repeated.json", "$.sources[1].name", ["более одного раза"]),
            new("invalid-missing-snapshot-id.json", "$.snapshotId", ["обязательное поле", "snapshotId"]),
        ];

    public static IEnumerable<object?[]> InvalidFixtures() =>
        [.. InvalidFiles.Select(fixture => new object?[] { fixture.Name, fixture.Path, fixture.MessageAnchors })];

    // ---- Каталог ----

    [Fact]
    public void Fixture_directory_is_located_from_the_solution_root_not_from_the_current_directory()
    {
        // Тот же способ, что и у фикстур requirements.json: от каталога сборки вверх до решения.
        var expected = Path.Combine(FindSolutionRoot(), "tests", "NuGetResolver.Tests", "Fixtures", "repositories");

        Assert.Equal(expected, RepositoryFixtures.DirectoryPath);
        Assert.True(Directory.Exists(expected), expected);
        Assert.Equal(Path.Combine(expected, "t09-diamond-intersecting.json"), RepositoryFixtures.PathOf("t09-diamond-intersecting.json"));
    }

    [Fact]
    public void Fixture_directory_is_found_whatever_the_current_directory_is()
    {
        var original = Environment.CurrentDirectory;

        try
        {
            Environment.CurrentDirectory = Path.GetTempPath();

            var repository = RepositoryFixtures.Load("t09-diamond-intersecting.json");

            Assert.Equal("t09-diamond", repository.SnapshotId);
        }
        finally
        {
            Environment.CurrentDirectory = original;
        }
    }

    [Fact]
    public void Fixture_directory_contains_exactly_the_expected_files()
    {
        string[] expected = [.. ValidFiles, .. InvalidFiles.Select(fixture => fixture.Name)];

        Array.Sort(expected, StringComparer.Ordinal);

        Assert.Equal(expected, RepositoryFixtures.ListFileNames());
    }

    [Fact]
    public void Fixture_files_are_utf8_without_bom_and_use_lf()
    {
        foreach (var name in RepositoryFixtures.ListFileNames())
        {
            var bytes = File.ReadAllBytes(RepositoryFixtures.PathOf(name));

            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"{name}: BOM.");
            Assert.DoesNotContain((byte)0x0D, bytes);
        }
    }

    [Fact]
    public void Plan_example_fixture_is_the_example_from_the_plan()
    {
        Assert.Equal(
            [
                "{",
                "  \"snapshotId\": \"t09-diamond\",",
                "  \"defaultAssets\": { \"lib\": [\"net8.0\"] },",
                "  \"sources\": [ { \"name\": \"nuget.org\", \"url\": \"https://api.nuget.org/v3/index.json\" } ],",
                "  \"packages\": {",
                "    \"PackageA\": { \"nuget.org\": { \"versions\": [\"1.0.0\"], \"1.0.0\": { \"groups\": { \"net8.0\": { \"PackageB\": \"[1.0.0,)\", \"PackageC\": \"[1.0.0,)\" } } } } },",
                "    \"PackageB\": { \"nuget.org\": { \"versions\": [\"1.0.0\"], \"1.0.0\": { \"groups\": { \"net8.0\": { \"PackageD\": \"[1.0.0,)\" } } } } },",
                "    \"PackageC\": { \"nuget.org\": { \"versions\": [\"1.0.0\"], \"1.0.0\": { \"groups\": { \"net8.0\": { \"PackageD\": \"[2.0.0,)\" } } } } },",
                "    \"PackageD\": { \"nuget.org\": { \"versions\": [\"1.0.0\", \"2.0.0\"], \"1.0.0\": {}, \"2.0.0\": {} } }",
                "  }",
                "}",
            ],
            File.ReadAllLines(RepositoryFixtures.PathOf("t09-diamond-intersecting.json")));
    }

    // ---- Корректные фикстуры ----

    [Theory]
    [MemberData(nameof(ValidFixtureNames))]
    public void Every_valid_fixture_loads(string name)
    {
        var repository = RepositoryFixtures.Load(name);

        Assert.NotEmpty(repository.Sources);
        Assert.NotEmpty(repository.Packages);
        Assert.Equal(repository.Sources.Select(entry => entry.Source).ToArray(), repository.Snapshot.Sources);
    }

    public static IEnumerable<object?[]> ValidFixtureNames() =>
        [.. ValidFiles.Select(name => new object?[] { name })];

    [Fact]
    public void Plan_example_reads_back_through_the_contract()
    {
        var repository = RepositoryFixtures.Load("t09-diamond-intersecting.json");
        var snapshot = repository.Snapshot;
        var source = Source(NuGetOrg);
        var one = PackageVersion.Parse("1.0.0");

        Assert.Equal("t09-diamond", snapshot.SnapshotId);
        Assert.Equal(SourcePriorityPolicy.ExplicitPriority, snapshot.SourcePriority);
        Assert.Equal([source], snapshot.Sources);
        Assert.Equal(
            ["PackageA", "PackageB", "PackageC", "PackageD"],
            repository.Packages.Select(package => package.Id.Value).ToArray());
        Assert.Equal([one, PackageVersion.Parse("2.0.0")], snapshot.GetVersionIndex(source, Id("PackageD"))!.Versions);

        // A → B ≥ 1.0.0 и C ≥ 1.0.0; B → D ≥ 1.0.0; C → D ≥ 2.0.0; D — без групп.
        Assert.Equal(
            DependencyGroupSet.FromGroups(
            [
                Group("net8.0", ("PackageB", "[1.0.0,)"), ("PackageC", "[1.0.0,)")),
            ]),
            Found(snapshot, source, "PackageA", one).DependencyGroups);
        Assert.Equal(DependencyGroupSet.FromGroups([Group("net8.0", ("PackageD", "[1.0.0,)"))]), Found(snapshot, source, "PackageB", one).DependencyGroups);
        Assert.Equal(DependencyGroupSet.FromGroups([Group("net8.0", ("PackageD", "[2.0.0,)"))]), Found(snapshot, source, "PackageC", one).DependencyGroups);
        Assert.Equal(DependencyGroupSet.NoDependencies(), Found(snapshot, source, "PackageD", one).DependencyGroups);

        // Assets по умолчанию из defaultAssets; доступность — подтверждённая по умолчанию.
        Assert.Equal(
            PackageAssets.FromFolders([new PackageAssetFolder("lib", [F("net8.0")])]),
            Found(snapshot, source, "PackageD", one).Assets);
        Assert.Equal(FixtureDefaults.DefaultAvailability(AccessContext.Anonymous), snapshot.GetAvailability(new SourcedPackageIdentity(source, Id("PackageD"), PackageVersion.Parse("2.0.0"))));
    }

    [Fact]
    public void State_indexes_and_sources_reads_back_through_the_contract()
    {
        var repository = RepositoryFixtures.Load("state-indexes-and-sources.json");
        var snapshot = repository.Snapshot;
        var nuget = Source(NuGetOrg);
        var internalSource = Source("internal");
        var mirror = Source("mirror");

        Assert.Equal(SourcePriorityPolicy.ExplicitPriority, snapshot.SourcePriority);
        Assert.Equal([nuget, internalSource, mirror], snapshot.Sources);
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(nuget));
        Assert.Equal(SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"), snapshot.GetSourceState(internalSource));
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(mirror));
        Assert.Equal([nuget, internalSource, mirror], snapshot.GetSources(Id("PackageA")));
        Assert.Equal([mirror], snapshot.GetSources(Id("PackageB")));

        // PackageA: индекс в nuget.org обновлён, в mirror другая доступность той же версии, в internal не собран.
        Assert.Null(snapshot.GetVersionIndex(internalSource, Id("PackageA")));
        var indexA = snapshot.GetVersionIndex(nuget, Id("PackageA"));
        Assert.Equal([PackageVersion.Parse("1.0.0"), PackageVersion.Parse("2.0.0")], indexA!.Versions);
        Assert.True(indexA.Completeness.IsComplete);
        Assert.Equal(new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero), indexA.UpdatedAt);
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(new SourcedPackageIdentity(nuget, Id("PackageA"), PackageVersion.Parse("1.0.0"))));
        var two = new SourcedPackageIdentity(nuget, Id("PackageA"), PackageVersion.Parse("2.0.0"));
        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), Found(snapshot, nuget, "PackageA", PackageVersion.Parse("2.0.0")).Assets);
        Assert.Equal(FixtureDefaults.DefaultAvailability(AccessContext.Anonymous), snapshot.GetAvailability(two));
        Assert.Equal(
            DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, FixtureDefaults.CheckedAt, AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(mirror, Id("PackageA"), PackageVersion.Parse("2.0.0"))));

        // PackageB: применим только mirror, индекс неполон по причине временного сбоя.
        Assert.Null(snapshot.GetVersionIndex(nuget, Id("PackageB")));
        var indexB = snapshot.GetVersionIndex(mirror, Id("PackageB"));
        Assert.Equal([PackageVersion.Parse("1.0.0")], indexB!.Versions);
        Assert.Equal(Completeness.Incomplete(MetadataUnavailableReason.TemporaryFailure), indexB.Completeness);

        // PackageC: подтверждённое отсутствие — полный пустой индекс.
        var indexC = snapshot.GetVersionIndex(nuget, Id("PackageC"));
        Assert.Empty(indexC!.Versions);
        Assert.True(indexC.Completeness.IsComplete);

        // PackageD: единственный блок — в недоступном источнике; метаданные всё равно читаются.
        Assert.Equal([PackageVersion.Parse("3.0.0")], snapshot.GetVersionIndex(internalSource, Id("PackageD"))!.Versions);
        Assert.Equal(
            new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected),
            Found(snapshot, internalSource, "PackageD", PackageVersion.Parse("3.0.0")).Assets);

        // Перечислимое содержимое повторяет то же самое.
        Assert.Equal(4, repository.Packages.Count);
        Assert.Equal([mirror], repository.Package(Id("packageb")).AllowedSources);
        Assert.Equal(
            [("mirror", 1), (NuGetOrg, 2)],
            repository.Package(Id("PackageA")).Blocks.Select(block => (block.Source.Name, block.Versions.Count)).ToArray());
    }

    [Fact]
    public void State_version_metadata_reads_back_through_the_contract()
    {
        var snapshot = RepositoryFixtures.Load("state-version-metadata.json").Snapshot;
        var source = Source(NuGetOrg);

        var noRecord = snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, Id("PackageA"), PackageVersion.Parse("1.0.0")));
        var corrupted = snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, Id("PackageA"), PackageVersion.Parse("2.0.0")));
        var expired = snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, Id("PackageB"), PackageVersion.Parse("1.0.0")));

        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), noRecord);
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.Corrupted), corrupted);
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.Expired), expired);
        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), snapshot.GetAvailability(new SourcedPackageIdentity(source, Id("PackageA"), PackageVersion.Parse("2.0.0"))));

        var unlisted = Found(snapshot, source, "PackageA", PackageVersion.Parse("3.0.0"));
        Assert.Equal((ListedStatus.Unlisted, "sha512-QUJD", new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero)), (unlisted.Listed, unlisted.ContentHash, unlisted.RetrievedAt));
        var listed = Found(snapshot, source, "PackageA", PackageVersion.Parse("4.0.0"));
        Assert.Equal((ListedStatus.Listed, "sha512-RkVG", (DateTimeOffset?)null), (listed.Listed, listed.ContentHash, listed.RetrievedAt));
    }

    [Fact]
    public void State_dependency_groups_reads_back_through_the_contract()
    {
        var snapshot = RepositoryFixtures.Load("state-dependency-groups.json").Snapshot;
        var source = Source(NuGetOrg);
        var one = PackageVersion.Parse("1.0.0");

        // Обычные группы: короткое и полное имя TFM, пустая группа; ID зависимостей сравниваются без учёта регистра.
        Assert.Equal(
            DependencyGroupSet.FromGroups(
            [
                Group(".NETCoreApp,Version=v6.0", ("DepA", "[1.0.0,)")),
                Group("net8.0", ("DepA", "[1.0.0,)"), ("DepB", "*")),
                Group("netstandard2.0"),
            ]),
            Found(snapshot, source, "Grouped", one).DependencyGroups);

        // Catch-all: «any» и пустой ключ — одна и та же платформа Any; имя группы сохраняется как в feed.
        var anyGroup = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(Found(snapshot, source, "CatchAll", one).DependencyGroups).Groups);
        Assert.Equal((NuGetFramework.AnyFramework, "any"), (anyGroup.Framework, anyGroup.FrameworkName));
        var emptyKeyGroups = Assert.IsType<DependencyGroupSet.Known>(Found(snapshot, source, "CatchAll", PackageVersion.Parse("2.0.0")).DependencyGroups).Groups;
        Assert.Equal(
            [("any", "DepA"), ("net472", null)],
            emptyKeyGroups
                .Select(group => (group.FrameworkName, group.Dependencies.Count == 1 ? group.Dependencies[0].Id.Value : null))
                .OrderBy(entry => entry.FrameworkName, StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(NuGetFramework.AnyFramework, emptyKeyGroups.Single(group => group.FrameworkName == "any").Framework);

        // Подтверждённое отсутствие групп, неизвестные группы с причинами.
        Assert.Equal(DependencyGroupSet.NoDependencies(), Found(snapshot, source, "NoGroups", one).DependencyGroups);
        Assert.Equal(new DependencyGroupSet.Unknown(MetadataUnavailableReason.NotCollected), Found(snapshot, source, "UnknownGroups", one).DependencyGroups);
        Assert.Equal(new DependencyGroupSet.Unknown(MetadataUnavailableReason.SourceAccessDenied), Found(snapshot, source, "UnknownGroups", PackageVersion.Parse("2.0.0")).DependencyGroups);

        // Иные платформы: agnostic и неизвестная NuGet платформа различаются по исходному имени.
        var other = Assert.IsType<DependencyGroupSet.Known>(Found(snapshot, source, "OtherPlatforms", one).DependencyGroups).Groups;
        Assert.Equal(
            [("Agnostic", "agnostic"), ("Unsupported", "someunknownplatform")],
            other
                .Select(group => (group.Framework.Framework, group.FrameworkName))
                .OrderBy(entry => entry.FrameworkName, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public void State_assets_reads_back_through_the_contract()
    {
        var snapshot = RepositoryFixtures.Load("state-assets.json").Snapshot;
        var source = Source(NuGetOrg);
        var id = Id("Assets");

        Assert.Equal(
            PackageAssets.FromFolders(
            [
                new PackageAssetFolder("lib", [F("net6.0"), F("net8.0")]),
                new PackageAssetFolder("ref", [F("net8.0")]),
            ]),
            Found(snapshot, source, "Assets", PackageVersion.Parse("1.0.0")).Assets);
        Assert.Equal(PackageAssets.FromFolders([]), Found(snapshot, source, "Assets", PackageVersion.Parse("2.0.0")).Assets);
        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), Found(snapshot, source, "Assets", PackageVersion.Parse("3.0.0")).Assets);
        Assert.Equal(
            PackageAssets.FromFolders(
            [
                new PackageAssetFolder("build", [F("net8.0")]),
                new PackageAssetFolder("runtimes", []),
            ]),
            Found(snapshot, source, "Assets", PackageVersion.Parse("4.0.0")).Assets);
        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), Found(snapshot, source, "Assets", PackageVersion.Parse("5.0.0")).Assets);
        Assert.Equal(source, snapshot.GetVersionIndex(source, id)!.Source);
    }

    [Fact]
    public void State_default_assets_apply_to_versions_without_their_own_assets()
    {
        var snapshot = RepositoryFixtures.Load("state-default-assets.json").Snapshot;
        var source = Source(NuGetOrg);

        Assert.Equal(
            PackageAssets.FromFolders(
            [
                new PackageAssetFolder("lib", [F("net8.0")]),
                new PackageAssetFolder("ref", [F("net8.0")]),
            ]),
            Found(snapshot, source, "P", PackageVersion.Parse("1.0.0")).Assets);
        Assert.Equal(PackageAssets.FromFolders([]), Found(snapshot, source, "P", PackageVersion.Parse("2.0.0")).Assets);
        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.Expired), Found(snapshot, source, "P", PackageVersion.Parse("3.0.0")).Assets);
    }

    [Fact]
    public void State_availability_reads_back_through_the_contract()
    {
        var snapshot = RepositoryFixtures.Load("state-availability.json").Snapshot;
        var source = Source(NuGetOrg);
        var anonymous = AccessContext.Anonymous;
        var alice = AccessContext.Create("user:alice");
        var checkedAt = new DateTimeOffset(2026, 4, 5, 6, 7, 8, TimeSpan.Zero);

        Assert.Equal(FixtureDefaults.DefaultAvailability(anonymous), Availability(snapshot, source, "1.0.0"));
        Assert.Equal(DownloadAvailability.Available(3, 200, checkedAt, anonymous), Availability(snapshot, source, "2.0.0"));
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, FixtureDefaults.CheckedAt, anonymous), Availability(snapshot, source, "3.0.0"));
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Gone, 1, 410, checkedAt, alice), Availability(snapshot, source, "4.0.0"));
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.NotFound, 1, 404, FixtureDefaults.CheckedAt, anonymous), Availability(snapshot, source, "5.0.0"));
        Assert.Equal(DownloadAvailability.NotChecked(anonymous), Availability(snapshot, source, "6.0.0"));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, 429, checkedAt, anonymous), Availability(snapshot, source, "7.0.0"));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.Expired, 1, null, FixtureDefaults.CheckedAt, anonymous), Availability(snapshot, source, "8.0.0"));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.AccessContextMismatch, 0, null, null, anonymous), Availability(snapshot, source, "9.0.0"));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.AuthenticationFailed, 2, 401, checkedAt, anonymous), Availability(snapshot, source, "10.0.0"));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.SourceAccessDenied, 1, 403, checkedAt, anonymous), Availability(snapshot, source, "11.0.0"));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 200, checkedAt, anonymous), Availability(snapshot, source, "12.0.0"));
        Assert.Equal(FixtureDefaults.DefaultAvailability(anonymous), Availability(snapshot, source, "13.0.0"));
    }

    [Fact]
    public void State_sources_unordered_reads_back_through_the_contract()
    {
        var repository = RepositoryFixtures.Load("state-sources-unordered.json");
        var snapshot = repository.Snapshot;
        var offline = new PackageSource("Microsoft Visual Studio Offline Packages", "http://localhost:5080/v3/index.json");
        var nuget = Source(NuGetOrg);

        Assert.Equal(SourcePriorityPolicy.Unordered, snapshot.SourcePriority);
        Assert.Equal([offline, nuget], snapshot.Sources);
        Assert.Equal(new Uri("http://localhost:5080/v3/index.json"), offline.Url);
        Assert.Equal(AccessContext.Create("user:alice"), snapshot.AccessContext);
        Assert.Equal([offline, nuget], snapshot.GetSources(Id("PackageA")));
        Assert.Equal(
            FixtureDefaults.DefaultAvailability(AccessContext.Create("user:alice")),
            snapshot.GetAvailability(new SourcedPackageIdentity(offline, Id("PackageA"), PackageVersion.Parse("1.0.0"))));
        Assert.Equal(
            FixtureDefaults.DefaultAvailability(AccessContext.Create("user:alice")),
            snapshot.GetAvailability(new SourcedPackageIdentity(nuget, Id("PackageA"), PackageVersion.Parse("1.0.0"))));
    }

    // ---- Некорректные фикстуры ----

    [Theory]
    [MemberData(nameof(InvalidFixtures))]
    public void Every_invalid_fixture_is_rejected_pointing_at_the_problem(string name, string? path, string[] messageAnchors)
    {
        var exception = Assert.Throws<FixtureException>(() => RepositoryFixtures.Load(name));

        Assert.Equal(name, exception.FixtureName);
        Assert.Equal(path, exception.Path);
        Assert.Contains(name, exception.Message, StringComparison.Ordinal);
        foreach (var anchor in messageAnchors)
        {
            Assert.Contains(anchor, exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Rejection_message_names_the_file_the_place_and_the_cause_together()
    {
        var exception = Assert.Throws<FixtureException>(() => RepositoryFixtures.Load("invalid-range.json"));

        Assert.StartsWith(
            """Фикстура репозитория «invalid-range.json» некорректна в $.packages["PackageA"]["nuget.org"]["1.0.0"].groups["net8.0"]["DepA"]: """,
            exception.Message, StringComparison.Ordinal);
        Assert.Contains("floating range", exception.Message, StringComparison.Ordinal);
        Assert.Contains("1.2.*", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadText_names_the_text_in_errors_and_accepts_a_fixture_name()
    {
        var anonymous = Assert.Throws<FixtureException>(() => RepositoryFixtures.LoadText("""{"snapshotId": "x", "sources": [], "packages": {}}"""));

        Assert.Equal("<text>", anonymous.FixtureName);
        Assert.Equal("$.sources", anonymous.Path);
        Assert.Contains("хотя бы один источник", anonymous.Message, StringComparison.Ordinal);

        var named = Assert.Throws<FixtureException>(() => RepositoryFixtures.LoadText("""{"snapshotId": "x", "sources": [], "packages": {}}""", "inline.json"));

        Assert.Equal("inline.json", named.FixtureName);
    }

    [Fact]
    public void Load_of_a_missing_file_throws_FileNotFound()
    {
        Assert.Throws<FileNotFoundException>(() => RepositoryFixtures.Load("no-such-fixture.json"));
    }

    // ---- Строгость загрузчика: что ещё отклоняется, по тексту ----

    [Theory]
    [InlineData("""{"snapshotId": "x", "sources": [], "packages": {}}""", "$.sources", "хотя бы один источник")]
    [InlineData("""{"sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {}}""", "$.snapshotId", "обязательное поле")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "ftp://x"}], "packages": {}}""", "$.sources[0]", "http://")]
    [InlineData("""{"snapshotId": "x", "sourcePriority": "Fastest", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {}}""", "$.sourcePriority", "ExplicitPriority")]
    [InlineData("""{"snapshotId": "x", "accessContext": "user alice", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {}}""", "$.accessContext", "пробельн")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json", "state": "Broken"}], "packages": {}}""", "$.sources[0].state", "Available")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"bad/id": {"nuget.org": {"versions": []}}}}""", """$.packages["bad/id"]""", "синтаксису NuGet")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0"]}}, "a": {"nuget.org": {"versions": []}}}}""", """$.packages["a"]""", "более одного раза")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"allowedSources": [], "nuget.org": {"versions": []}}}}""", "$.packages[\"A\"].allowedSources", "пуст")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": "absent:Corrupted"}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"]""", "missing:")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {"groups": 42}}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"].groups""", "объект групп")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {"assets": {"lib": "net8.0"}}}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"].assets["lib"]""", "массив")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {"listed": "yes"}}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"].listed""", "логическое")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {"retrievedAt": "yesterday"}}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"].retrievedAt""", "ISO 8601")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {"availability": {"status": "Unknown", "reason": "Confirmed"}}}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"].availability""", "противоречива")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {"availability": "Maybe"}}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"].availability""", "Available")]
    [InlineData("[1, 2, 3]", "$", "объект")]
    // Ключевые слова читаются в точном регистре: «строгость» загрузчика распространяется и на регистр.
    [InlineData("""{"snapshotId": "x", "sourcePriority": "unordered", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {}}""", "$.sourcePriority", "неизвестное значение")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json", "state": "available"}], "packages": {}}""", "$.sources[0].state", "Available")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": [], "completeness": "complete"}}}}""", "$.packages[\"A\"][\"nuget.org\"].completeness", "Complete")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": [], "completeness": "Incomplete", "completenessReason": "temporaryfailure"}}}}""", "$.packages[\"A\"][\"nuget.org\"].completenessReason", "неизвестное значение")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": "Missing:Corrupted"}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"]""", "missing:")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {"availability": "unknown"}}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"].availability""", "Available")]
    [InlineData("""{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": "missing:expired"}}}}""", """$.packages["A"]["nuget.org"]["1.0.0"]""", "неизвестное значение")]
    public void Loader_rejects_contradictions_with_the_place_and_the_cause(string json, string path, string anchor)
    {
        var exception = Assert.Throws<FixtureException>(() => RepositoryFixtures.LoadText(json));

        Assert.Equal(path, exception.Path);
        Assert.Contains(anchor, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_keys_inside_nested_objects_are_rejected()
    {
        var json = """{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0"], "1.0.0": {}, "1.0.0": {}}}}}""";

        var exception = Assert.Throws<FixtureException>(() => RepositoryFixtures.LoadText(json));

        Assert.Equal("""$.packages["A"]["nuget.org"]["1.0.0"]""", exception.Path);
        Assert.Contains("более одного раза", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Versions_written_differently_but_equal_are_rejected_as_duplicates()
    {
        // «1.0.0» и «1.0.0.0» — одна версия по NuGet: вторая запись ключа не проходит по дублю ключей, её ловит сравнение версий.
        var json = """{"snapshotId": "x", "sources": [{"name": "nuget.org", "url": "https://api.nuget.org/v3/index.json"}], "packages": {"A": {"nuget.org": {"versions": ["1.0.0", "1.0.0.0"]}}}}""";

        var exception = Assert.Throws<FixtureException>(() => RepositoryFixtures.LoadText(json));

        Assert.Equal("""$.packages["A"]["nuget.org"].versions[1]""", exception.Path);
    }

    // ---- Помощники ----

    private static PackageSource Source(string name) =>
        new(name, name == NuGetOrg ? FixtureDefaults.NuGetOrgUrl : $"https://feeds.example.com/{name}/v3/index.json");

    private static PackageId Id(string id) => PackageId.Create(id);

    private static NuGetFramework F(string framework) => NuGetFramework.Parse(framework);

    private static DependencyGroup Group(string framework, params (string Id, string Range)[] dependencies) =>
        new(
            TargetFrameworks.ParseFromFeed(framework),
            dependencies.Select(dependency => new PackageDependency(Id(dependency.Id), PackageVersionRange.Parse(dependency.Range), TargetFrameworks.ParseFromFeed(framework))),
            frameworkName: framework.Length == 0 ? null : framework);

    private static PackageVersionMetadata Found(IMetadataSnapshot snapshot, PackageSource source, string id, PackageVersion version) =>
        Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, Id(id), version))).Metadata;

    private static DownloadAvailability Availability(IMetadataSnapshot snapshot, PackageSource source, string version) =>
        snapshot.GetAvailability(new SourcedPackageIdentity(source, Id("P"), PackageVersion.Parse(version)));

    private static string FindSolutionRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NuGetResolver.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Корень решения не найден.");
    }
}
