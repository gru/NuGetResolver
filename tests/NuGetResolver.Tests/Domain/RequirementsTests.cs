using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Требования запуска (ТЗ §4.1, §3, §6.3): значения по умолчанию, происхождение диапазонов по секциям
/// <c>packages</c> / <c>constraints</c>, один ID в обеих секциях — один root с двумя диапазонами (T03),
/// диагностика явно запрошенных prerelease-версий (T16).
/// </summary>
public sealed class RequirementsTests
{
    private static readonly NuGetFramework Net8 = NuGetFramework.Parse("net8.0");

    private static PackageVersionRange Range(string text) => PackageVersionRange.Parse(text);

    private static RootRequirement Root(string id, string range, string? constraint = null) =>
        new(PackageId.Create(id), Range(range), constraint is null ? null : Range(constraint));

    private static ConditionalConstraint Constraint(string id, string range) =>
        new(PackageId.Create(id), Range(range));

    private static string Section(ConstraintSource source) => ((ConstraintSource.FromRequirements)source).Section.ToString();

    // ---- Значения по умолчанию (ТЗ §4.1: optimization — minimal, allowPrerelease — false, constraints — пусто) ----

    [Fact]
    public void Optimization_defaults_to_minimal()
        => Assert.Equal(OptimizationStrategy.Minimal, new Requirements(Net8, [Root("PackageA", "*")]).Optimization);

    [Fact]
    public void Prerelease_defaults_to_disallowed()
        => Assert.Equal(PrereleasePolicy.Disallowed, new Requirements(Net8, [Root("PackageA", "*")]).Prerelease);

    [Fact]
    public void Constraints_are_empty_by_default()
        => Assert.Empty(new Requirements(Net8, [Root("PackageA", "*")]).Constraints);

    [Fact]
    public void Target_framework_is_kept_as_given()
        => Assert.Equal(Net8, new Requirements(Net8, [Root("PackageA", "*")]).TargetFramework);

    [Fact]
    public void Optimization_strategy_is_kept()
        => Assert.Equal(OptimizationStrategy.Latest, new Requirements(Net8, [Root("PackageA", "*")], optimization: OptimizationStrategy.Latest).Optimization);

    [Fact]
    public void Prerelease_policy_is_kept()
        => Assert.Equal(PrereleasePolicy.Allowed, new Requirements(Net8, [Root("PackageA", "*")], prerelease: PrereleasePolicy.Allowed).Prerelease);

    // ---- T03: один ID в обеих секциях — один root с двумя диапазонами ----

    [Fact]
    public void T03_One_id_in_both_sections_is_a_single_root()
    {
        var requirements = new Requirements(Net8, [Root("PackageC", "[2.10.0,)", "[2.0.0,2.5.0)")], []);

        var root = Assert.Single(requirements.Roots);

        Assert.Equal("PackageC", root.Id.Value);
        Assert.Empty(requirements.Constraints);
    }

    [Fact]
    public void T03_One_id_in_both_sections_keeps_both_ranges_on_that_root()
    {
        var requirements = new Requirements(Net8, [Root("PackageC", "[2.10.0,)", "[2.0.0,2.5.0)")], []);

        var root = Assert.Single(requirements.Roots);

        Assert.True(root.HasConstraint);
        Assert.Equal("[2.10.0, )", root.Range.ToString());
        Assert.Equal("[2.0.0, 2.5.0)", root.ConstraintRange!.ToString());
    }

    // ТЗ §4.1: «Если ID присутствует в обеих секциях, для него применяется пересечение диапазонов».
    [Fact]
    public void T03_The_two_ranges_of_one_root_can_be_intersected()
    {
        var requirements = new Requirements(Net8, [Root("PackageC", "[2.10.0,)", "[2.0.0,3.0.0)")], []);

        var root = Assert.Single(requirements.Roots);

        Assert.Equal("[2.10.0, 3.0.0)", root.Range.IntersectWith(root.ConstraintRange!)!.ToString());
    }

    // Пример конфликта из ТЗ §6.3 (C ≥ 2.10.0 и C [2.0.0,2.5.0)): пересечение пусто, потому что 2.10.0 > 2.5.0.
    // Это ошибка разрешения, а не ввода — модель такие требования принимает.
    [Fact]
    public void T03_An_empty_intersection_of_the_two_ranges_is_accepted_as_input()
    {
        var requirements = new Requirements(Net8, [Root("PackageC", "[2.10.0,)", "[2.0.0,2.5.0)")], []);

        var root = Assert.Single(requirements.Roots);

        Assert.Null(root.Range.IntersectWith(root.ConstraintRange!));
    }

