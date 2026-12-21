using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Зависимости и dependency groups версий пакета (ТЗ §9.2, §10.1, §10.3): группы хранятся для всех TFM,
/// а отсутствие группы, пустая группа, неизвестные метаданные и подтверждённое отсутствие зависимостей
/// различаются; сведения об assets могут быть неизвестны.
/// </summary>
public sealed class DependencyGroupsTests
{
    private static readonly NuGetFramework Net6 = NuGetFramework.Parse("net6.0");

    private static readonly NuGetFramework Net8 = NuGetFramework.Parse("net8.0");

    private static readonly NuGetFramework NetStandard2 = NuGetFramework.Parse("netstandard2.0");

    private static SourcedPackageIdentity Identity() =>
        new(
            new PackageSource("nuget.org", "https://api.nuget.org/v3/index.json"),
            PackageId.Create("PackageA"),
            PackageVersion.Parse("2.0.0"));

    private static PackageDependency Dependency(string id, string range, NuGetFramework framework) =>
        new(PackageId.Create(id), PackageVersionRange.Parse(range), framework);

    // ---- Зависимость (ТЗ §10.1) ----

    [Fact]
    public void Dependency_keeps_its_id_range_and_group_framework()
    {
        var dependency = Dependency("PackageB", "[2.0.0,)", Net8);

        Assert.Equal((PackageId.Create("PackageB"), PackageVersionRange.Parse("[2.0.0,)"), Net8), (dependency.Id, dependency.Range, dependency.Framework));
    }

    [Fact]
    public void Dependency_prints_id_and_range()
        => Assert.Equal("PackageB [2.0.0, )", Dependency("PackageB", "[2.0.0,)", Net8).ToString());

    // ---- Dependency group ----

    [Fact]
    public void Group_keeps_dependencies_sorted_by_id()
    {
        var group = new DependencyGroup(
            Net8,
            [Dependency("Serilog", "[2.0.0,)", Net8), Dependency("PackageB", "[1.0.0,)", Net8), Dependency("approvaltests", "[3.0.0,)", Net8)]);

        Assert.Equal(["approvaltests", "PackageB", "Serilog"], group.Dependencies.Select(static d => d.Id.Value));
    }

    [Fact]
    public void Group_with_dependencies_is_not_empty()
        => Assert.False(new DependencyGroup(Net8, [Dependency("PackageB", "[1.0.0,)", Net8)]).IsEmpty);

    [Fact]
    public void Group_prints_framework_and_dependency_count()
        => Assert.Equal("net8.0: 3", new DependencyGroup(
            Net8,
            [Dependency("Serilog", "[2.0.0,)", Net8), Dependency("PackageB", "[1.0.0,)", Net8), Dependency("approvaltests", "[3.0.0,)", Net8)]).ToString());

    [Fact]
    public void Group_rejects_a_dependency_declared_for_another_framework()
        => Assert.Throws<ArgumentException>(() => new DependencyGroup(Net8, [Dependency("PackageB", "[1.0.0,)", Net6)]));

    // ТЗ §10.3: «Не применять одновременно все dependency groups одной версии» — внутри группы один ID встречается один раз.
    [Fact]
    public void Group_rejects_duplicate_ids_after_case_normalization()
        => Assert.Throws<ArgumentException>(
            () => new DependencyGroup(Net8, [Dependency("PackageB", "[1.0.0,)", Net8), Dependency("packageb", "[2.0.0,)", Net8)]));

    [Fact]
    public void Group_rejects_a_null_dependency()
        => Assert.Throws<ArgumentException>(() => new DependencyGroup(Net8, [null!]));

    [Fact]
    public void Group_is_an_immutable_snapshot_of_the_input()
    {
        var source = new List<PackageDependency> { Dependency("PackageB", "[2.0.0,)", Net8) };

        var group = new DependencyGroup(Net8, source);
        source.Add(Dependency("PackageC", "[1.0.0,)", Net8));

        Assert.Single(group.Dependencies);
    }

    [Fact]
    public void Group_keeps_the_framework_name_as_it_came_from_the_feed()
        => Assert.Equal("NETCoreApp,Version=v8.0", new DependencyGroup(Net8, [], "NETCoreApp,Version=v8.0").FrameworkName);

    [Fact]
    public void Group_framework_name_defaults_to_the_canonical_short_name()
        => Assert.Equal("net8.0", new DependencyGroup(Net8, []).FrameworkName);

    [Fact]
    public void Group_rejects_a_blank_framework_name()
        => Assert.Throws<ArgumentException>(() => new DependencyGroup(Net8, [], " "));

