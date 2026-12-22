using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Выбор dependency group (задача 2, п. 3; ТЗ §9.2, §10.3, §13 T15): единственная ближайшая совместимая группа по
/// правилам NuGet, fallback .NET Framework, catch-all группы и четыре различаемых состояния групп — проверяемые
/// по зависимостям, попадающим в граф, и по диагностике.
/// </summary>
/// <remarks>
/// <para>Ожидания выведены из ТЗ, а не из реализации: «жёстко учитывать реальные framework-группы зависимостей и правила
/// выбора ближайшей совместимой группы; не сопоставлять major пакета с major .NET; не применять одновременно все
/// dependency groups одной версии» (§10.3); «отдельно различать отсутствие dependency group, пустую группу, неизвестные
/// метаданные и подтверждённое отсутствие зависимостей» (§9.2).</para>
/// <para>Правило fallback (.NET и .NET Standard ≥ 2.0: среди групп .NET Framework не выше 4.8.1 — наибольшая не выше
/// 4.6.1, иначе наименьшая из остальных) — решение автора, сверенное с пробами restore (план, D4); здесь оно проверяется
/// по плану, а факты NuGet.Frameworks, из-за которых fallback — явная функция, закреплены
/// <see cref="FrameworkSelectionTests"/>.</para>
/// </remarks>
public sealed class DependencyGroupTests
{
    private const string T15Fixture = ResolverFixtureScenarios.T15Fixture;
    private const string AbsentGroupFixture = ResolverFixtureScenarios.AbsentGroupFixture;
    private const string CatchAllFixture = ResolverFixtureScenarios.CatchAllFixture;

    private static readonly NuGetFramework Target = ResolutionTestHelpers.Net8;

    // ---- T15: разные группы net6.0, net8.0, net10.0 — для каждого запуска выбирается своя группа (ТЗ §13) ----

    [Theory]
    [InlineData("net6.0", "X6")]
    [InlineData("net8.0", "X8")]
    [InlineData("net10.0", "X10")]
    public void T15_For_each_target_framework_only_the_own_group_dependencies_enter_the_graph(string target, string ownDependency)
    {
        // В P четыре группы — по одной на каждую зависимость. В графе ровно зависимость группы целевого TFM:
        // ни остальные группы, ни netstandard2.0 одновременно с ней не применяются.
        var result = ResolveAt(Load(T15Fixture), ("P", "1.0.0"), target);

        Assert.Equal([("P", "1.0.0"), (ownDependency, "1.0.0")], Assignments(result));
    }

    [Theory]
    [InlineData("net6.0", "net6.0")]
    [InlineData("net8.0", "net8.0")]
    [InlineData("net10.0", "net10.0")]
    public void T15_The_applied_group_is_the_nearest_compatible_one_reported_with_its_framework(string target, string framework)
    {
        var result = ResolveAt(Load(T15Fixture), ("P", "1.0.0"), target);

        Assert.Equal((GroupOrigin.Nearest, framework), GroupOf(result, "P"));
    }

    [Theory]
    [InlineData("net6.0")]
    [InlineData("net8.0")]
    [InlineData("net10.0")]
    public void T15_The_netstandard_group_is_not_applied_alongside_the_own_group(string target)
    {
        var snapshot = Load(T15Fixture);

        var result = ResolveAt(snapshot, ("P", "1.0.0"), target);

        Assert.Equal(1, result.ApplicableGroups.Count(static applied => applied.Id.Value == "P"));
        Assert.False(snapshot.Calls.WasRequested(Id("XS")));
    }

