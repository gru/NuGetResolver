using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Сценарии ТЗ §13 на уровне хранения (задача 4, этап 1): что файловый кеш хранит и что файловый snapshot отвечает
/// Solver'у. Сетевая часть сценариев — задача этапов 2–3; здесь закреплены запись причин и статусов по feed,
/// версии и контексту доступа, их раздельность и честность ответов snapshot'а.
/// </summary>
public sealed class CacheScenarioTests
{
    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    private static readonly PackageSource Internal = new("internal", "https://feeds.example.com/internal/v3/index.json");

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly NuGetFramework Net8 = TargetFrameworks.ParseInput("net8.0");

    // ---- T04: constraint-only отсутствует в графе ----

    [Fact]
    public void T04_Constraint_only_package_absent_from_every_feed_needs_no_cache_files_and_stays_out_of_the_catalogue()
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load("t04-constraint-only-absent.json");
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("C", "[1.0.0,)")).Build();

        var result = CacheTestWrite.Search(snapshot, requirements);

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([new CatalogEntry.Root(PackageId.Create("A"), One, 0)], result.Catalog);
        Assert.Equal(CacheTestWrite.Search(repository.Snapshot, requirements), result);
        Assert.Equal(["a"], Directory.GetDirectories(Path.Combine(directory.CacheRoot, "packages", "nuget.org")).Select(static path => Path.GetFileName(path)));
        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, PackageId.Create("C")));
    }

    // ---- T15: группы по TFM хранятся для всех TFM ----

    [Theory]
    [InlineData("net6.0", "X6")]
    [InlineData("net8.0", "X8")]
    [InlineData("net10.0", "X10")]
    public void T15_Dependency_groups_are_stored_for_every_tfm_and_the_group_of_the_target_is_chosen_from_the_file(string targetFramework, string expectedDependency)
    {
        using var directory = new CacheTestDirectory();
        var repository = RepositoryFixtures.Load("t15-groups-per-tfm.json");
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);

        var metadata = CacheTestRead.Found(snapshot, NuGetOrg, "P", One);
        var selection = ApplicableGroupSelector.Select(metadata, TargetFrameworks.ParseInput(targetFramework));

        Assert.Equal(4, Assert.IsType<DependencyGroupSet.Known>(metadata.DependencyGroups).Groups.Count);
        Assert.Equal([expectedDependency], Assert.IsType<ApplicableDependencyGroup.WithDependencies>(selection.Group).Dependencies.Select(static dependency => dependency.Id.Value));
    }

    // ---- T20: offline-режим ----

    [Fact]
    public void T20_Offline_snapshot_reports_what_is_missing_from_an_incomplete_cache_and_changes_nothing()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        var before = directory.TreeImage(directory.CacheRoot);

        var snapshot = CacheTestWrite.OpenAnonymous(directory.CacheRoot);
        var result = CacheTestWrite.Search(snapshot, TestRequirements.Roots(("A", "*")).Build());

        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, PackageId.Create("A")));
        Assert.Equal(new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected), snapshot.GetVersionMetadata(new SourcedPackageIdentity(NuGetOrg, PackageId.Create("A"), One)));
        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageId.Create("A"), One)));
        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.NotEmpty(result.Incompleteness);
        Assert.All(result.Incompleteness, static item => Assert.True(item.IsCollectable));
        Assert.Equal(before, directory.TreeImage(directory.CacheRoot));
    }

    // ---- T21: повторный collect ----

    [Fact]
    public void T21_Repeated_collect_reuses_unchanged_records_and_new_versions_appear_after_a_refresh()
    {
        using var directory = new CacheTestDirectory();
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0"))));
        var firstId = CacheTestWrite.OpenAnonymous(directory.CacheRoot).SnapshotId;
        var metadataFile = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "1.0.0.json");
        var unchangedMetadata = File.ReadAllBytes(metadataFile);

        // Повторный collect: те же данные — те же записи, тот же идентификатор snapshot'а.
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0"))));
        var repeatedId = CacheTestWrite.OpenAnonymous(directory.CacheRoot).SnapshotId;

        // Refresh: в feed появилась новая версия.
        CacheTestWrite.Write(directory.CacheRoot, CacheTestWrite.Repository(b => b.Package("A", p => p.Versions("1.0.0", "2.0.0"))));
        var refreshed = CacheTestWrite.OpenAnonymous(directory.CacheRoot);

        Assert.Equal(firstId, repeatedId);
        Assert.Equal([One, PackageVersion.Parse("2.0.0")], refreshed.GetVersionIndex(NuGetOrg, PackageId.Create("A"))!.Versions);
        Assert.NotEqual(firstId, refreshed.SnapshotId);
        Assert.Equal(unchangedMetadata, File.ReadAllBytes(metadataFile));
    }

    // ---- T22: два feeds, один ID и версия, разные метаданные ----

    [Fact]
    public void T22_Same_id_and_version_in_two_feeds_are_stored_apart_with_their_own_metadata()
    {
        using var directory = new CacheTestDirectory();
        var repository = TwoFeedsRepository();
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var internalFile = Path.Combine(directory.CacheRoot, "packages", "internal", "a", "1.0.0.json");
        var publicFile = Path.Combine(directory.CacheRoot, "packages", "nuget.org", "a", "1.0.0.json");

        Assert.Equal("B", DependenciesOf(CacheTestRead.Found(snapshot, Internal, "A", One)));
        Assert.Equal("C", DependenciesOf(CacheTestRead.Found(snapshot, NuGetOrg, "A", One)));
        Assert.NotEqual(File.ReadAllBytes(internalFile), File.ReadAllBytes(publicFile));
    }

    [Fact]
    public void T22_With_an_explicit_priority_the_search_uses_the_first_feed_and_never_mixes_the_two()
    {
        using var directory = new CacheTestDirectory();
        var repository = TwoFeedsRepository();
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var requirements = TestRequirements.Roots(("A", "[1.0.0]")).Build();

        var result = CacheTestWrite.Search(CacheTestWrite.Open(directory.CacheRoot, repository), requirements);

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal(Internal, result.Graph!.Find(PackageId.Create("A"))!.Identity.Source);
        Assert.Equal(CacheTestWrite.Search(repository.Snapshot, requirements), result);
    }

    [Fact]
    public void T22_Without_a_priority_the_search_reports_the_conflict_instead_of_merging_metadata()
    {
        using var directory = new CacheTestDirectory();
        var repository = TwoFeedsRepository(SourcePriorityPolicy.Unordered);
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var requirements = TestRequirements.Roots(("A", "[1.0.0]")).Build();

        var result = CacheTestWrite.Search(CacheTestWrite.Open(directory.CacheRoot, repository), requirements);

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(CacheTestWrite.Search(repository.Snapshot, requirements), result);
    }

    // ---- T27–T34, T36: результаты проверки по feed и версии ----

    [Fact]
    public void T27_Package_level_403_is_stored_as_Unavailable_for_its_feed_and_version_and_is_not_a_source_failure()
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p
            .From("internal", block => block.Version("1.0.0").Version("2.0.0", v => v.Unavailable(403)))));
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);

        Assert.Equal(
            DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, FixtureDefaults.CheckedAt, AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("A"), PackageVersion.Parse("2.0.0"))));
        Assert.IsType<SourceState.Available>(snapshot.GetSourceState(Internal));
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("A"), One)).IsConfirmed);
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("B"), One)).IsConfirmed);
    }

    [Theory]
    [InlineData(404, AvailabilityReason.NotFound)]
    [InlineData(410, AvailabilityReason.Gone)]
    public void T28_Package_level_404_or_410_of_a_transitive_version_is_Unavailable_while_other_versions_and_feeds_stay_available(int httpStatus, AvailabilityReason reason)
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("U", p => p
            .From("internal", block => block
                .Version("1.0.0", v => v.Unavailable(httpStatus))
                .Version("1.1.0"))
            .From("nuget.org", block => block.Version("1.0.0"))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var id = PackageId.Create("U");

        Assert.Equal(
            DownloadAvailability.Unavailable(reason, 1, httpStatus, FixtureDefaults.CheckedAt, AccessContext.Anonymous),
            snapshot.GetAvailability(new SourcedPackageIdentity(Internal, id, One)));
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(Internal, id, PackageVersion.Parse("1.1.0"))).IsConfirmed);
        Assert.True(snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, id, One)).IsConfirmed);
    }

    [Fact]
    public void T29_401_is_kept_as_Unknown_AuthenticationFailed_and_never_turns_into_unavailability_or_absence()
    {
        using var directory = new CacheTestDirectory();
        var alice = AccessContext.Create("user:alice");
        var repository = AvailabilityRepository(
            b => b.WithAccessContext(alice.Id).Package("A", p => p.Version("1.0.0", v => v.CheckedAt(FixtureDefaults.CheckedAt).AvailabilityUnknown(AvailabilityReason.AuthenticationFailed, attempts: 2, httpStatus: 401))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var identity = new SourcedPackageIdentity(Internal, PackageId.Create("A"), One);

        var availability = snapshot.GetAvailability(identity);

        Assert.Equal(AvailabilityStatus.Unknown, availability.Status);
        Assert.Equal(AvailabilityReason.AuthenticationFailed, availability.Reason);
        Assert.Equal(401, availability.HttpStatus);
        Assert.False(availability.IsUnavailable);
        Assert.Equal([One], snapshot.GetVersionIndex(Internal, identity.Id)!.Versions);
    }

    [Fact]
    public void T30_403_on_the_service_index_keeps_the_source_unavailable_and_leaves_its_collected_data_and_other_sources_readable()
    {
        using var directory = new CacheTestDirectory();
        var repository = new SnapshotBuilder("net8.0")
            .Source("internal", state: SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"))
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("internal", block => block.Versions("1.0.0")))
            .BuildRepository();
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var requirements = TestRequirements.Roots(("A", "*")).Build();

        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var result = CacheTestWrite.Search(snapshot, requirements);

        Assert.Equal(SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"), snapshot.GetSourceState(Internal));
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(NuGetOrg));
        Assert.Equal([One], snapshot.GetVersionIndex(Internal, PackageId.Create("A"))!.Versions);
        Assert.NotEqual(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(CacheTestWrite.Search(repository.Snapshot, requirements), result);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(206)]
    public void T31_A_confirmed_check_with_http_200_or_206_is_stored_and_read_back_as_Available(int httpStatus)
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p.Version("1.0.0", v => v.Available(httpStatus: httpStatus))));
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var availability = CacheTestWrite.Open(directory.CacheRoot, repository).GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("A"), One));

        Assert.Equal(DownloadAvailability.Available(1, httpStatus, FixtureDefaults.CheckedAt, AccessContext.Anonymous), availability);
    }

    [Fact]
    public void T32_A_check_confirmed_by_the_plain_get_fallback_stays_Available_and_a_forbidden_get_stays_Unavailable()
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p
            .Version("1.0.0", v => v.Available(httpStatus: 200, attempts: 2))
            .Version("2.0.0", v => v.Unavailable(403))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var id = PackageId.Create("A");

        var fallback = snapshot.GetAvailability(new SourcedPackageIdentity(Internal, id, One));
        var forbidden = snapshot.GetAvailability(new SourcedPackageIdentity(Internal, id, PackageVersion.Parse("2.0.0")));

        Assert.Equal((AvailabilityStatus.Available, 200, 2), (fallback.Status, fallback.HttpStatus, fallback.Attempts));
        Assert.Equal(AvailabilityStatus.Unavailable, forbidden.Status);
    }

    [Theory]
    [InlineData(3, 206)]
    [InlineData(3, 200)]
    [InlineData(2, 206)]
    public void T33_Availability_confirmed_after_retries_keeps_the_final_status_and_the_number_of_attempts(int attempts, int finalStatus)
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p.Version("1.0.0", v => v.Available(httpStatus: finalStatus, attempts: attempts))));
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var availability = CacheTestWrite.Open(directory.CacheRoot, repository).GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("A"), One));

        Assert.Equal(DownloadAvailability.Available(attempts, finalStatus, FixtureDefaults.CheckedAt, AccessContext.Anonymous), availability);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(null)]
    public void T34_Exhausted_retries_are_stored_as_Unknown_TemporaryFailure_and_never_become_Unavailable(int? httpStatus)
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: httpStatus))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);

        var availability = snapshot.GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("A"), One));
        var result = CacheTestWrite.Search(snapshot, TestRequirements.Roots(("A", "*")).Build());

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, httpStatus, FixtureDefaults.CheckedAt, AccessContext.Anonymous), availability);
        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Equal(CacheTestWrite.Search(repository.Snapshot, TestRequirements.Roots(("A", "*")).Build()), result);
    }

    [Fact]
    public void T35_Cache_holds_an_explicit_access_context_id_and_the_authenticated_flag_and_never_credentials()
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(
            b => b.WithAccessContext("ctx-7f3a").Package("A", p => p.Version("1.0.0", v => v.Available(httpStatus: 200))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        CacheWriter.Open(directory.CacheRoot).WriteManifest(
            new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority,
            [
                new CacheSourceEntry(Internal, 0, authenticated: true),
                new CacheSourceEntry(NuGetOrg, 1, authenticated: false),
            ]));

        var files = directory.FilesUnder(directory.CacheRoot).Select(file => File.ReadAllText(Path.Combine(directory.CacheRoot, file))).ToArray();

        Assert.All(files, text => Assert.DoesNotContain("CANARY_USER", text, StringComparison.Ordinal));
        Assert.All(files, text => Assert.DoesNotContain("CANARY_PASSWORD", text, StringComparison.Ordinal));
        Assert.Contains(files, static text => text.Contains("\"authenticated\": true", StringComparison.Ordinal));
        Assert.True(Directory.Exists(Path.Combine(directory.CacheRoot, "availability", "ctx-7f3a")), "ключ контекста — идентификатор, не секрет");
    }

    [Theory]
    [InlineData("https://CANARY_USER:CANARY_PASSWORD@feeds.example.com/v3/index.json")]
    [InlineData("https://feeds.example.com/v3/index.json?token=CANARY_PASSWORD")]
    [InlineData("https://feeds.example.com/v3/index.json#CANARY_PASSWORD")]
    public void T35_Source_urls_with_credentials_or_tokens_are_rejected_before_they_can_reach_the_cache(string url)
        => Assert.Throws<ArgumentException>(() => new PackageSource("internal", url));

    [Fact]
    public void T36_A_version_unavailable_in_one_feed_and_available_in_another_keeps_each_feed_s_own_result_and_metadata()
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p
            .From("internal", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("B", "[1.0.0,)").Unavailable(403)))
            .From("nuget.org", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("C", "[1.0.0,)")))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var id = PackageId.Create("A");

        Assert.Equal(AvailabilityStatus.Unavailable, snapshot.GetAvailability(new SourcedPackageIdentity(Internal, id, One)).Status);
        Assert.Equal(AvailabilityStatus.Available, snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, id, One)).Status);
        Assert.Equal("B", DependenciesOf(CacheTestRead.Found(snapshot, Internal, "A", One)));
        Assert.Equal("C", DependenciesOf(CacheTestRead.Found(snapshot, NuGetOrg, "A", One)));
    }

    // ---- T38: доступность транзитивной версии не проверена ----

    [Fact]
    public void T38_A_transitive_version_without_a_confirmed_check_is_NotChecked_and_blocks_a_proven_verdict()
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b
            .Package("T", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);
        var requirements = TestRequirements.Roots(("T", "*")).Build();

        var availability = snapshot.GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("U"), One));
        var result = CacheTestWrite.Search(snapshot, requirements);

        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), availability);
        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Contains(result.Incompleteness, static item => item.Kind == IncompletenessKind.AvailabilityUnknown && item.IsCollectable);
        Assert.Equal(CacheTestWrite.Search(repository.Snapshot, requirements), result);
    }

    // ---- T39: HTTP 200 без байтов пакета; отмена ----

    [Fact]
    public void T39_Http_200_without_package_bytes_stays_Unknown_ProtocolError_and_is_never_confirmed()
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p
            .Version("1.0.0", v => v.CheckedAt(FixtureDefaults.CheckedAt).AvailabilityUnknown(AvailabilityReason.ProtocolError, attempts: 1, httpStatus: 200))));
        CacheTestWrite.Write(directory.CacheRoot, repository);

        var availability = CacheTestWrite.Open(directory.CacheRoot, repository).GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("A"), One));

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 200, FixtureDefaults.CheckedAt, AccessContext.Anonymous), availability);
        Assert.False(availability.IsConfirmed);
    }

    [Fact]
    public void T39_A_write_cancelled_midway_leaves_the_cache_readable_and_the_record_unconfirmed()
    {
        using var directory = new CacheTestDirectory();
        var repository = AvailabilityRepository(b => b.Package("A", p => p.Version("1.0.0", v => v.Missing(MetadataUnavailableReason.NotCollected))));
        CacheTestWrite.Write(directory.CacheRoot, repository);
        var cancelledDirectory = Path.Combine(directory.CacheRoot, "availability", "anonymous", "internal", "a");
        Directory.CreateDirectory(cancelledDirectory);
        File.WriteAllText(Path.Combine(cancelledDirectory, $"1.0.0.json.{Guid.NewGuid():N}.tmp"), """{ "status": "Avail""");

        var snapshot = CacheTestWrite.Open(directory.CacheRoot, repository);

        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), snapshot.GetAvailability(new SourcedPackageIdentity(Internal, PackageId.Create("A"), One)));
        Assert.Empty(snapshot.CorruptedFiles);
    }

    // ---- Помощники ----

    // Два feeds: internal (высокий приоритет) и nuget.org. В обоих — A 1.0.0 с разными метаданными;
    // B есть только в internal, C — только в nuget.org (в другом feed индекс собран и подтверждённо пуст).
    private static FixtureRepository TwoFeedsRepository(SourcePriorityPolicy priority = SourcePriorityPolicy.ExplicitPriority) =>
        new SnapshotBuilder("net8.0", priority, "t22-two-feeds")
            .Source("internal", "https://feeds.example.com/internal/v3/index.json")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p
                .From("internal", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("B", "[1.0.0,)")))
                .From("nuget.org", block => block.Version("1.0.0", v => v.Group("net8.0").DependsOn("C", "[1.0.0,)"))))
            .Package("B", p => p
                .From("internal", block => block.Versions("1.0.0"))
                .From("nuget.org", block => block.Versions()))
            .Package("C", p => p
                .From("internal", block => block.Versions())
                .From("nuget.org", block => block.Versions("1.0.0")))
            .BuildRepository();

    // Источники internal (первый, версии по умолчанию) и nuget.org; пакет B есть в internal — для проверок
    // «остальное цело». Контекст доступа задают внутри configure (WithAccessContext) до добавления версий.
    private static FixtureRepository AvailabilityRepository(Action<SnapshotBuilder> configure)
    {
        var builder = new SnapshotBuilder("net8.0", snapshotId: "cache-scenario");
        builder.Source("internal", "https://feeds.example.com/internal/v3/index.json");
        builder.Source(FixtureDefaults.NuGetOrg);
        builder.Package("B", p => p.From("internal", block => block.Versions("1.0.0")));
        configure(builder);
        return builder.BuildRepository();
    }

    private static string DependenciesOf(PackageVersionMetadata metadata) =>
        Assert.Single(Assert.IsType<ApplicableDependencyGroup.WithDependencies>(
            ApplicableGroupSelector.Select(metadata, Net8).Group).Dependencies).Id.Value;
}