    [Fact]
    public void Groups_with_the_same_framework_but_different_framework_names_are_distinct()
        => Assert.NotEqual(new DependencyGroup(Net8, [], "NETCoreApp,Version=v8.0"), new DependencyGroup(Net8, []));

    // Выбор ближайшей совместимой группы — средствами NuGet (ТЗ §8): группа реализует IFrameworkSpecific.
    [Fact]
    public void Group_is_framework_specific_so_NuGet_GetNearest_applies()
    {
        IReadOnlyList<DependencyGroup> groups =
        [
            new DependencyGroup(Net6, []),
            new DependencyGroup(NuGetFramework.AnyFramework, []),
        ];

        var nearest = groups.GetNearest(Net8);

        Assert.Equal(Net6, nearest!.Framework);
        Assert.Equal(Net6, ((IFrameworkSpecific)groups[0]).TargetFramework);
    }

    // ---- Четыре различаемых состояния (ТЗ §9.2) ----

    [Fact]
    public void Four_states_of_dependency_groups_are_pairwise_distinct()
    {
        ApplicableDependencyGroup[] states =
        [
            new ApplicableDependencyGroup.Absent(),
            new ApplicableDependencyGroup.Empty(Net8),
            new ApplicableDependencyGroup.Unknown(MetadataUnavailableReason.NotCollected),
            new ApplicableDependencyGroup.NoDependencies(),
            new ApplicableDependencyGroup.WithDependencies(Net8, [Dependency("PackageB", "[2.0.0,)", Net8)]),
        ];

        for (var i = 0; i < states.Length; i++)
        {
            for (var j = 0; j < states.Length; j++)
            {
                Assert.Equal(i == j, states[i].Equals(states[j]));
            }
        }
    }

    [Fact]
    public void Empty_group_state_keeps_its_framework()
        => Assert.Equal(Net8, new ApplicableDependencyGroup.Empty(Net8).Framework);

