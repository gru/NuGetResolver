using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// In-memory snapshot (задача 2, п. 1): контракт чтения метаданных над синтетическим репозиторием — только
/// чтение, детерминированный порядок, семантика отсутствия данных как в контракте, журнал обращений.
/// </summary>
public sealed class InMemorySnapshotTests
{
    private static readonly PackageSource NuGetOrg = new(FixtureDefaults.NuGetOrg, FixtureDefaults.NuGetOrgUrl);

    private static readonly PackageSource Internal = new("internal", "https://feeds.example.com/internal/v3/index.json");

    private static readonly PackageId PackageA = PackageId.Create("PackageA");

    private static InMemorySnapshot Snapshot(Action<PackageBuilder>? configure = null) =>
        new SnapshotBuilder("net8.0")
            .Source(FixtureDefaults.NuGetOrg)
            .Source("internal")
            .Package("PackageA", p =>
            {
                configure?.Invoke(p);
            })
            .Build();

    [Fact]
    public void Snapshot_exposes_its_id_sources_in_priority_order_and_the_policy()
    {
        var snapshot = new SnapshotBuilder("net8.0", snapshotId: "snap-1")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA")
            .Build();

        Assert.Equal("snap-1", snapshot.SnapshotId);
        Assert.Equal([Internal, NuGetOrg], snapshot.Sources);
        Assert.Equal(SourcePriorityPolicy.ExplicitPriority, snapshot.SourcePriority);
        Assert.Equal(AccessContext.Anonymous, snapshot.AccessContext);
    }