    [Fact]
    public void T03_Root_is_looked_up_regardless_of_case()
    {
        var requirements = new Requirements(Net8, [Root("PackageC", "[2.10.0,)")], []);

        Assert.True(requirements.TryGetRoot(PackageId.Create("PACKAGEC"), out var root));
        Assert.Equal("PackageC", root!.Id.Value);
    }

    [Fact]
    public void T03_Constraint_range_of_a_root_is_looked_up_regardless_of_case()
    {
        var requirements = new Requirements(Net8, [Root("PackageC", "[2.10.0,)", "[2.0.0,2.5.0)")], []);

        Assert.True(requirements.TryGetConstraint(PackageId.Create("packagec"), out var range));
        Assert.Equal("[2.0.0, 2.5.0)", range!.ToString());
    }

    [Fact]
    public void T03_User_constraints_of_a_root_keep_the_section_of_each_range()
    {
        // Регистр запроса не важен: ограничения несут ID в написании файла.
        var requirements = new Requirements(
            Net8,
            [Root("PackageC", "[2.10.0,)", "[2.0.0,2.5.0)")],
            [Constraint("PackageD", "[3.0.0,)")]);

        var constraints = requirements.GetUserConstraints(PackageId.Create("PACKAGEC"));

        Assert.Equal(
            [("[2.10.0, )", "Packages"), ("[2.0.0, 2.5.0)", "Constraints")],
            constraints.Select(static c => (c.Range.ToString(), Section(c.Source))).ToArray());
        Assert.All(constraints, static c => Assert.Equal(PackageId.Create("PackageC"), c.TargetId));
    }

    [Fact]
    public void A_root_without_a_constraint_has_only_its_packages_range()
    {
        var requirements = new Requirements(Net8, [Root("PackageA", "*")], []);

        var constraint = Assert.Single(requirements.GetUserConstraints(PackageId.Create("PackageA")));

        Assert.Equal(RequirementsSection.Packages, ((ConstraintSource.FromRequirements)constraint.Source).Section);
    }

    [Fact]
    public void T03_A_constraint_for_an_existing_root_must_be_attached_to_the_root_not_declared_twice()
    {
        var roots = new[] { Root("PackageC", "[2.10.0,)") };
        var constraints = new[] { Constraint("packagec", "[2.0.0,2.5.0)") };

        Assert.Throws<ArgumentException>(() => new Requirements(Net8, roots, constraints));
    }

    [Fact]
    public void WithConstraint_attaches_the_constraint_and_leaves_the_original_unchanged()
    {
        var root = Root("PackageC", "[2.10.0,)");

        var attached = root.WithConstraint(Range("[2.0.0,2.5.0)"));

        Assert.Equal("[2.0.0, 2.5.0)", attached.ConstraintRange!.ToString());
        Assert.Null(root.ConstraintRange);
    }

    [Fact]
    public void T03_Duplicate_roots_after_case_normalization_are_rejected()
    {
        var roots = new[] { Root("PackageA", "*"), Root("PACKAGEA", "[1.0.0,)") };

        Assert.Throws<ArgumentException>(() => new Requirements(Net8, roots));
    }

    [Fact]
    public void T03_Duplicate_constraint_only_ids_after_case_normalization_are_rejected()
    {
        var constraints = new[] { Constraint("PackageD", "[1.0.0,)"), Constraint("packaged", "[2.0.0,)") };

        Assert.Throws<ArgumentException>(() => new Requirements(Net8, [Root("PackageA", "*")], constraints));
    }

    // ---- Constraint-only (ТЗ §3): не делает пакет корневым (сценарий T04 — за задачей 3) ----

    [Fact]
    public void Constraint_only_id_is_not_a_root()
    {
        var requirements = new Requirements(Net8, [Root("PackageA", "*")], [Constraint("packaged", "[2.10.0,)")]);

        Assert.False(requirements.IsRoot(PackageId.Create("PackageD")));
        Assert.Equal("PackageA", Assert.Single(requirements.Roots).Id.Value);
    }

    [Fact]
    public void Constraint_only_range_is_found_regardless_of_case()
    {
        var requirements = new Requirements(Net8, [Root("PackageA", "*")], [Constraint("packaged", "[2.10.0,)")]);

        Assert.True(requirements.TryGetConstraint(PackageId.Create("PackageD"), out var range));
        Assert.Equal("[2.10.0, )", range!.ToString());
    }