    [Theory]
    [InlineData("net6.0")]
    [InlineData("net8.0")]
    [InlineData("net10.0")]
    public void T15_The_any_group_is_applied_when_no_specific_group_is_compatible(string target)
    {
        // У L группы any → XL и net472 → YL: для .NET совместимой конкретной группы нет — применяется any.
        var result = ResolveAt(Load(T15Fixture), ("L", "1.0.0"), target);

        Assert.Equal([("L", "1.0.0"), ("XL", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, "any"), GroupOf(result, "L"));
    }

    [Theory]
    [InlineData("net6.0")]
    [InlineData("net8.0")]
    [InlineData("net10.0")]
    public void T15_Resolution_is_valid_for_each_target_framework(string target)
    {
        var result = ResolveAt(Load(T15Fixture), [("P", "1.0.0"), ("L", "1.0.0")], target);

        Assert.IsType<ResolutionOutcome.Converged>(result.Outcome);
        Assert.Empty(result.Violations);
    }

    // Major пакета никуда не сопоставляется: группа выбирается по целевому TFM, а не по номеру версии пакета.

    [Theory]
    [InlineData("10.0.0", "net8.0", "netstandard2.0")]
    [InlineData("8.0.0", "net10.0", "netstandard2.0")]
    [InlineData("6.0.0", "net8.0", "netstandard2.0")]
    public void Package_major_is_never_mapped_to_the_dotnet_major(string packageVersion, string target, string group)
    {
        // Пакет «10.0.0» с единственной группой netstandard2.0 для net8.0 работает через неё — а не через несуществующую
        // группу net10.0; пакет «8.0.0» для net10.0 и «6.0.0» для net8.0 — так же.
        var result = Resolve(
            new SnapshotBuilder(target)
                .Package("N", p => p.Version(packageVersion, v => v.Group(group).DependsOn("Z", "[1.0.0,)")))
                .Package("Z", p => p.Version("1.0.0"))
                .Build(),
            TestRequirements.Roots(("N", "*")).Build(targetFramework: target),
            Fixed.Roots(("N", packageVersion)),
            targetFramework: target);

        Assert.Equal([("N", packageVersion), ("Z", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, group), GroupOf(result, "N"));
    }

    [Fact]
    public void Group_of_a_higher_dotnet_major_is_not_applied_to_a_lower_target()
    {
        // Пакет 6.0.0 с группой только net8.0 для net6.0: совместимой группы нет, fallback-группы нет — зависимости
        // версии не применяются (так делает NuGet), а не «применить net8.0, ведь пакет — 6.x».
        var result = Resolve(
            new SnapshotBuilder("net6.0")
                .Package("N", p => p.Version("6.0.0", v => v.Group("net8.0").DependsOn("Z", "[1.0.0,)")))
                .Package("Z", p => p.Version("1.0.0"))
                .Build(),
            TestRequirements.Roots(("N", "*")).Build(targetFramework: "net6.0"),
            Fixed.Roots(("N", "6.0.0")),
            targetFramework: "net6.0");

        Assert.Equal([("N", "6.0.0")], Assignments(result));
        Assert.Equal(GroupOrigin.None, SelectionOf(result, "N").Origin);
        Assert.Equal(DiagnosticCode.DependencyGroupMissing, Assert.Single(result.Diagnostics).Code);
    }

    // ---- Ближайшая совместимая группа по правилам NuGet: та же платформа, иначе ближайшая снизу, иначе стандарт ----

    // L: netstandard2.0 → X, net8.0 → Y. Для net8.0 ближе net8.0; для net6.0 net8.0 несовместима — netstandard2.0;
    // для net10.0 обе совместимы и net8.0 ближе.
    [Theory]
    [InlineData("net8.0", "Y", "net8.0")]
    [InlineData("net6.0", "X", "netstandard2.0")]
    [InlineData("net10.0", "Y", "net8.0")]
    public void Nearest_compatible_group_is_selected_by_the_target_framework(string target, string dependency, string group)
    {
        var result = ResolveAt(TwoGroups(target).Build(), ("L", "1.0.0"), target);

        Assert.Equal([("L", "1.0.0"), (dependency, "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, group), GroupOf(result, "L"));
    }

    [Fact]
    public void Two_groups_never_apply_together_even_when_both_are_compatible()
    {
        // Для net8.0 совместимы и netstandard2.0, и net8.0: применяется одна — ближайшая.
        var result = ResolveAt(TwoGroups("net8.0").Build(), ("L", "1.0.0"), "net8.0");

        Assert.Equal([("L", "1.0.0"), ("Y", "1.0.0")], Assignments(result));
        Assert.DoesNotContain(result.ActiveConstraints, static constraint => constraint.TargetId.Equals(PackageId.Create("X")));
    }

    // ---- Fallback .NET Framework: совместимой группы нет (фикстура absent-group-fallback.json; D3, D4) ----

    [Fact]
    public void FrameworkFallback_absent_group_uses_the_NuGet_framework_fallback()
    {
        var result = Resolve(
            Load(AbsentGroupFixture),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        // Группы net45 → Q и net40 → W: fallback берёт наибольшую не выше 4.6.1 — net45.
        Assert.Equal([("Q", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.FrameworkFallback, "net45"), GroupOf(result, "R"));
    }

    [Fact]
    public void FrameworkFallback_group_is_a_warning_that_no_group_matches_the_target()
    {
        var result = Resolve(
            Load(AbsentGroupFixture),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticSeverity.Warning, DiagnosticCode.DependencyGroupMissing, "R"), (diagnostic.Severity, diagnostic.Code, diagnostic.Package!.Value));
        Assert.Equal(("1.0.0", FixtureDefaults.NuGetOrg, "net8.0"), (diagnostic.Version!.Version.ToString(), diagnostic.Version.Source.Name, diagnostic.TargetFramework!.GetShortFolderName()));
        Assert.Contains("net45", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameworkFallback_group_keeps_the_graph_valid()
    {
        var result = Resolve(
            Load(AbsentGroupFixture),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.IsType<ResolutionOutcome.Converged>(result.Outcome);
        Assert.Empty(result.Violations);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void Fallback_rule_is_applied_consistently_across_the_fallback_set()
    {
        // S (net472 → Q, net45 → W) → группа net45 → W; W1 (net462 → Q, net472 → Q2) → net462 → Q;
        // W2 (net472 → Q, net48 → Q2) → net472 → Q. Q2 не входит ни в один граф.
        var result = Resolve(
            Load(AbsentGroupFixture),
            TestRequirements.Roots(("S", "*"), ("W1", "*"), ("W2", "*")).Build(),
            Fixed.Roots(("S", "1.0.0"), ("W1", "1.0.0"), ("W2", "1.0.0")));

        Assert.Equal([("Q", "1.0.0"), ("S", "1.0.0"), ("W", "1.0.0"), ("W1", "1.0.0"), ("W2", "1.0.0")], Assignments(result));
        Assert.Equal(
            [("S", "net45"), ("W1", "net462"), ("W2", "net472")],
            result.ApplicableGroups
                .Where(static applied => applied.Id.Value is "S" or "W1" or "W2")
                .Select(static applied => (applied.Id.Value, FrameworkOf(applied)))
                .ToArray());
        Assert.Equal(
            [GroupOrigin.FrameworkFallback],
            result.ApplicableGroups.Where(static applied => applied.Id.Value is "S" or "W1" or "W2").Select(static applied => applied.Selection.Origin).Distinct().ToArray());
        Assert.Empty(result.Violations);
    }

    [Theory]
    [InlineData("net462,net472", "net462")]
    [InlineData("net472,net48", "net472")]
    [InlineData("net472,net45", "net45")]
    [InlineData("net461,net462,net472", "net461")]
    [InlineData("net482", null)]
    [InlineData("net481,net45", "net45")]
    [InlineData("net45,net48,net472", "net45")]
    [InlineData("net45,net40", "net45")]
    public void Fallback_takes_greatest_up_to_461_otherwise_least_above(string groups, string? expected)
    {
        var selection = ApplicableGroupSelector.Select(WithGroups(groups.Split(',')), Target);

        if (expected is null)
        {
            Assert.Equal((GroupOrigin.None, true), (selection.Origin, selection.Group is ApplicableDependencyGroup.Absent));
        }
        else
        {
            Assert.Equal((GroupOrigin.FrameworkFallback, expected), (selection.Origin, FrameworkOf(selection.Group)));
        }
    }

    [Theory]
    [InlineData("netstandard1.6")]
    [InlineData("netcoreapp1.0")]
    public void Fallback_is_not_applied_for_target_version_below_2(string target)
    {
        var selection = ApplicableGroupSelector.Select(WithGroups(["net461", "net472"]), NuGetFramework.Parse(target));

        Assert.False(FrameworkFallback.AppliesTo(NuGetFramework.Parse(target)));
        Assert.Equal((GroupOrigin.None, true), (selection.Origin, selection.Group is ApplicableDependencyGroup.Absent));
    }

    [Fact]
    public void Fallback_is_applied_for_netcoreapp_2_1()
    {
        var result = ResolveAt(
            new SnapshotBuilder("netcoreapp2.1")
                .Package("L", p => p.Version("1.0.0", v => v.Group("net472").DependsOn("D", "[1.0.0,)")))
                .Package("D", p => p.Version("1.0.0"))
                .Build(),
            ("L", "1.0.0"),
            "netcoreapp2.1");

        Assert.Equal([("D", "1.0.0"), ("L", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.FrameworkFallback, "net472"), GroupOf(result, "L"));
    }

    [Theory]
    [InlineData("netstandard2.0")]
    [InlineData("netcoreapp2.1")]
    [InlineData("net10.0")]
    public void Fallback_is_applied_from_version_2_on(string target)
    {
        var selection = ApplicableGroupSelector.Select(WithGroups(["net461", "net472"]), NuGetFramework.Parse(target));

        Assert.True(FrameworkFallback.AppliesTo(NuGetFramework.Parse(target)));
        Assert.Equal((GroupOrigin.FrameworkFallback, "net461"), (selection.Origin, FrameworkOf(selection.Group)));
    }

    [Theory]
    [InlineData("net461")]
    [InlineData("net472")]
    public void Fallback_group_is_followed_by_the_resolver_and_its_origin_is_reported(string group)
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("L", "[1.0.0,)")))
                .Package("L", p => p.Version("1.0.0", v => v.Group(group).DependsOn("D", "[1.0.0,)")))
                .Package("D", p => p.Version("1.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("D", "1.0.0"), ("L", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.FrameworkFallback, group), GroupOf(result, "L"));
        Assert.Empty(result.Violations);
    }

    // Наличие fallback-группы не спасает несовместимые assets: D3 — «assets Incompatible → исключена».
    [Fact]
    public void Fallback_group_does_not_rescue_incompatible_assets()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("L", "[1.0.0,)")))
                .Package("L", p => p.Version("1.0.0", v => v.Lib("net472").Group("net45").DependsOn("Q", "[1.0.0,)")))
                .Package("Q", p => p.Version("1.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("R", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyTargetMissing, DiagnosticCode.FrameworkIncompatible), (violation.Kind, violation.Diagnostic!.Code));
    }

    // Пустая группа catch-all (без targetFramework и без зависимостей) — то же состояние Empty, что и пустая «net8.0».
    [Fact]
    public void Catch_all_group_without_dependencies_is_empty_not_absent()
    {
        var selection = ApplicableGroupSelector.Select(MetadataOf("E", new SnapshotBuilder("net8.0").Package("E", p => p.Version("1.0.0", v => v.EmptyGroup(""))).Build()), Target);

        Assert.Equal((GroupOrigin.Nearest, true, "any"), (selection.Origin, selection.Group is ApplicableDependencyGroup.Empty, selection.Group is ApplicableDependencyGroup.Empty empty ? empty.Framework.GetShortFolderName() : null));
    }

    // Для целевого .NET Framework fallback не действует: группа выше целевого TFM не применяется, совместимые ниже
    // выбирает GetNearest.
    [Fact]
    public void Absent_group_for_NetFramework_target_above_target_applies_no_dependencies()
    {
        var result = ResolveAt(Load(AbsentGroupFixture), ("V", "1.0.0"), "net472");

        Assert.Equal([("V", "1.0.0")], Assignments(result));
        Assert.Equal(GroupOrigin.None, SelectionOf(result, "V").Origin);
    }

    [Fact]
    public void NetFramework_target_takes_the_nearest_compatible_group_below_itself()
    {
        // N: net45 → Q, net461 → Q2; целевой net472: ближе net461.
        var result = ResolveAt(Load(AbsentGroupFixture), ("N", "1.0.0"), "net472");

        Assert.Equal([("N", "1.0.0"), ("Q2", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, "net461"), GroupOf(result, "N"));
    }

    // Группы за пределами fallback-набора (выше 4.8.1) и иных платформ fallback не дают: зависимости версии не применяются.
    [Fact]
    public void Absent_group_without_fallback_applies_no_dependencies()
    {
        // T: net482 → Q (выше 4.8.1); U: sl5 → Q (иная платформа).
        var result = Resolve(
            Load(AbsentGroupFixture),
            TestRequirements.Roots(("T", "*"), ("U", "*")).Build(),
            Fixed.Roots(("T", "1.0.0"), ("U", "1.0.0")));

        Assert.Equal([("T", "1.0.0"), ("U", "1.0.0")], Assignments(result));
        Assert.Equal([(GroupOrigin.None, "T"), (GroupOrigin.None, "U")], result.ApplicableGroups.Select(static applied => (applied.Selection.Origin, applied.Id.Value)).ToArray());
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Absent_group_without_fallback_is_a_warning_for_each_version()
    {
        var result = Resolve(
            Load(AbsentGroupFixture),
            TestRequirements.Roots(("T", "*"), ("U", "*")).Build(),
            Fixed.Roots(("T", "1.0.0"), ("U", "1.0.0")));

        Assert.Equal(
            ["T", "U"],
            result.Diagnostics.Where(static diagnostic => diagnostic.Code == DiagnosticCode.DependencyGroupMissing).Select(static diagnostic => diagnostic.Package!.Value).Order(StringComparer.Ordinal).ToArray());
        Assert.All(result.Diagnostics, static diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
    }

    // ---- Catch-all группы: «any», agnostic и группа без targetFramework (фикстура catch-all-any-group.json; D7) ----

    [Fact]
    public void Any_group_is_applied_when_no_compatible_group_exists()
    {
        // Specific: any → X и net472 → Y; для net8.0 группа net472 несовместима — применяется any.
        var result = ResolveAt(Load(CatchAllFixture), ("Specific", "1.0.0"), "net8.0");

        Assert.Equal([("Specific", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, "any"), GroupOf(result, "Specific"));
    }

    [Fact]
    public void Catch_all_fixture_reads_the_untargeted_group_as_AnyFramework()
    {
        var repository = RepositoryFixtures.Load(CatchAllFixture);
        var plain = Assert.IsType<PackageVersionMetadataState.Found>(repository.Snapshot.GetVersionMetadata(new SourcedPackageIdentity(repository.Snapshot.Sources[0], PackageId.Create("Plain"), PackageVersion.Parse("1.0.0")))).Metadata;

        var group = Assert.IsType<DependencyGroupSet.Known>(plain.DependencyGroups).Groups.Single();
        Assert.Equal(NuGetFramework.AnyFramework, group.Framework);
        Assert.Equal("X", Assert.Single(group.Dependencies).Id.Value);
    }

    [Fact]
    public void Any_group_yields_to_a_compatible_specific_group()
    {
        // Preferred: any → X и netstandard2.0 → Z; для net8.0 совместимая конкретная группа есть — any не применяется.
        var result = ResolveAt(Load(CatchAllFixture), ("Preferred", "1.0.0"), "net8.0");

        Assert.Equal([("Preferred", "1.0.0"), ("Z", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, "netstandard2.0"), GroupOf(result, "Preferred"));
    }

    [Theory]
    [InlineData("net6.0")]
    [InlineData("net8.0")]
    [InlineData("net10.0")]
    public void Catch_all_group_without_targetFramework_applies_to_any_target(string target)
    {
        // Реальный catch-all: <group> без атрибута targetFramework.
        var result = ResolveAt(Load(CatchAllFixture), ("Plain", "1.0.0"), target);

        Assert.Equal([("Plain", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, "any"), GroupOf(result, "Plain"));
    }

    [Fact]
    public void Catch_all_group_alone_is_not_a_missing_group()
    {
        var result = ResolveAt(Load(CatchAllFixture), ("Plain", "1.0.0"), "net8.0");

        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.DependencyGroupMissing);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Agnostic_group_is_applied_when_no_compatible_group_exists()
    {
        // Neutral: agnostic → X и net472 → Y.
        var result = ResolveAt(Load(CatchAllFixture), ("Neutral", "1.0.0"), "net8.0");

        Assert.Equal([("Neutral", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, "agnostic"), GroupOf(result, "Neutral"));
    }

    [Fact]
    public void Any_group_yields_to_the_exact_group_for_a_NetFramework_target()
    {
        var result = ResolveAt(
            new SnapshotBuilder("net472")
                .Package("L", p => p.Version("1.0.0", v => v.Group("any").DependsOn("X", "[1.0.0,)").Group("net472").DependsOn("Y", "[1.0.0,)")))
                .Package("X", p => p.Version("1.0.0"))
                .Package("Y", p => p.Version("1.0.0"))
                .Build(),
            ("L", "1.0.0"),
            "net472");

        Assert.Equal([("L", "1.0.0"), ("Y", "1.0.0")], Assignments(result));
        Assert.Equal((GroupOrigin.Nearest, "net472"), GroupOf(result, "L"));
    }

    [Fact]
    public void Unsupported_groups_are_never_selected()
    {
        // Неизвестная NuGet платформа несовместима ни с одним целевым TFM — ни как ближайшая, ни как fallback.
        var known = ApplicableGroupSelector.Select(WithGroups(["someunknownplatform", "net8.0"]), Target);
        var unsupportedOnly = ApplicableGroupSelector.Select(WithGroups(["someunknownplatform"]), Target);
        var besideFallback = ApplicableGroupSelector.Select(WithGroups(["someunknownplatform", "net472"]), Target);

        Assert.Equal("net8.0", FrameworkOf(known.Group));
        Assert.True(unsupportedOnly.Group is ApplicableDependencyGroup.Absent);
        Assert.Equal((GroupOrigin.FrameworkFallback, "net472"), (besideFallback.Origin, FrameworkOf(besideFallback.Group)));
    }

    // ---- Четыре различаемых состояния групп (ТЗ §9.2, задача 2 п. 3) ----

    [Fact]
    public void Empty_group_gives_ApplicableDependencyGroup_Empty()
    {
        var selection = ApplicableGroupSelector.Select(MetadataOf("E", new SnapshotBuilder("net8.0").Package("E", p => p.Version("1.0.0", v => v.EmptyGroup("net8.0"))).Build()), Target);

        Assert.Equal((GroupOrigin.Nearest, "net8.0", 0), (selection.Origin, Assert.IsType<ApplicableDependencyGroup.Empty>(selection.Group).Framework.GetShortFolderName(), DependenciesOf(selection).Count));
    }

    [Fact]
    public void Empty_group_wins_over_a_fallback_group_with_dependencies()
    {
        // Версия явно заявляет «для net8.0 зависимостей нет»; группа net472 с зависимостью — не её дело.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("E", p => p.Version("1.0.0", v => v.EmptyGroup("net8.0").Group("net472").DependsOn("Q", "[1.0.0,)")))
                .Package("Q", p => p.Version("1.0.0"))
                .Build(),
            TestRequirements.Roots(("E", "*")).Build(),
            Fixed.Roots(("E", "1.0.0")));

        Assert.Equal([("E", "1.0.0")], Assignments(result));
        Assert.IsType<ApplicableDependencyGroup.Empty>(SelectionOf(result, "E").Group);
        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.DependencyGroupMissing);
    }

    [Fact]
    public void NoDependencies_gives_ApplicableDependencyGroup_NoDependencies()
    {
        // Метаданные известны и полны, групп нет ни для какого TFM.
        var result = Resolve(
            new SnapshotBuilder("net8.0").Package("N", p => p.Version("1.0.0", v => v.NoGroups())).Build(),
            TestRequirements.Roots(("N", "*")).Build(),
            Fixed.Roots(("N", "1.0.0")));

        Assert.Equal([("N", "1.0.0")], Assignments(result));
        var selection = SelectionOf(result, "N");
        Assert.Equal((GroupOrigin.Nearest, true), (selection.Origin, selection.Group is ApplicableDependencyGroup.NoDependencies));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void NoDependencies_is_the_state_of_a_version_without_any_group_in_the_feed()
    {
        // Версия, у которой в feed нет ни одной группы, и версия с явным подтверждением — одно состояние.
        var selection = ApplicableGroupSelector.Select(MetadataOf(new SnapshotBuilder("net8.0").Package("N", p => p.Version("1.0.0")).Build()), Target);

        Assert.True(selection.Group is ApplicableDependencyGroup.NoDependencies);
    }

    [Fact]
    public void Unknown_groups_give_ApplicableDependencyGroup_Unknown_with_the_reason()
    {
        var selection = ApplicableGroupSelector.Select(
            MetadataOf("U", new SnapshotBuilder("net8.0").Package("U", p => p.Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.Corrupted, "schema"))).Build()),
            Target);

        Assert.Equal((GroupOrigin.Nearest, MetadataUnavailableReason.Corrupted, "schema"), (selection.Origin, Assert.IsType<ApplicableDependencyGroup.Unknown>(selection.Group).Reason, ((ApplicableDependencyGroup.Unknown)selection.Group).Detail));
    }

    [Fact]
    public void Unknown_groups_leave_the_node_unresolved_with_MetadataMissing()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("L", "[1.0.0,)")))
                .Package("L", p => p.Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected)))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        // Неизвестные группы — не «нет зависимостей»: версия не пригодна, пакет не разрешён, причина — неполнота.
        Assert.Equal([("R", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((GraphRule.OneVersionPerReachablePackage, ViolationKind.DependencyTargetMissing, "L"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Equal(DiagnosticCode.MetadataMissing, violation.Diagnostic!.Code);
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_groups_are_reported_as_blocking_incompleteness()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("L", "[1.0.0,)")))
                .Package("L", p => p.Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected)))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.DependencyGroupsUnknown, DiagnosticCode.MetadataMissing, "L", "1.0.0"), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));
        Assert.True(gap.BlocksProof);
    }

    [Fact]
    public void Unknown_groups_of_a_lower_version_do_not_hide_a_known_higher_one()
    {
        // R → L ≥ 1.0.0; L 1.0.0 — группы неизвестны, L 2.0.0 — известны: выбирается 2.0.0, а неизвестность 1.0.0 — неполнота.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("L", "[1.0.0,)")))
                .Package("L", p => p
                    .Version("1.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected))
                    .Version("2.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("L", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.DependencyGroupsUnknown, "1.0.0"), (gap.Kind, gap.Diagnostic.Version!.Version.ToString()));
    }

    // ---- Наличие подходящей группы не доказывает совместимость assets; отсутствие lib-assets само по себе не брак (ТЗ §10.3) ----

    [Fact]
    public void Meta_package_without_assets_is_selectable_with_info_diagnostic()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("M", "[1.0.0,)")))
                .Package("M", p => p.Version("1.0.0", v => v.NoAssets().DependsOn("D", "[1.0.0,)")))
                .Package("D", p => p.Version("1.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("D", "1.0.0"), ("M", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        Assert.Empty(result.Incompleteness);
        var info = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticSeverity.Info, DiagnosticCode.CompatibilityUnverified, "M", "1.0.0"), (info.Severity, info.Code, info.Package!.Value, info.Version!.Version.ToString()));
    }

    // ---- Детерминизм: порядок объявления групп и зависимостей не влияет на граф ----

    [Fact]
    public void Dependencies_order_and_groups_order_do_not_change_the_graph()
    {
        SnapshotBuilder Repository(bool reverse) =>
            new SnapshotBuilder("net6.0")
                .Package("P", p => p.Version("1.0.0", v =>
                {
                    var groups = new[] { ("net6.0", "X6"), ("net8.0", "X8"), ("net10.0", "X10"), ("netstandard2.0", "XS") };
                    foreach (var (framework, dependency) in reverse ? groups.Reverse().ToArray() : groups)
                    {
                        v.Group(framework).DependsOn(dependency, "[1.0.0,)").DependsOn("Common", "[1.0.0,)");
                    }

                    if (reverse)
                    {
                        v.Group("net6.0").DependsOn("Zeta", "[1.0.0,)").DependsOn("Alpha", "[1.0.0,)");
                    }
                    else
                    {
                        v.Group("net6.0").DependsOn("Alpha", "[1.0.0,)").DependsOn("Zeta", "[1.0.0,)");
                    }
                }))
                .Package("X6", p => p.Version("1.0.0"))
                .Package("X8", p => p.Version("1.0.0"))
                .Package("X10", p => p.Version("1.0.0"))
                .Package("XS", p => p.Version("1.0.0"))
                .Package("Common", p => p.Version("1.0.0"))
                .Package("Alpha", p => p.Version("1.0.0"))
                .Package("Zeta", p => p.Version("1.0.0"));

        var forward = ResolveAt(Repository(false).Build(), ("P", "1.0.0"), "net6.0");
        var reversed = ResolveAt(Repository(true).Build(), ("P", "1.0.0"), "net6.0");

        Assert.Equal(forward, reversed);
        Assert.Equal([("Alpha", "1.0.0"), ("Common", "1.0.0"), ("P", "1.0.0"), ("X6", "1.0.0"), ("Zeta", "1.0.0")], Assignments(forward));
    }

    // ---- Контракт аргументов селектора ----

    [Fact]
    public void Selector_rejects_invalid_arguments()
    {
        var metadata = MetadataOf(new SnapshotBuilder("net8.0").Package("N", p => p.Version("1.0.0")).Build());

        Assert.Throws<ArgumentNullException>(() => ApplicableGroupSelector.Select(null!, Target));
        Assert.Throws<ArgumentNullException>(() => ApplicableGroupSelector.Select(metadata, null!));
        Assert.Throws<ArgumentNullException>(() => FrameworkFallback.Select(null!, [Target]));
        Assert.Throws<ArgumentNullException>(() => FrameworkFallback.Select(Target, null!));
        Assert.Throws<ArgumentNullException>(() => FrameworkFallback.AppliesTo(null!));
    }

    [Fact]
    public void Fallback_set_is_the_one_NuGet_configures_implicitly()
    {
        Assert.Equal(
            ["net461", "net462", "net47", "net471", "net472", "net48", "net481"],
            FrameworkFallback.FallbackFrameworks.Select(static framework => framework.GetShortFolderName()).ToArray());
        Assert.Equal("net461", FrameworkFallback.Anchor.GetShortFolderName());
    }

    // ---- Помощники ----

    private static InMemorySnapshot Load(string fileName) => RepositoryFixtures.Load(fileName).Snapshot;

    /// <summary>L: netstandard2.0 → X, net8.0 → Y; assets — lib под целевой TFM <paramref name="libFramework"/>.</summary>
    private static SnapshotBuilder TwoGroups(string libFramework) =>
        new SnapshotBuilder(libFramework)
            .Package("L", p => p.Version("1.0.0", v => v
                .Group("netstandard2.0").DependsOn("X", "[1.0.0,)")
                .Group("net8.0").DependsOn("Y", "[1.0.0,)")))
            .Package("X", p => p.Version("1.0.0"))
            .Package("Y", p => p.Version("1.0.0"));

    private static ResolutionResult ResolveAt(InMemorySnapshot snapshot, (string Id, string Version) root, string targetFramework = "net8.0") =>
        ResolveAt(snapshot, [root], targetFramework);

    private static ResolutionResult ResolveAt(InMemorySnapshot snapshot, (string Id, string Version)[] roots, string targetFramework) =>
        Resolver(snapshot, targetFramework: targetFramework).Resolve(
            TestRequirements.Roots([.. roots.Select(static root => (root.Id, "*"))]).Build(targetFramework: targetFramework),
            Fixed.Roots(roots));

    /// <summary>Метаданные версии L 1.0.0 с группами «framework → D ≥ 1.0.0» и совместимыми assets.</summary>
    private static PackageVersionMetadata WithGroups(string[] frameworks)
    {
        IReadOnlyList<DependencyGroup> groups = [.. frameworks.Select(name => new DependencyGroup(
            TargetFrameworks.ParseFromFeed(name),
            [new PackageDependency(PackageId.Create("D"), PackageVersionRange.Parse("[1.0.0,)"), TargetFrameworks.ParseFromFeed(name))],
            frameworkName: name))];
        return new PackageVersionMetadata(
            new SourcedPackageIdentity(new PackageSource(FixtureDefaults.NuGetOrg, FixtureDefaults.NuGetOrgUrl), PackageId.Create("L"), PackageVersion.Parse("1.0.0")),
            DependencyGroupSet.FromGroups(groups),
            PackageAssets.FromFolders([new PackageAssetFolder(PackageAssetFolder.Lib, [NuGetFramework.Parse("net8.0")])]));
    }

    private static PackageVersionMetadata MetadataOf(InMemorySnapshot snapshot) =>
        Assert.IsType<PackageVersionMetadataState.Found>(
            snapshot.GetVersionMetadata(new SourcedPackageIdentity(snapshot.Sources[0], PackageId.Create("N"), PackageVersion.Parse("1.0.0")))).Metadata;

    private static PackageVersionMetadata MetadataOf(string id, InMemorySnapshot snapshot, string version = "1.0.0") =>
        Assert.IsType<PackageVersionMetadataState.Found>(
            snapshot.GetVersionMetadata(new SourcedPackageIdentity(snapshot.Sources[0], PackageId.Create(id), PackageVersion.Parse(version)))).Metadata;

    /// <summary>Какая группа применена к узлу и откуда она: «способ получения, TFM группы».</summary>
    private static (GroupOrigin Origin, string Framework) GroupOf(ResolutionResult result, string id)
    {
        var selection = SelectionOf(result, id);
        return (selection.Origin, FrameworkOf(selection.Group));
    }

    private static GroupSelection SelectionOf(ResolutionResult result, string id) =>
        Assert.Single(result.ApplicableGroups, applied => applied.Id.Value.Equals(id, StringComparison.OrdinalIgnoreCase)).Selection;

    private static string FrameworkOf(ApplicableDependencyGroup group) => group switch
    {
        ApplicableDependencyGroup.WithDependencies withDependencies => withDependencies.Framework.GetShortFolderName(),
        ApplicableDependencyGroup.Empty empty => empty.Framework.GetShortFolderName(),
        _ => throw new InvalidOperationException($"У группы вида {group.GetType().Name} нет TFM."),
    };

    private static string FrameworkOf(AppliedGroup applied) => FrameworkOf(applied.Selection.Group);

    private static IReadOnlyList<PackageDependency> DependenciesOf(GroupSelection selection) =>
        selection.Group is ApplicableDependencyGroup.WithDependencies withDependencies ? withDependencies.Dependencies : [];

    private static ResolutionResult Resolve(
        InMemorySnapshot snapshot,
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> roots,
        IReadOnlyDictionary<PackageId, PackageVersion>? pins = null,
        string targetFramework = "net8.0") =>
        Resolver(snapshot, targetFramework: targetFramework).Resolve(requirements, roots, pins);
}