    [Fact]
    public void Unknown_source_and_id_pair_has_no_index()
    {
        var snapshot = Snapshot();

        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, PackageA));
    }

    [Fact]
    public void Package_without_any_block_reads_as_not_collected_in_every_source()
    {
        var snapshot = Snapshot();

        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, PackageA));
        Assert.Null(snapshot.GetVersionIndex(Internal, PackageA));
    }

    [Fact]
    public void Version_without_a_record_is_Missing_NotCollected()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0", static v => v.Missing()));

        var state = snapshot.GetVersionMetadata(new SourcedPackageIdentity(NuGetOrg, PackageA, V("1.0.0")));

        var missing = Assert.IsType<PackageVersionMetadataState.Missing>(state);
        Assert.Equal(MetadataUnavailableReason.NotCollected, missing.Reason);
        Assert.Null(missing.Detail);
    }

    [Fact]
    public void Version_outside_the_index_is_Missing_NotCollected_too()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0", static v => v.Missing()));

        Assert.Equal(
            new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected),
            snapshot.GetVersionMetadata(new SourcedPackageIdentity(NuGetOrg, PackageA, V("9.9.9"))));
    }

    [Fact]
    public void Version_without_a_check_is_NotChecked_in_the_repository_access_context()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .WithAccessContext("user:alice")
            .Package("PackageA", p => p.Version("1.0.0", v => v.Missing()))
            .Build();

        Assert.Equal(
            DownloadAvailability.NotChecked(AccessContext.Create("user:alice")),
            snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageA, V("1.0.0"))));
        Assert.Equal(
            DownloadAvailability.NotChecked(AccessContext.Create("user:alice")),
            snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageA, V("2.0.0"))));
    }

    [Fact]
    public void Package_without_mapping_gets_all_sources_in_priority_order()
    {
        var snapshot = Snapshot();

        Assert.Equal([NuGetOrg, Internal], snapshot.GetSources(PackageA));
        Assert.Equal([NuGetOrg, Internal], snapshot.GetSources(PackageId.Create("PACKAGEA")));
        Assert.Equal([NuGetOrg, Internal], snapshot.GetSources(PackageId.Create("Unknown")));
    }

    [Fact]
    public void Mapped_package_gets_only_its_allowed_sources_in_priority_order()
    {
        // Мapping перечисляет источники не в порядке приоритета: один источник — как раньше, два — в порядке snapshot.
        var onlyInternal = Snapshot(p => p.AllowedSources("internal"));
        var both = Snapshot(p => p.AllowedSources("internal", FixtureDefaults.NuGetOrg));

        Assert.Equal([Internal], onlyInternal.GetSources(PackageA));
        Assert.Equal([NuGetOrg, Internal], both.GetSources(PackageA));
    }

    [Fact]
    public void Unmapped_sources_of_a_mapped_package_still_serve_their_index_if_described()
    {
        // Контракт адресует данные парой «источник + ID» и не зависит от mapping: mapping — дело читателя.
        var snapshot = Snapshot(p => p.AllowedSources("internal").Version("1.0.0"));

        var index = snapshot.GetVersionIndex(NuGetOrg, PackageA);

        Assert.NotNull(index);
        Assert.Equal([V("1.0.0")], index.Versions);
    }

    [Fact]
    public void Source_state_is_read_per_source()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(FixtureDefaults.NuGetOrg)
            .Source("internal", state: SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"))
            .Package("PackageA")
            .Build();

        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(NuGetOrg));
        Assert.Equal(SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"), snapshot.GetSourceState(Internal));
    }

    [Fact]
    public void Unknown_source_state_is_an_argument_error()
    {
        var snapshot = Snapshot();

        Assert.Throws<ArgumentException>(() => snapshot.GetSourceState(new PackageSource("mirror", "https://feeds.example.com/mirror/v3/index.json")));
    }

    [Fact]
    public void Index_keeps_versions_sorted_unique_with_completeness_and_update_time()
    {
        var snapshot = Snapshot(p => p
            .IndexIncomplete("nuget.org", MetadataUnavailableReason.TemporaryFailure, "flat container")
            .Version("2.0.0")
            .Version("1.0.0")
            .Version("1.0.0.0"));

        var index = snapshot.GetVersionIndex(NuGetOrg, PackageA);

        Assert.NotNull(index);
        Assert.Equal([V("1.0.0"), V("2.0.0")], index.Versions);
        Assert.Equal(Completeness.Incomplete(MetadataUnavailableReason.TemporaryFailure, "flat container"), index.Completeness);
        Assert.Equal(FixtureDefaults.UpdatedAt, index.UpdatedAt);
        Assert.Equal((NuGetOrg, PackageA), (index.Source, index.Id));
    }

    [Fact]
    public void Version_metadata_bind_identity_groups_assets_listed_hash_and_retrieved_time()
    {
        var retrievedAt = new DateTimeOffset(2026, 6, 7, 8, 9, 10, TimeSpan.Zero);
        var snapshot = Snapshot(p => p.Version("1.0.0", v => v
            .DependsOn("Dep", "[1.0.0,)")
            .Ref("net8.0")
            .Listed(false)
            .ContentHash("sha512-hash")
            .RetrievedAt(retrievedAt)));

        var identity = new SourcedPackageIdentity(NuGetOrg, PackageA, V("1.0.0"));
        var found = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(identity));

        Assert.Equal(identity, found.Metadata.Identity);
        Assert.Equal(
            DependencyGroupSet.FromGroups(
            [
                new DependencyGroup(
                    NuGetFramework.Parse("net8.0"),
                    [new PackageDependency(PackageId.Create("Dep"), PackageVersionRange.Parse("[1.0.0,)"), NuGetFramework.Parse("net8.0"))]),
            ]),
            found.Metadata.DependencyGroups);
        Assert.Equal(
            PackageAssets.FromFolders(
            [
                new PackageAssetFolder("lib", [NuGetFramework.Parse("net8.0")]),
                new PackageAssetFolder("ref", [NuGetFramework.Parse("net8.0")]),
            ]),
            found.Metadata.Assets);
        Assert.Equal((ListedStatus.Unlisted, "sha512-hash", retrievedAt), (found.Metadata.Listed, found.Metadata.ContentHash, found.Metadata.RetrievedAt));
    }

    [Fact]
    public void Availability_is_read_per_source_and_version()
    {
        var checkedAt = new DateTimeOffset(2026, 7, 8, 9, 10, 11, TimeSpan.Zero);
        var snapshot = Snapshot(p => p
            .Version("1.0.0")
            .From("internal", b => b.Version("1.0.0", v => v.CheckedAt(checkedAt).Unavailable(410))));

        var nuGet = snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageA, V("1.0.0")));
        var internalRecord = snapshot.GetAvailability(new SourcedPackageIdentity(Internal, PackageA, V("1.0.0")));

        Assert.Equal(FixtureDefaults.DefaultAvailability(AccessContext.Anonymous), nuGet);
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Gone, 1, 410, checkedAt, AccessContext.Anonymous), internalRecord);
    }

    [Fact]
    public void Metadata_of_a_missing_record_keeps_its_reason_and_detail()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0", v => v.Missing(MetadataUnavailableReason.Corrupted, "index.json: unexpected token")));

        var missing = Assert.IsType<PackageVersionMetadataState.Missing>(
            snapshot.GetVersionMetadata(new SourcedPackageIdentity(NuGetOrg, PackageA, V("1.0.0"))));

        Assert.Equal(MetadataUnavailableReason.Corrupted, missing.Reason);
        Assert.Equal("index.json: unexpected token", missing.Detail);
    }

    // ---- Журнал обращений ----

    [Fact]
    public void Calls_logs_every_method_with_its_address_in_order()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0"));
        IMetadataSnapshot contract = snapshot;
        var identity = new SourcedPackageIdentity(NuGetOrg, PackageA, V("1.0.0"));

        contract.GetSources(PackageA);
        contract.GetSourceState(NuGetOrg);
        contract.GetVersionIndex(NuGetOrg, PackageA);
        contract.GetVersionMetadata(identity);
        contract.GetAvailability(identity);
        _ = contract.SnapshotId;
        _ = contract.Sources;
        _ = contract.SourcePriority;

        Assert.Equal(
            [
                new SnapshotCall(SnapshotCallKind.GetSources, PackageA, null, null),
                new SnapshotCall(SnapshotCallKind.GetSourceState, null, NuGetOrg, null),
                new SnapshotCall(SnapshotCallKind.GetVersionIndex, PackageA, NuGetOrg, null),
                new SnapshotCall(SnapshotCallKind.GetVersionMetadata, PackageA, NuGetOrg, V("1.0.0")),
                new SnapshotCall(SnapshotCallKind.GetAvailability, PackageA, NuGetOrg, V("1.0.0")),
            ],
            snapshot.Calls.Calls);
        Assert.Equal(5, snapshot.Calls.Count);
    }

    [Fact]
    public void Calls_report_requested_ids_counts_and_presence_ignoring_id_case()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0"));
        var identity = new SourcedPackageIdentity(NuGetOrg, PackageA, V("1.0.0"));

        snapshot.GetSources(PackageA);
        snapshot.GetVersionIndex(NuGetOrg, PackageA);
        snapshot.GetVersionIndex(Internal, PackageId.Create("packagea"));
        snapshot.GetVersionIndex(Internal, PackageId.Create("PackageB"));

        Assert.Equal([PackageA, PackageId.Create("PackageB")], snapshot.Calls.RequestedIds);
        Assert.Equal(2, snapshot.Calls.CountOf(SnapshotCallKind.GetVersionIndex, PackageA));
        Assert.Equal(3, snapshot.Calls.CountOf(SnapshotCallKind.GetVersionIndex));
        Assert.Equal(0, snapshot.Calls.CountOf(SnapshotCallKind.GetAvailability, PackageA));
        Assert.True(snapshot.Calls.WasRequested(PackageA));
        Assert.False(snapshot.Calls.WasRequested(PackageId.Create("PackageC")));
    }

    [Fact]
    public void WasRequested_matches_the_id_regardless_of_case_and_instance()
    {
        // Все утверждения «ID не запрашивался» держатся на этом: журнал сравнивает ID по значению (без учёта регистра),
        // а не по экземпляру и не по регистру строки.
        var snapshot = Snapshot(p => p.Version("1.0.0"));

        snapshot.GetSources(PackageId.Create("packagea"));

        Assert.True(snapshot.Calls.WasRequested(PackageA));
        Assert.True(snapshot.Calls.WasRequested(PackageId.Create("PACKAGEA")));
        Assert.False(snapshot.Calls.WasRequested(PackageId.Create("PackageB")));
    }

    [Fact]
    public void Calls_are_empty_for_a_fresh_snapshot_and_Reset_clears_the_log()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0"));

        Assert.Empty(snapshot.Calls.Calls);
        Assert.Empty(snapshot.Calls.RequestedIds);

        snapshot.GetSources(PackageA);
        Assert.Single(snapshot.Calls.Calls);

        snapshot.Calls.Reset();

        Assert.Empty(snapshot.Calls.Calls);
        Assert.Equal(0, snapshot.Calls.Count);
    }

    [Fact]
    public void Calls_are_per_snapshot_instance()
    {
        var first = Snapshot(p => p.Version("1.0.0"));
        var second = Snapshot(p => p.Version("1.0.0"));

        first.GetSources(PackageA);

        Assert.Single(first.Calls.Calls);
        Assert.Empty(second.Calls.Calls);
    }

    [Fact]
    public void Null_arguments_are_rejected()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0"));
        IMetadataSnapshot contract = snapshot;

        Assert.Throws<ArgumentNullException>(() => contract.GetSources(null!));
        Assert.Throws<ArgumentNullException>(() => contract.GetSourceState(null!));
        Assert.Throws<ArgumentNullException>(() => contract.GetVersionIndex(null!, PackageA));
        Assert.Throws<ArgumentNullException>(() => contract.GetVersionIndex(NuGetOrg, null!));
        Assert.Throws<ArgumentNullException>(() => contract.GetVersionMetadata(null!));
        Assert.Throws<ArgumentNullException>(() => contract.GetAvailability(null!));
        Assert.Throws<ArgumentNullException>(() => snapshot.Calls.CountOf(SnapshotCallKind.GetSources, null!));
        Assert.Throws<ArgumentNullException>(() => snapshot.Calls.WasRequested(null!));
    }

    [Fact]
    public void Null_arguments_do_not_reach_the_log()
    {
        var snapshot = Snapshot(p => p.Version("1.0.0"));

        Assert.Throws<ArgumentNullException>(() => snapshot.GetSources(null!));

        Assert.Empty(snapshot.Calls.Calls);
    }

    private static PackageVersion V(string text) => PackageVersion.Parse(text);
}