    [Fact]
    public void User_constraints_of_a_constraint_only_id_come_from_the_constraints_section()
    {
        var requirements = new Requirements(Net8, [Root("PackageA", "*")], [Constraint("packaged", "[2.10.0,)")]);

        var constraint = Assert.Single(requirements.GetUserConstraints(PackageId.Create("PackageD")));

        Assert.Equal(RequirementsSection.Constraints, ((ConstraintSource.FromRequirements)constraint.Source).Section);
    }

    [Fact]
    public void T03_User_constraints_keep_the_spelling_of_the_requirements_regardless_of_the_query_case()
    {
        var requirements = new Requirements(
            Net8,
            [Root("PackageC", "[2.10.0,)", "[2.0.0,3.0.0)")],
            [Constraint("PackageD", "[3.0.0,)")]);

        var rootConstraints = requirements.GetUserConstraints(PackageId.Create("PACKAGEC"));
        var constraintOnly = requirements.GetUserConstraints(PackageId.Create("packaged"));

        Assert.Equal(["PackageC", "PackageC"], rootConstraints.Select(static c => c.TargetId.Value));
        Assert.Equal("PackageD", Assert.Single(constraintOnly).TargetId.Value);
    }

    [Fact]
    public void IDs_without_requirements_have_no_user_constraints()
        => Assert.Empty(new Requirements(Net8, [Root("PackageA", "*")]).GetUserConstraints(PackageId.Create("PackageE")));

    [Fact]
    public void GetUserConstraints_rejects_null()
        => Assert.Throws<ArgumentNullException>(() => new Requirements(Net8, [Root("PackageA", "*")]).GetUserConstraints(null!));

    [Fact]
    public void IsRoot_is_case_insensitive()
        => Assert.True(new Requirements(Net8, [Root("PackageA", "*")]).IsRoot(PackageId.Create("PACKAGEA")));

    // ---- Порядок и неизменность ----

    [Fact]
    public void Roots_are_ordered_by_id()
    {
        var requirements = new Requirements(
            Net8,
            [Root("serilog", "*"), Root("PackageB", "*"), Root("packagea", "*")],
            []);

        Assert.Equal(["packagea", "PackageB", "serilog"], requirements.Roots.Select(static r => r.Id.Value));
    }

    [Fact]
    public void Constraints_are_ordered_by_id()
    {
        var requirements = new Requirements(
            Net8,
            [Root("PackageA", "*")],
            [Constraint("Zeta", "*"), Constraint("alpha", "*")]);

        Assert.Equal(["alpha", "Zeta"], requirements.Constraints.Select(static c => c.Id.Value));
    }

    [Fact]
    public void Requirements_are_immutable_snapshots_of_the_input()
    {
        var roots = new List<RootRequirement> { Root("PackageB", "*") };
        var constraints = new List<ConditionalConstraint> { Constraint("Zeta", "*") };
        var requirements = new Requirements(Net8, roots, constraints);

        roots.Add(Root("PackageA", "*"));
        constraints.Clear();

        Assert.Equal("PackageB", Assert.Single(requirements.Roots).Id.Value);
        Assert.Equal("Zeta", Assert.Single(requirements.Constraints).Id.Value);
    }

    [Fact]
    public void TryGetRoot_reports_unknown_ids()
    {
        var requirements = new Requirements(Net8, [Root("PackageA", "*")], []);

        Assert.False(requirements.TryGetRoot(PackageId.Create("b"), out var missing));
        Assert.Null(missing);
    }

    // ---- Инварианты ----

    [Fact]
    public void Empty_roots_are_rejected()
        => Assert.Throws<ArgumentException>(() => new Requirements(Net8, []));

    [Fact]
    public void Null_roots_collection_is_rejected()
        => Assert.Throws<ArgumentNullException>(() => new Requirements(Net8, null!));

    [Fact]
    public void Null_constraints_collection_means_no_constraints()
        => Assert.Empty(new Requirements(Net8, [Root("PackageA", "*")], null).Constraints);