    [Fact]
    public void Unknown_group_state_keeps_a_normalized_reason_and_detail()
    {
        var unknown = new ApplicableDependencyGroup.Unknown(MetadataUnavailableReason.SourceAccessDenied, "service index");

        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, unknown.Reason);
        Assert.Equal("service index", unknown.Detail);
    }

    [Fact]
    public void Unknown_group_state_rejects_an_unknown_reason()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new ApplicableDependencyGroup.Unknown((MetadataUnavailableReason)42));

    [Fact]
    public void Empty_group_state_rejects_a_null_framework()
        => Assert.Throws<ArgumentNullException>(() => new ApplicableDependencyGroup.Empty(null!));

    [Fact]
    public void WithDependencies_keeps_framework_and_dependencies_sorted_by_id()
    {
        var group = new ApplicableDependencyGroup.WithDependencies(Net8, [Dependency("Serilog", "*", Net8), Dependency("PackageB", "[2.0.0,)", Net8)]);

        Assert.Equal(Net8, group.Framework);
        Assert.Equal(["PackageB", "Serilog"], group.Dependencies.Select(static d => d.Id.Value));
    }

    // Пустая группа — отдельное состояние; группой с зависимостями она быть не может.
    [Fact]
    public void WithDependencies_rejects_an_empty_group()
        => Assert.Throws<ArgumentException>(() => new ApplicableDependencyGroup.WithDependencies(Net8, []));

    [Fact]
    public void WithDependencies_agrees_on_equality_by_framework_and_content()
    {
        var left = new ApplicableDependencyGroup.WithDependencies(Net8, [Dependency("PackageB", "[2.0.0,)", Net8)]);
        var right = new ApplicableDependencyGroup.WithDependencies(Net8, [Dependency("packageb", "[2.0.0,)", Net8)]);

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    // ---- Набор групп версии по всем TFM (ТЗ §9.1: хранятся для всех TFM, не только текущего запуска) ----

    [Fact]
    public void Known_set_keeps_one_group_per_framework_for_all_TFMs()
    {
        var set = DependencyGroupSet.FromGroups(
        [
            new DependencyGroup(Net8, [Dependency("PackageB", "[2.0.0,)", Net8)]),
            new DependencyGroup(NetStandard2, [Dependency("PackageC", "[1.0.0,)", NetStandard2)]),
            new DependencyGroup(Net6, []),
        ]);

        var known = Assert.IsType<DependencyGroupSet.Known>(set);

        Assert.Equal(
            ["net6.0", "net8.0", "netstandard2.0"],
            known.Groups.Select(static g => g.Framework.GetShortFolderName()).OrderBy(static n => n, StringComparer.Ordinal));
        Assert.Contains(known.Groups, static g => g.IsEmpty && g.Framework.Equals(Net6));
    }

    [Fact]
    public void Known_set_order_is_independent_of_input_order()
    {
        DependencyGroup[] groups =
        [
            new DependencyGroup(Net8, [Dependency("PackageB", "[2.0.0,)", Net8)]),
            new DependencyGroup(NetStandard2, [Dependency("PackageC", "[1.0.0,)", NetStandard2)]),
            new DependencyGroup(Net6, []),
        ];

        var forward = Assert.IsType<DependencyGroupSet.Known>(DependencyGroupSet.FromGroups(groups));
        var backward = Assert.IsType<DependencyGroupSet.Known>(DependencyGroupSet.FromGroups(groups.Reverse()));

        Assert.Equal(forward.Groups.Select(static g => g.Framework), backward.Groups.Select(static g => g.Framework));
        Assert.Equal(forward, backward);
        Assert.Equal(forward.GetHashCode(), backward.GetHashCode());
    }

    [Fact]
    public void Known_set_with_groups_is_not_confirmed_no_dependencies()
        => Assert.False(Assert.IsType<DependencyGroupSet.Known>(DependencyGroupSet.FromGroups([new DependencyGroup(Net8, [])])).HasNoDependencies);

    // Подтверждённое отсутствие зависимостей: метаданные известны и полны, групп нет ни для какого TFM.
    [Fact]
    public void Confirmed_no_dependencies_is_a_known_set_without_groups()
    {
        var known = Assert.IsType<DependencyGroupSet.Known>(DependencyGroupSet.NoDependencies());

        Assert.True(known.HasNoDependencies);
        Assert.Empty(known.Groups);
    }

    [Fact]
    public void Confirmed_no_dependencies_differs_from_an_empty_group_for_one_framework()
        => Assert.NotEqual(DependencyGroupSet.NoDependencies(), DependencyGroupSet.FromGroups([new DependencyGroup(Net8, [])]));

    [Fact]
    public void Known_set_rejects_two_groups_for_the_same_framework()
        => Assert.Throws<ArgumentException>(
            () => DependencyGroupSet.FromGroups([new DependencyGroup(Net8, []), new DependencyGroup(Net8, [Dependency("A", "[1.0.0,)", Net8)])]));

    // Неизвестные NuGet.Frameworks платформы все парсятся в один Unsupported; группы различаются по исходному имени TFM.
    [Fact]
    public void Two_unknown_frameworks_do_not_collapse_into_one_group()
    {
        var set = DependencyGroupSet.FromGroups(
        [
            new DependencyGroup(NuGetFramework.Parse("unknownframework1"), [], "unknownframework1"),
            new DependencyGroup(NuGetFramework.Parse("anotherunknown2"), [], "anotherunknown2"),
        ]);

        var known = Assert.IsType<DependencyGroupSet.Known>(set);

        Assert.Equal(2, known.Groups.Count);
        Assert.Equal(["anotherunknown2", "unknownframework1"], known.Groups.Select(static g => g.FrameworkName));
    }

    [Fact]
    public void Two_unknown_frameworks_with_the_same_name_case_insensitively_are_duplicates()
        => Assert.Throws<ArgumentException>(
            () => DependencyGroupSet.FromGroups(
            [
                new DependencyGroup(NuGetFramework.Parse("unknownframework1"), [], "unknownframework1"),
                new DependencyGroup(NuGetFramework.Parse("unknownframework1"), [], "UnknownFramework1"),
            ]));

    [Fact]
    public void Unknown_set_keeps_a_normalized_reason_and_detail()
    {
        var unknown = new DependencyGroupSet.Unknown(MetadataUnavailableReason.SourceAccessDenied, "service index");

        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, unknown.Reason);
        Assert.Equal("service index", unknown.Detail);
    }

    [Fact]
    public void Unknown_set_is_neither_known_without_dependencies_nor_a_known_group()
    {
        var unknown = new DependencyGroupSet.Unknown(MetadataUnavailableReason.NotCollected);

        Assert.NotEqual(unknown, DependencyGroupSet.NoDependencies());
        Assert.NotEqual(unknown, DependencyGroupSet.FromGroups([new DependencyGroup(Net8, [])]));
    }

    [Fact]
    public void Unknown_set_rejects_an_unknown_reason()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new DependencyGroupSet.Unknown((MetadataUnavailableReason)42));

    [Fact]
    public void Known_set_rejects_a_null_group()
        => Assert.Throws<ArgumentException>(() => DependencyGroupSet.FromGroups([null!]));

    // ---- Assets (ТЗ §9.1, §10.3) ----

    [Fact]
    public void Known_assets_list_folders_sorted_by_name()
    {
        var assets = PackageAssets.FromFolders(
        [
            new PackageAssetFolder(PackageAssetFolder.Ref, [Net8]),
            new PackageAssetFolder(PackageAssetFolder.Lib, [Net6, Net8]),
        ]);

        var known = Assert.IsType<PackageAssets.Known>(assets);

        Assert.Equal([PackageAssetFolder.Lib, PackageAssetFolder.Ref], known.Folders.Select(static f => f.Folder));
    }

    [Fact]
    public void LibFrameworks_lists_frameworks_of_the_lib_folder()
    {
        var assets = PackageAssets.FromFolders([new PackageAssetFolder(PackageAssetFolder.Lib, [Net6, Net8])]);

        Assert.Equal([Net6, Net8], Assert.IsType<PackageAssets.Known>(assets).LibFrameworks);
    }

    // Meta-пакет: папки lib нет — это не пустой список совместимых TFM, а «lib-ассетов нет вообще».
    [Fact]
    public void LibFrameworks_is_null_without_a_lib_folder()
    {
        var metaPackage = PackageAssets.FromFolders([]);

        Assert.Empty(Assert.IsType<PackageAssets.Known>(metaPackage).Folders);
        Assert.Null(Assert.IsType<PackageAssets.Known>(metaPackage).LibFrameworks);
    }

    [Fact]
    public void A_folder_without_frameworks_is_not_the_same_as_no_folder()
        => Assert.Empty(Assert.IsType<PackageAssets.Known>(PackageAssets.FromFolders([new PackageAssetFolder(PackageAssetFolder.Lib, [])])).LibFrameworks!);

    [Fact]
    public void Unknown_assets_keep_a_normalized_reason_and_detail()
    {
        var unknown = new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected, "NotDownloaded");

        Assert.Equal(MetadataUnavailableReason.NotCollected, unknown.Reason);
        Assert.Equal("NotDownloaded", unknown.Detail);
    }

    [Fact]
    public void Unknown_assets_are_not_known_assets()
        => Assert.NotEqual<PackageAssets>(new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), PackageAssets.FromFolders([]));

    [Fact]
    public void Assets_reject_duplicate_folders()
        => Assert.Throws<ArgumentException>(
            () => PackageAssets.FromFolders(
            [
                new PackageAssetFolder(PackageAssetFolder.Lib, [Net8]),
                new PackageAssetFolder(PackageAssetFolder.Lib, [Net6]),
            ]));

    [Fact]
    public void Asset_folder_rejects_a_blank_name()
        => Assert.Throws<ArgumentException>(() => new PackageAssetFolder(" ", [Net8]));

    [Fact]
    public void Asset_folder_rejects_a_null_framework()
        => Assert.Throws<ArgumentException>(() => new PackageAssetFolder(PackageAssetFolder.Lib, [null!]));

    [Fact]
    public void Unknown_assets_reject_an_unknown_reason()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new PackageAssets.Unknown((MetadataUnavailableReason)42));

    [Fact]
    public void Asset_folder_deduplicates_frameworks()
        => Assert.Equal([Net8], new PackageAssetFolder(PackageAssetFolder.Lib, [Net8, Net8]).Frameworks);

    // ---- Метаданные версии ----

    [Fact]
    public void Version_metadata_bind_identity_groups_and_assets()
    {
        var identity = Identity();
        var groups = DependencyGroupSet.FromGroups([new DependencyGroup(Net8, [])]);
        var assets = new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected, "NotDownloaded");

        var metadata = new PackageVersionMetadata(identity, groups, assets);

        Assert.Equal((identity, groups, assets), (metadata.Identity, metadata.DependencyGroups, metadata.Assets));
    }

    [Fact]
    public void Listed_status_names_are_exact()
        => Assert.Equal(["Listed", "Unlisted", "Unknown"], Enum.GetNames<ListedStatus>());

    [Fact]
    public void Version_metadata_reject_null_arguments()
    {
        var identity = Identity();
        var noDependencies = DependencyGroupSet.NoDependencies();
        var noAssets = PackageAssets.FromFolders([]);

        Assert.Throws<ArgumentNullException>(() => new PackageVersionMetadata(null!, noDependencies, noAssets));
        Assert.Throws<ArgumentNullException>(() => new PackageVersionMetadata(identity, null!, noAssets));
        Assert.Throws<ArgumentNullException>(() => new PackageVersionMetadata(identity, noDependencies, null!));
    }

    [Fact]
    public void Version_metadata_reject_an_unknown_listed_status()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new PackageVersionMetadata(Identity(), DependencyGroupSet.NoDependencies(), PackageAssets.FromFolders([]), (ListedStatus)42));
}
