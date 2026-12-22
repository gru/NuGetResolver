using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Билдеры синтетического репозитория (задача 2, п. 1): умолчания, каждое переопределение, порядок источников и
/// ошибки использования. Эквивалентность фикстуре закреплена в <see cref="BuilderMatchesFixtureTests"/>.
/// </summary>
public sealed class SnapshotBuilderTests
{
    private static readonly PackageSource NuGetOrg = new(FixtureDefaults.NuGetOrg, FixtureDefaults.NuGetOrgUrl);

    private static readonly PackageId Id = PackageId.Create("PackageA");

    private static SourcedPackageIdentity Version(PackageSource source, string version) =>
        new(source, Id, PackageVersion.Parse(version));

    // ---- Пример из документации билдера ----

    [Fact]
    public void Example_from_the_docs_builds_the_described_snapshot()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source("nuget.org", "https://api.nuget.org/v3/index.json")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("B", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var a = PackageId.Create("A");
        var b = PackageId.Create("B");
        var identity = new SourcedPackageIdentity(NuGetOrg, a, PackageVersion.Parse("1.0.0"));
        var found = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(identity));

        Assert.Equal("test", snapshot.SnapshotId);
        Assert.Equal([NuGetOrg], snapshot.Sources);
        Assert.Equal(
            [
                new PackageDependency(PackageId.Create("B"), PackageVersionRange.Parse("[1.0.0,)"), NuGetFramework.Parse("net8.0")),
                new PackageDependency(PackageId.Create("C"), PackageVersionRange.Parse("[1.0.0,)"), NuGetFramework.Parse("net8.0")),
            ],
            Assert.IsType<DependencyGroupSet.Known>(found.Metadata.DependencyGroups).Groups[0].Dependencies);
        Assert.Equal([PackageVersion.Parse("1.0.0"), PackageVersion.Parse("2.0.0")], snapshot.GetVersionIndex(NuGetOrg, b)!.Versions);
    }

    // ---- Источники ----

    [Fact]
    public void Source_is_created_implicitly_when_none_is_declared()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("PackageA").Build();

        Assert.Equal([NuGetOrg], snapshot.Sources);
        Assert.Equal(SourceState.IsAvailable(), snapshot.GetSourceState(NuGetOrg));
    }

    [Fact]
    public void Default_source_is_the_first_declared_and_declared_order_is_the_priority_order()
    {
        var internalSource = new PackageSource("internal", "https://feeds.example.com/internal/v3/index.json");
        var snapshot = new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA", p => p.Version("1.0.0"))
            .Build();

        Assert.Equal([internalSource, NuGetOrg], snapshot.Sources);
        Assert.Equal([PackageVersion.Parse("1.0.0")], snapshot.GetVersionIndex(internalSource, Id)!.Versions);
        Assert.Null(snapshot.GetVersionIndex(NuGetOrg, Id));
    }

    [Fact]
    public void Source_default_url_follows_the_name_and_state_is_optional()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source("internal", state: SourceState.IsUnavailable(MetadataUnavailableReason.AuthenticationFailed))
            .Package("PackageA")
            .Build();

        var internalSource = Assert.Single(snapshot.Sources);

        Assert.Equal("https://feeds.example.com/internal/v3/index.json", internalSource.Url.AbsoluteUri);
        Assert.Equal(SourceState.IsUnavailable(MetadataUnavailableReason.AuthenticationFailed), snapshot.GetSourceState(internalSource));
    }

    [Fact]
    public void WithAccessContext_applies_to_versions_and_checks_added_after_it()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("First", p => p.Version("1.0.0"))
            .WithAccessContext("user:alice")
            .Package("Second", p => p.Version("1.0.0", v => v.Unavailable()))
            .Build();

        var anonymous = FixtureDefaults.DefaultAvailability(AccessContext.Anonymous);
        var alice = AccessContext.Create("user:alice");

        // Уровень репозитория — последнее заданное значение; записи, созданные до него, сохраняют прежний контекст.
        Assert.Equal(AccessContext.Create("user:alice"), snapshot.AccessContext);
        Assert.Equal(
            anonymous,
            snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageId.Create("first"), PackageVersion.Parse("1.0.0"))));
        Assert.Equal(
            DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, FixtureDefaults.CheckedAt, alice),
            snapshot.GetAvailability(new SourcedPackageIdentity(NuGetOrg, PackageId.Create("Second"), PackageVersion.Parse("1.0.0"))));
    }

    [Fact]
    public void WithSnapshotId_sets_the_snapshot_id()
    {
        var snapshot = new SnapshotBuilder("net8.0").WithSnapshotId("repo-42").Package("PackageA").Build();

        Assert.Equal("repo-42", snapshot.SnapshotId);
    }

    [Fact]
    public void Unordered_priority_is_kept()
    {
        var snapshot = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered).Package("PackageA").Build();

        Assert.Equal(SourcePriorityPolicy.Unordered, snapshot.SourcePriority);
    }

    // ---- Пакет: источники, полнота индексов, mapping ----

    [Fact]
    public void IndexNotCollected_leaves_no_block_and_IndexIncomplete_marks_the_block()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(FixtureDefaults.NuGetOrg)
            .Source("internal")
            .Package("PackageA", p => p
                .IndexIncomplete("nuget.org", MetadataUnavailableReason.TemporaryFailure, "flat container")
                .IndexNotCollected("internal"))
            .Build();

        var internalSource = snapshot.Sources[1];

        Assert.Null(snapshot.GetVersionIndex(internalSource, Id));
        var index = snapshot.GetVersionIndex(NuGetOrg, Id);
        Assert.NotNull(index);
        Assert.Empty(index.Versions);
        Assert.Equal(Completeness.Incomplete(MetadataUnavailableReason.TemporaryFailure, "flat container"), index.Completeness);
    }

    [Fact]
    public void AllowedSources_restrict_the_sources_of_the_package_only()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(FixtureDefaults.NuGetOrg)
            .Source("internal")
            .Package("PackageA", p => p.AllowedSources("internal"))
            .Package("PackageB")
            .Build();

        Assert.Equal([snapshot.Sources[1]], snapshot.GetSources(Id));
        Assert.Equal(snapshot.Sources, snapshot.GetSources(PackageId.Create("PackageB")));
    }

    [Fact]
    public void From_describes_a_block_of_another_source()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(FixtureDefaults.NuGetOrg)
            .Source("internal")
            .Package("PackageA", p => p
                .Version("1.0.0")
                .From("internal", b => b.Version("3.0.0").Version("2.0.0", v => v.Unavailable(404))))
            .Build();

        var internalSource = snapshot.Sources[1];

        Assert.Equal([PackageVersion.Parse("2.0.0"), PackageVersion.Parse("3.0.0")], snapshot.GetVersionIndex(internalSource, Id)!.Versions);
        Assert.Equal(
            DownloadAvailability.Unavailable(AvailabilityReason.NotFound, 1, 404, FixtureDefaults.CheckedAt, AccessContext.Anonymous),
            snapshot.GetAvailability(Version(internalSource, "2.0.0")));
    }

    // ---- Версия: умолчания ----

    [Fact]
    public void New_version_defaults_to_no_groups_lib_assets_confirmed_availability_and_unknown_listed()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("PackageA", p => p.Versions("1.0.0")).Build();
        var identity = Version(NuGetOrg, "1.0.0");

        var found = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(identity));

        Assert.Equal(DependencyGroupSet.NoDependencies(), found.Metadata.DependencyGroups);
        Assert.Equal(
            PackageAssets.FromFolders([new PackageAssetFolder("lib", [NuGetFramework.Parse("net8.0")])]),
            found.Metadata.Assets);
        Assert.Equal((ListedStatus.Unknown, (string?)null, (DateTimeOffset?)null), (found.Metadata.Listed, found.Metadata.ContentHash, found.Metadata.RetrievedAt));
        Assert.Equal(FixtureDefaults.DefaultAvailability(AccessContext.Anonymous), snapshot.GetAvailability(identity));
    }

    [Fact]
    public void Default_framework_names_the_group_and_lib_folder_of_new_versions()
    {
        var snapshot = new SnapshotBuilder("net6.0").Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("Dep", "*"))).Build();

        var found = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(Version(NuGetOrg, "1.0.0")));
        var groups = Assert.IsType<DependencyGroupSet.Known>(found.Metadata.DependencyGroups);
        var group = Assert.Single(groups.Groups);

        Assert.Equal(NuGetFramework.Parse("net6.0"), group.Framework);
        Assert.Equal([NuGetFramework.Parse("net6.0")], Assert.IsType<PackageAssets.Known>(found.Metadata.Assets).LibFrameworks);
    }

    // ---- Версия: группы зависимостей ----

    [Fact]
    public void DependsOn_keeps_the_feed_spelling_of_the_group_and_sorts_dependencies_by_id()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p.Version("1.0.0", v => v
                .Group(".NETCoreApp,Version=v8.0").DependsOn("Serilog", "[2.0.0,)").DependsOn("approvaltests", "*")))
            .Build();

        var found = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(Version(NuGetOrg, "1.0.0")));
        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(found.Metadata.DependencyGroups).Groups);

        Assert.Equal(("approvaltests", "Serilog"), (group.Dependencies[0].Id.Value, group.Dependencies[1].Id.Value));
        Assert.Equal((".NETCoreApp,Version=v8.0", NuGetFramework.Parse("net8.0")), (group.FrameworkName, group.Framework));
    }

    [Fact]
    public void Group_switches_the_target_of_DependsOn_and_EmptyGroup_adds_an_empty_group()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p.Version("1.0.0", v => v
                .DependsOn("Dep", "*")
                .Group("net6.0").DependsOn("Dep", "[1.0.0,2.0.0)")
                .EmptyGroup("netstandard2.0")))
            .Build();

        var found = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(Version(NuGetOrg, "1.0.0")));
        var groups = Assert.IsType<DependencyGroupSet.Known>(found.Metadata.DependencyGroups).Groups;

        Assert.Equal(
            [("net6.0", "[1.0.0, 2.0.0)"), ("net8.0", "(, )"), ("netstandard2.0", null)],
            groups.Select(group => (group.FrameworkName, group.Dependencies.Count == 1 ? group.Dependencies[0].Range.ToString() : null)).ToArray());
    }

    [Fact]
    public void NoGroups_and_GroupsUnknown_are_distinguished()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.DependsOn("Dep", "*").NoGroups())
                .Version("2.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.SourceAccessDenied, "service index")))
            .Build();

        var noGroups = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(Version(NuGetOrg, "1.0.0")));
        var unknown = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(Version(NuGetOrg, "2.0.0")));

        Assert.Equal(DependencyGroupSet.NoDependencies(), noGroups.Metadata.DependencyGroups);
        Assert.Equal(new DependencyGroupSet.Unknown(MetadataUnavailableReason.SourceAccessDenied, "service index"), unknown.Metadata.DependencyGroups);
    }

    // ---- Версия: assets ----

    [Fact]
    public void Lib_Ref_and_AssetFolder_replace_folders_and_NoAssets_is_known_to_be_empty()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.Lib("net6.0", "net8.0").Ref("net8.0").AssetFolder("build", "net8.0"))
                .Version("2.0.0", v => v.NoAssets())
                .Version("3.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.Expired, "re-check")))
            .Build();

        Assert.Equal(
            PackageAssets.FromFolders(
            [
                new PackageAssetFolder("build", [NuGetFramework.Parse("net8.0")]),
                new PackageAssetFolder("lib", [NuGetFramework.Parse("net6.0"), NuGetFramework.Parse("net8.0")]),
                new PackageAssetFolder("ref", [NuGetFramework.Parse("net8.0")]),
            ]),
            Metadata(snapshot, "1.0.0").Assets);
        Assert.Equal(PackageAssets.FromFolders([]), Metadata(snapshot, "2.0.0").Assets);
        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.Expired, "re-check"), Metadata(snapshot, "3.0.0").Assets);
    }

    [Fact]
    public void Group_with_catch_all_framework_names_matches_NuGet_catch_all()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p.Version("1.0.0", v => v.Group("").DependsOn("Dep", "*")))
            .Build();

        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(Metadata(snapshot, "1.0.0").DependencyGroups).Groups);

        Assert.Equal(NuGetFramework.AnyFramework, group.Framework);
    }

    // ---- Версия: доступность ----

    [Fact]
    public void Available_and_Unavailable_keep_status_reason_http_status_and_time()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.Available(httpStatus: 200, attempts: 3))
                .Version("2.0.0", v => v.Unavailable())
                .Version("3.0.0", v => v.Unavailable(404))
                .Version("4.0.0", v => v.Unavailable(410)))
            .Build();

        Assert.Equal(DownloadAvailability.Available(3, 200, FixtureDefaults.CheckedAt, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "1.0.0")));
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, FixtureDefaults.CheckedAt, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "2.0.0")));
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.NotFound, 1, 404, FixtureDefaults.CheckedAt, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "3.0.0")));
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Gone, 1, 410, FixtureDefaults.CheckedAt, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "4.0.0")));
    }

    [Fact]
    public void AvailabilityUnknown_follows_the_record_rules_of_the_domain()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("2.0.0", v => v.AvailabilityUnknown(AvailabilityReason.AccessContextMismatch))
                .Version("3.0.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure))
                .Version("4.0.0", v => v.AvailabilityUnknown(AvailabilityReason.AuthenticationFailed, attempts: 2, httpStatus: 401)))
            .Build();

        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "1.0.0")));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.AccessContextMismatch, 0, null, null, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "2.0.0")));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 1, null, FixtureDefaults.CheckedAt, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "3.0.0")));
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.AuthenticationFailed, 2, 401, FixtureDefaults.CheckedAt, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "4.0.0")));
    }

    [Fact]
    public void CheckedAt_and_WithAccessContext_apply_to_checks_created_after_them()
    {
        var checkedAt = new DateTimeOffset(2026, 8, 9, 10, 11, 12, TimeSpan.Zero);
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p.Version("1.0.0", v => v
                .Unavailable()
                .CheckedAt(checkedAt)
                .WithAccessContext("user:alice")
                .Available()))
            .Build();

        // Одна запись версии хранит один результат: последний вызов выигрывает, но с временем и контекстом, заданными до него.
        Assert.Equal(DownloadAvailability.Available(1, 206, checkedAt, AccessContext.Create("user:alice")), snapshot.GetAvailability(Version(NuGetOrg, "1.0.0")));
    }

    [Fact]
    public void Availability_takes_the_record_as_is()
    {
        var record = DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 200, new DateTimeOffset(2026, 9, 10, 11, 12, 13, TimeSpan.Zero), AccessContext.Create("user:bob"));
        var snapshot = new SnapshotBuilder("net8.0").Package("PackageA", p => p.Version("1.0.0", v => v.Availability(record))).Build();

        Assert.Equal(record, snapshot.GetAvailability(Version(NuGetOrg, "1.0.0")));
    }

    // ---- Версия: метаданные ----

    [Fact]
    public void Missing_hides_the_metadata_and_the_check()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("Dep", "*").Missing(MetadataUnavailableReason.Corrupted, "bad token")))
            .Build();

        var state = snapshot.GetVersionMetadata(Version(NuGetOrg, "1.0.0"));
        var missing = Assert.IsType<PackageVersionMetadataState.Missing>(state);

        Assert.Equal((MetadataUnavailableReason.Corrupted, "bad token"), (missing.Reason, missing.Detail));
        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "1.0.0")));
    }

    [Fact]
    public void Listed_ContentHash_and_RetrievedAt_are_kept()
    {
        var retrievedAt = new DateTimeOffset(2026, 10, 11, 12, 13, 14, TimeSpan.Zero);
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p.Version("1.0.0", v => v.Listed(false).ContentHash("sha512-abc").RetrievedAt(retrievedAt)))
            .Build();

        var metadata = Metadata(snapshot, "1.0.0");

        Assert.Equal((ListedStatus.Unlisted, "sha512-abc", retrievedAt), (metadata.Listed, metadata.ContentHash, metadata.RetrievedAt));
    }

    [Fact]
    public void Configuring_the_same_version_twice_continues_its_state()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.DependsOn("Dep", "*").Unavailable())
                .Version("1.0.0", v => v.DependsOn("Other", "[2.0.0,)").Listed(false)))
            .Build();

        var metadata = Metadata(snapshot, "1.0.0");
        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(metadata.DependencyGroups).Groups);

        Assert.Equal(["Dep", "Other"], group.Dependencies.Select(dependency => dependency.Id.Value).ToArray());
        Assert.Equal(ListedStatus.Unlisted, metadata.Listed);
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, FixtureDefaults.CheckedAt, AccessContext.Anonymous), snapshot.GetAvailability(Version(NuGetOrg, "1.0.0")));
    }

    [Fact]
    public void UpdatedAt_sets_the_index_update_time()
    {
        var updatedAt = new DateTimeOffset(2026, 11, 12, 13, 14, 15, TimeSpan.Zero);
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("PackageA", p => p.From("nuget.org", b => b.UpdatedAt(updatedAt).Version("1.0.0")))
            .Build();

        Assert.Equal(updatedAt, snapshot.GetVersionIndex(NuGetOrg, Id)!.UpdatedAt);
    }

    // ---- Перечислимое содержимое ----

    [Fact]
    public void BuildRepository_lists_packages_by_id_blocks_by_source_and_versions_ascending()
    {
        var repository = new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("Zeta", p => p.Version("2.0.0"))
            .Package("alpha", p => p
                .From("nuget.org", b => b.Version("2.0.0").Version("1.0.0"))
                .From("internal", b => b.Version("3.0.0")))
            .BuildRepository();

        Assert.Equal(
            ["alpha", "Zeta"],
            repository.Packages.Select(package => package.Id.Value).ToArray());
        Assert.Equal(
            ["internal", "nuget.org"],
            repository.Package(PackageId.Create("ALPHA")).Blocks.Select(block => block.Source.Name).ToArray());
        Assert.Equal(
            [PackageVersion.Parse("1.0.0"), PackageVersion.Parse("2.0.0")],
            repository.Package(PackageId.Create("Alpha")).Blocks[1].Versions.Select(entry => entry.Version).ToArray());
        Assert.Equal(repository.Snapshot.Sources, repository.Sources.Select(entry => entry.Source).ToArray());
    }

    // ---- Ошибки использования ----

    [Fact]
    public void Declaring_the_same_source_or_package_twice_is_an_error()
    {
        var builder = new SnapshotBuilder("net8.0").Source(FixtureDefaults.NuGetOrg).Package("PackageA");

        Assert.Throws<InvalidOperationException>(() => builder.Source(FixtureDefaults.NuGetOrg));
        Assert.Throws<InvalidOperationException>(() => builder.Package("packagea"));
    }

    [Fact]
    public void Undeclared_source_in_From_IndexNotCollected_IndexIncomplete_or_AllowedSources_is_an_error()
    {
        var builder = new SnapshotBuilder("net8.0").Source(FixtureDefaults.NuGetOrg);

        Assert.Throws<InvalidOperationException>(() => builder.Package("PackageA", p => p.From("internal", b => b.Version("1.0.0"))));
        Assert.Throws<InvalidOperationException>(() => builder.Package("PackageB", p => p.IndexNotCollected("internal")));
        Assert.Throws<InvalidOperationException>(() => builder.Package("PackageC", p => p.IndexIncomplete("internal", MetadataUnavailableReason.NotCollected)));
        Assert.Throws<InvalidOperationException>(() => builder.Package("PackageD", p => p.AllowedSources("internal")));
    }

    [Fact]
    public void IndexNotCollected_on_a_described_block_is_an_error()
    {
        var builder = new SnapshotBuilder("net8.0").Source(FixtureDefaults.NuGetOrg);

        Assert.Throws<InvalidOperationException>(() => builder.Package("PackageA", p => p.Version("1.0.0").IndexNotCollected("nuget.org")));
    }

    [Fact]
    public void Two_groups_for_one_framework_are_rejected_by_the_domain()
    {
        Assert.Throws<ArgumentException>(() =>
            new SnapshotBuilder("net8.0")
                .Package("PackageA", p => p.Version("1.0.0", v => v
                    .Group("net8.0").DependsOn("Dep", "*")
                    .Group(".NETCoreApp,Version=v8.0").DependsOn("Dep", "[2.0.0,)"))));
    }

    [Fact]
    public void The_same_dependency_twice_in_one_group_is_rejected_by_the_domain()
    {
        Assert.Throws<ArgumentException>(() =>
            new SnapshotBuilder("net8.0")
                .Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("Dep", "*").DependsOn("dep", "[2.0.0,)"))));
    }

    [Fact]
    public void DependsOn_Group_and_EmptyGroup_after_GroupsUnknown_are_errors()
    {
        var builder = new SnapshotBuilder("net8.0").Package("PackageA");

        Assert.Throws<InvalidOperationException>(() => builder.Package("A", p => p.Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected).DependsOn("Dep", "*"))));
        Assert.Throws<InvalidOperationException>(() => builder.Package("B", p => p.Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected).Group("net8.0"))));
        Assert.Throws<InvalidOperationException>(() => builder.Package("C", p => p.Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected).EmptyGroup("net8.0"))));
    }

    [Fact]
    public void Invalid_versions_ranges_and_ids_are_rejected_by_the_domain()
    {
        Assert.Throws<FormatException>(() => new SnapshotBuilder("net8.0").Package("PackageA", p => p.Version("not-a-version")));
        Assert.Throws<FormatException>(() => new SnapshotBuilder("net8.0").Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("Dep", "1.2.*"))));
        Assert.Throws<FormatException>(() => new SnapshotBuilder("net8.0").Package("not/an/id"));
        Assert.Throws<FormatException>(() => new SnapshotBuilder("net8.0").Package("PackageA", p => p.Version("1.0.0", v => v.DependsOn("bad id", "*"))));
    }

    [Fact]
    public void Unavailable_with_a_status_other_than_403_404_410_is_an_error()
    {
        var builder = new SnapshotBuilder("net8.0").Package("PackageA", p => p.Version("1.0.0"));

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Package("PackageB", p => p.Version("1.0.0", v => v.Unavailable(500))));
    }

    [Fact]
    public void Contradictory_availability_records_are_rejected_by_the_domain()
    {
        var builder = new SnapshotBuilder("net8.0").Package("PackageA", p => p.Version("1.0.0"));

        Assert.Throws<ArgumentException>(() => builder.Package("PackageB", p => p.Version("1.0.0", v => v.Available(httpStatus: 403))));
        Assert.Throws<ArgumentException>(() => builder.Package("PackageC", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked, attempts: 1, httpStatus: null))));
    }

    [Fact]
    public void Constructor_rejects_blank_framework_and_id_and_unknown_priority()
    {
        Assert.Throws<ArgumentException>(() => new SnapshotBuilder(" "));
        Assert.Throws<ArgumentException>(() => new SnapshotBuilder("net8.0", snapshotId: ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SnapshotBuilder("net8.0", (SourcePriorityPolicy)42));
    }

    [Fact]
    public void DefaultFramework_is_exposed()
    {
        Assert.Equal("net8.0", new SnapshotBuilder("net8.0").DefaultFramework);
    }

    private static PackageVersionMetadata Metadata(InMemorySnapshot snapshot, string version) =>
        Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(Version(NuGetOrg, version))).Metadata;
}