    [Fact]
    public void Null_entries_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new Requirements(Net8, [null!]));
        Assert.Throws<ArgumentException>(() => new Requirements(Net8, [Root("PackageA", "*")], [null!]));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("any")]
    [InlineData("net")]
    [InlineData("net8.0 ")]
    public void An_invalid_target_framework_is_rejected(string text)
    {
        var framework = NuGetFramework.Parse(text);

        Assert.Throws<ArgumentException>(() => new Requirements(framework, [Root("PackageA", "*")]));
    }

    [Fact]
    public void Unknown_optimization_strategy_is_rejected()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new Requirements(Net8, [Root("PackageA", "*")], optimization: (OptimizationStrategy)42));

    [Fact]
    public void Unknown_prerelease_policy_is_rejected()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new Requirements(Net8, [Root("PackageA", "*")], prerelease: (PrereleasePolicy)42));

    // ---- T16: явно запрошенные prerelease-версии при запрещающей политике (ТЗ §4.1) ----

    [Fact]
    public void T16_Explicit_prerelease_versions_are_reported_with_their_section()
    {
        var requirements = new Requirements(
            Net8,
            [Root("PackageA", "[5.0.0-beta]"), Root("PackageB", "*", "[2.0.0-rc]"), Root("PackageC", "[5.0.0-beta,)")],
            [Constraint("PackageD", "[3.0.0-preview.1]")]);

        var violations = requirements.GetExplicitPrereleaseViolations();

        Assert.Equal(
            [("PackageA", "[5.0.0-beta, 5.0.0-beta]", "Packages"), ("PackageB", "[2.0.0-rc, 2.0.0-rc]", "Constraints"), ("PackageD", "[3.0.0-preview.1, 3.0.0-preview.1]", "Constraints")],
            violations.Select(static v => (v.TargetId.Value, v.Range.ToString(), Section(v.Source))).ToArray());
    }

    [Fact]
    public void T16_Explicit_prerelease_in_both_sections_of_one_root_is_reported_for_each_section()
    {
        var requirements = new Requirements(Net8, [Root("PackageA", "[5.0.0-beta]", "[5.0.0-rc]")], []);

        var violations = requirements.GetExplicitPrereleaseViolations();

        Assert.Equal(["Packages", "Constraints"], violations.Select(static v => Section(v.Source)).ToArray());
    }

    // Диапазон, а не точная версия, в котором есть стабильные версии, нарушением не считается: prerelease
    // исключаются политикой, а не вводом.
    [Fact]
    public void T16_Non_exact_prerelease_ranges_that_admit_stable_versions_are_not_reported_as_explicit()
    {
        var requirements = new Requirements(Net8, [Root("PackageA", "[5.0.0-beta,)")], []);

        Assert.Empty(requirements.GetExplicitPrereleaseViolations());
    }

    // Диапазон, в котором нет ни одной стабильной версии, — тоже явно запрошенные prerelease: при запрещающей
    // политике из него нечего выбирать, и ТЗ §4.1 требует диагностировать это, а не молча пропустить.
    [Fact]
    public void T16_Ranges_without_stable_versions_are_reported_as_explicit_with_their_section()
    {
        var requirements = new Requirements(
            Net8,
            [Root("PackageA", "[5.0.0-beta,5.0.0)"), Root("PackageB", "*", "[2.0.0-rc,2.0.0)")],
            [Constraint("PackageD", "[3.0.0-preview.1,3.0.0)")]);

        var violations = requirements.GetExplicitPrereleaseViolations();

        Assert.Equal(
            [("PackageA", "Packages"), ("PackageB", "Constraints"), ("PackageD", "Constraints")],
            violations.Select(static v => (v.TargetId.Value, Section(v.Source))).ToArray());
        Assert.All(violations, static v => Assert.Null(v.Range.ExactVersion));
        Assert.All(violations, static v => Assert.False(v.Range.AdmitsAnyStableVersion));
    }

    [Fact]
    public void T16_A_range_without_stable_versions_is_not_reported_when_prerelease_is_allowed()
        => Assert.Empty(
            new Requirements(Net8, [Root("PackageA", "[5.0.0-beta,5.0.0)")], [], prerelease: PrereleasePolicy.Allowed)
            .GetExplicitPrereleaseViolations());

    [Fact]
    public void T16_Stable_exact_versions_are_never_reported()
        => Assert.Empty(new Requirements(Net8, [Root("PackageA", "[5.0.0]")], []).GetExplicitPrereleaseViolations());

    [Fact]
    public void T16_With_prerelease_allowed_nothing_is_reported()
        => Assert.Empty(new Requirements(Net8, [Root("PackageA", "[5.0.0-beta]")], prerelease: PrereleasePolicy.Allowed).GetExplicitPrereleaseViolations());
}
