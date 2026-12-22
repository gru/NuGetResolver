using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Естественное разрешение для фиксированных версий roots и набора pins (задача 2, п. 4–5; ТЗ §3, §6.2, §6.4, §10.1,
/// §13): сценарии T05, T09, T11, T13 на JSON-фикстурах каталога и их вариации на билдерах.
/// </summary>
/// <remarks>
/// Ожидания выведены из ТЗ, а не из реализации: минимальная пригодная версия пересечения входящих диапазонов, root и
/// pin зафиксированы, constraint-only проверяется после выбора, смена версии отзывает требования старой версии.
/// Числа итераций — число применений шага синхронной итерации (план, D8/D26), подсчитанное вручную по траектории.
/// </remarks>
public sealed class NaturalResolutionTests
{
    private const string T05Fixture = "t05-constraint-satisfied-naturally.json";
    private const string T09Fixture = "t09-diamond-intersecting.json";
    private const string T11Fixture = "t11-pin-b-changes-graph.json";
    private const string T13Fixture = "t13-root-also-transitive.json";

    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    // ---- T05: транзитивный C = 3.0.0 удовлетворяет C ≥ 2.0.0 — C не нужен как pin (ТЗ §6.3, §13) ----

    [Fact]
    public void T05_Transitive_C_resolves_naturally_to_3_0_0()
    {
        var result = ResolveT05("[2.0.0,)");

        Assert.Equal([("PackageA", "1.0.0"), ("PackageC", "3.0.0")], Assignments(result));
    }

    [Fact]
    public void T05_Satisfied_constraint_leaves_the_graph_valid()
    {
        var result = ResolveT05("[2.0.0,)");

        Assert.IsType<ResolutionOutcome.Converged>(result.Outcome);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void T05_Constraint_is_evaluated_after_the_natural_choice_as_Satisfied()
    {
        var result = ResolveT05("[2.0.0,)");

        var evaluation = Assert.Single(result.ConstraintEvaluations);
        Assert.Equal(
            new ConstraintEvaluation(
                new VersionConstraint(Id("PackageC"), Range("[2.0.0,)"), new ConstraintSource.FromRequirements(RequirementsSection.Constraints)),
                ConstraintStatus.Satisfied,
                Version("3.0.0")),
            evaluation);
    }

    [Fact]
    public void T05_Satisfied_constraint_needs_no_pin_C_stays_a_natural_package()
    {
        var result = ResolveT05("[2.0.0,)");

        // На C действуют пользовательский диапазон и ребро от A; никакой фиксации — ни pin, ни иной.
        Assert.Equal([], Fixations(result, "PackageC"));
        Assert.Equal([("[2.0.0, )", RequirementsSection.Constraints)], UserRanges(result, "PackageC"));
        Assert.Equal([("PackageC", "[3.0.0, )", "PackageA", "1.0.0", NuGetOrg)], Edges(result, "PackageC"));
    }

    [Theory]
    [InlineData("[2.0.0,)", ConstraintStatus.Satisfied)]
    [InlineData("*", ConstraintStatus.Satisfied)]
    [InlineData("[1.0.0]", ConstraintStatus.Conflict)]
    [InlineData("(,3.0.0)", ConstraintStatus.Conflict)]
    public void T05_Constraint_only_range_is_never_folded_into_the_natural_choice(string range, ConstraintStatus expectedStatus)
    {
        // Будь диапазон свёрнут в пересечение, «[1.0.0]» и «(,3.0.0)» опустошили бы домен C; версия остаётся
        // естественной (ТЗ §6.2: сначала определяется фактическая версия, затем проверяется constraint).
        var result = ResolveT05(range);

        Assert.Equal([("PackageA", "1.0.0"), ("PackageC", "3.0.0")], Assignments(result));
        Assert.Equal((expectedStatus, "3.0.0"), StatusOf(result, "PackageC"));
    }

    // ---- T09: ромб с пересекающимися диапазонами — одна согласованная версия общей зависимости (ТЗ §13) ----

    [Fact]
    public void T09_Diamond_resolves_the_shared_dependency_to_one_version_satisfying_both_branches()
    {
        var result = ResolveDiamond();

        // D 2.0.0 — единственная из {1.0.0, 2.0.0}, входящая и в [1.0.0,) от B, и в [2.0.0,) от C.
        Assert.Equal(
            [("PackageA", "1.0.0"), ("PackageB", "1.0.0"), ("PackageC", "1.0.0"), ("PackageD", "2.0.0")],
            Assignments(result));
    }

    [Fact]
    public void T09_Shared_dependency_appears_in_the_graph_exactly_once()
    {
        var result = ResolveDiamond();

        Assert.Equal(1, NodeCount(result, "PackageD"));
        Assert.Equal(1, NodeCount(result, "packaged"));
    }

    [Fact]
    public void T09_Shared_dependency_takes_the_lowest_version_inside_every_incoming_range()
    {
        // Пересечение [1.0.0,2.0.0) ∩ [1.5.0,) = [1.5.0,2.0.0) содержит 1.5.0 и 1.8.0: выбирается 1.5.0 — не 1.0.0
        // (минимум диапазона B), не 1.8.0 (наибольшая в пересечении) и не 2.5.0 (наибольшая вообще).
        var result = Resolve(NaturalResolutionScenarios.WideDiamond().Build(), TestRequirements.Roots(("A", "*")).Build(), Fixed.Roots(("A", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0"), ("C", "1.0.0"), ("D", "1.5.0")], Assignments(result));
    }

    [Fact]
    public void T09_Shared_dependency_carries_both_incoming_ranges_each_with_its_parent_version_and_feed()
    {
        var result = ResolveDiamond();

        Assert.Equal(
            [
                ("PackageD", "[1.0.0, )", "PackageB", "1.0.0", NuGetOrg),
                ("PackageD", "[2.0.0, )", "PackageC", "1.0.0", NuGetOrg),
            ],
            Edges(result, "PackageD"));
    }

    [Fact]
    public void T09_Diamond_result_is_valid()
    {
        var result = ResolveDiamond();

        Assert.IsType<ResolutionOutcome.Converged>(result.Outcome);
        Assert.Empty(result.Violations);
        Assert.Empty(result.DependencyCycles);
    }

    [Fact]
    public void Acyclic_graph_converges_in_three_synchronous_steps_without_the_exact_search()
    {
        // S0 — только roots; S1 — B и C; S2 — D; S3 = S2. Циклов нет — точный поиск не запускается.
        var result = ResolveDiamond();

        Assert.Equal((3, 0), (result.Iterations, result.FixedPointProbes));
    }

    // ---- T11: изменение B меняет зависимости C/D — старые ограничения отозваны, недостижимые пакеты удалены (ТЗ §6.2, §6.4) ----

    [Fact]
    public void T11_Without_a_pin_B_takes_its_natural_version_and_brings_C()
    {
        var result = ResolveT11();

        Assert.Equal(
            [("PackageA", "1.0.0"), ("PackageB", "1.0.0"), ("PackageC", "1.0.0")],
            Assignments(result));
    }

    [Fact]
    public void T11_Pin_B_2_0_0_changes_the_graph_C_is_replaced_by_D()
    {
        var result = ResolveT11(Fixed.Pins(("PackageB", "2.0.0")));

        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0"), ("PackageD", "1.0.0")], Assignments(result));
    }

    [Fact]
    public void T11_After_the_pin_the_requirements_of_the_old_B_version_are_withdrawn()
    {
        var pinned = ResolveT11(Fixed.Pins(("PackageB", "2.0.0")));

        // Ни одного диапазона, пришедшего от B 1.0.0; от B 2.0.0 — ровно ребро на D.
        Assert.Equal(
            [("PackageB", "2.0.0")],
            pinned.ActiveConstraints
                .Select(static constraint => (constraint as ActiveConstraint.Dependency)?.Constraint.Source)
                .OfType<ConstraintSource.FromDependency>()
                .Where(source => source.Parent.Id.Equals(Id("PackageB")))
                .Select(static source => (source.Parent.Id.Value, source.Parent.Version.ToString()))
                .ToArray());
        Assert.Equal([("PackageD", "[1.0.0, )", "PackageB", "2.0.0", NuGetOrg)], Edges(pinned, "PackageD"));
        Assert.Equal([], Edges(pinned, "PackageC"));
    }

    [Fact]
    public void T11_Unreachable_C_is_removed_from_the_graph_together_with_its_constraints()
    {
        var pinned = ResolveT11(Fixed.Pins(("PackageB", "2.0.0")));

        Assert.Equal(["PackageA", "PackageB", "PackageD"], Ids(pinned));
        Assert.DoesNotContain(pinned.ActiveConstraints, static constraint => constraint.TargetId.Equals(PackageId.Create("PackageC")));
        Assert.DoesNotContain(pinned.Diagnostics, static diagnostic => diagnostic.Package?.Equals(PackageId.Create("PackageC")) == true);
    }

    [Fact]
    public void T11_Unreachable_C_is_not_read_from_the_snapshot_at_all()
    {
        var snapshot = Load(T11Fixture);

        ResolveT11(Fixed.Pins(("PackageB", "2.0.0")), snapshot);

        Assert.False(snapshot.Calls.WasRequested(Id("PackageC")));
    }

    [Fact]
    public void T11_Pin_is_reported_as_a_fixation_of_kind_Pin()
    {
        var pinned = ResolveT11(Fixed.Pins(("PackageB", "2.0.0")));

        Assert.Equal([("2.0.0", FixedVersionKind.Pin)], Fixations(pinned, "PackageB"));
    }

    [Fact]
    public void T11_Unpinned_B_has_no_fixation()
    {
        var unpinned = ResolveT11();

        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "1.0.0"), ("PackageC", "1.0.0")], Assignments(unpinned));
        Assert.Equal([], Fixations(unpinned, "PackageB"));
    }

    [Fact]
    public void T11_Recalculation_is_reversible_removing_the_pin_restores_the_previous_graph()
    {
        // Набор активных ограничений не монотонен (ТЗ §6.4): pin заменяет C на D, его удаление снова возвращает C.
        var unpinned = ResolveT11();
        var pinned = ResolveT11(Fixed.Pins(("PackageB", "2.0.0")));
        var unpinnedAgain = ResolveT11();

        Assert.NotEqual(pinned.Graph, unpinned.Graph);
        Assert.Equal(unpinned, unpinnedAgain);
    }

    // ---- Пример ТЗ §6.4: после обновления B его ограничение выполняется естественно, C не пинится ----

    [Fact]
    public void Spec_6_4_without_a_pin_both_constraints_are_violated_by_the_natural_versions()
    {
        // Естественно B 1.0.0 → C 1.0.0; ограничения B ≥ 2.0.0 и C ≥ 2.0.0 нарушены — и не исправлены скрыто.
        var result = ResolveSpec64();

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0"), ("C", "1.0.0")], Assignments(result));
        (ConstraintStatus, string?)[] expected = [(ConstraintStatus.Conflict, "1.0.0"), (ConstraintStatus.Conflict, "1.0.0")];
        Assert.Equal(expected, new[] { StatusOf(result, "B"), StatusOf(result, "C") });
    }

    [Fact]
    public void Spec_6_4_pin_B_2_0_0_satisfies_both_constraints_naturally_without_a_pin_on_C()
    {
        var result = ResolveSpec64(Fixed.Pins(("B", "2.0.0")));

        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0"), ("C", "3.0.0")], Assignments(result));
        (ConstraintStatus, string?)[] expected = [(ConstraintStatus.Pinned, "2.0.0"), (ConstraintStatus.Satisfied, "3.0.0")];
        Assert.Equal(expected, new[] { StatusOf(result, "B"), StatusOf(result, "C") });
    }

    [Fact]
    public void Spec_6_4_pinned_B_graph_is_valid_and_C_is_not_pinned()
    {
        var result = ResolveSpec64(Fixed.Pins(("B", "2.0.0")));

        Assert.IsType<ResolutionOutcome.Converged>(result.Outcome);
        Assert.Empty(result.Violations);
        Assert.Equal([], Fixations(result, "C"));
    }

    // ---- T13: root одновременно транзитивен — остаётся root и входит в результат один раз (ТЗ §3, §6.1) ----

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("2.0.0")]
    [InlineData("3.0.0")]
    public void T13_Root_that_is_also_transitive_appears_once_with_its_root_version(string rootVersion)
    {
        // Естественный минимум A по ребру B был бы 1.0.0; root зафиксирован извне — его версия и попадает в граф.
        var result = ResolveT13(rootVersion);

        Assert.Equal([("PackageA", rootVersion), ("PackageB", "1.0.0")], Assignments(result));
        Assert.Equal(1, NodeCount(result, "PackageA"));
    }

    [Fact]
    public void T13_Incoming_edge_of_the_root_stays_an_active_constraint_with_its_source()
    {
        var result = ResolveT13("2.0.0");

        Assert.Equal([("PackageA", "[1.0.0, )", "PackageB", "1.0.0", NuGetOrg)], Edges(result, "PackageA"));
    }

    [Fact]
    public void T13_Root_is_fixed_by_its_root_version_not_by_the_edge()
    {
        var result = ResolveT13("2.0.0");

        Assert.Equal([("2.0.0", FixedVersionKind.Root)], Fixations(result, "PackageA"));
        Assert.Equal([("(, )", RequirementsSection.Packages)], UserRanges(result, "PackageA"));
    }

    [Fact]
    public void T13_Incoming_edge_violated_by_the_root_version_is_reported_with_its_source()
    {
        // B 2.0.0 требует A ≥ 3.0.0, root A зафиксирован на 2.0.0: ребро проверяется (ТЗ §6.1 п. 4), root не переписывается.
        var result = ResolveT13("2.0.0", "2.0.0");

        var violation = Assert.Single(result.Violations);
        Assert.Equal((GraphRule.DependencyRangesSatisfied, ViolationKind.DependencyRangeViolated, "PackageA"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Equal(
            [new VersionConstraint(Id("PackageA"), Range("[3.0.0,)"), new ConstraintSource.FromDependency(new SourcedPackageIdentity(SourceOf(result, "PackageB"), Id("PackageB"), Version("2.0.0"))))],
            violation.Constraints);
        Assert.Equal([("PackageA", "2.0.0"), ("PackageB", "2.0.0")], Assignments(result));
    }

    // ---- Происхождение ограничений: каждое активное ограничение знает источник — requirements либо конкретная версия родителя в feed ----

    [Fact]
    public void Active_constraint_from_requirements_names_the_section_it_came_from()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
                .Package("C", p => p.Versions("1.0.0", "2.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Constraints(("C", "[2.0.0,)")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("(, )", RequirementsSection.Packages)], UserRanges(result, "R"));
        Assert.Equal([("[2.0.0, )", RequirementsSection.Constraints)], UserRanges(result, "C"));
    }

    [Fact]
    public void Active_constraint_from_a_dependency_names_the_parent_its_version_and_its_feed()
    {
        // Явный приоритет: A берётся из «internal», и ребро A → X называет именно этот feed.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(NuGetOrg)
            .Package("A", p => p
                .From("internal", b => b.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
                .From(NuGetOrg, b => b.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)"))))
            .Package("X", p => p.Versions("1.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("A", "*")).Build(), Fixed.Roots(("A", "1.0.0")));

        Assert.Equal([("X", "[1.0.0, )", "A", "1.0.0", "internal")], Edges(result, "X"));
    }

    [Fact]
    public void Every_active_constraint_is_anchored_in_the_graph()
    {
        // Родитель каждого ребра — узел графа с той же версией; цели фиксаций и пользовательских диапазонов — узлы графа.
        var result = ResolveSpec64(Fixed.Pins(("B", "2.0.0")));

        Assert.NotEmpty(result.ActiveConstraints);
        Assert.All(
            result.ActiveConstraints,
            constraint =>
            {
                var parent = (constraint as ActiveConstraint.Dependency)?.Constraint.Source as ConstraintSource.FromDependency;
                if (parent is not null)
                {
                    Assert.Contains(result.Graph!.Packages, package => package.Identity.Equals(parent.Parent));
                }

                Assert.Contains(result.Graph!.Packages, package => package.Id.Equals(constraint.TargetId));
            });
    }

    // ---- Pin не создаёт новую корневую зависимость (ТЗ §6.1 п. 6, §6.2) ----

    [Fact]
    public void Pin_on_a_package_unreachable_from_roots_is_not_in_the_graph_and_is_listed_as_unreachable()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)")))
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")).Version("2.0.0"))
                .Package("P", p => p.Versions("1.0.0", "2.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")),
            Fixed.Pins(("P", "1.0.0")));

        Assert.Equal(["A", "R"], Ids(result));
        Assert.Equal("P", Assert.Single(result.UnreachablePins).Value);
        Assert.DoesNotContain(result.ActiveConstraints, static constraint => constraint.TargetId.Equals(PackageId.Create("P")));
    }

    [Fact]
    public void Unreachable_pin_is_never_read_from_the_snapshot()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")).Version("2.0.0"))
            .Package("P", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("P", "1.0.0")));

        Assert.False(snapshot.Calls.WasRequested(Id("P")));
    }

    [Fact]
    public void T11_Pin_on_the_only_non_root_node_converges_in_two_steps()
    {
        // R → P ≥ 1.0.0; P: 1.0.0, 2.0.0; pin P 2.0.0: S0 = {R}; S1 = {R, P 2.0.0}; S2 = S1.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
                .Package("P", p => p.Versions("1.0.0", "2.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")),
            Fixed.Pins(("P", "2.0.0")));

        Assert.Equal([("P", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Equal(2, result.Iterations);
    }

    [Fact]
    public void T11_Pin_on_a_second_level_transitive_dependency_converges_in_three_steps()
    {
        // R → A ≥ 1.0.0; A 1.0.0 → B ≥ 1.0.0; B: 1.0.0, 2.0.0; pin B 2.0.0: S0 = {R}; S1 = {R, A}; S2 = {R, A, B 2.0.0}; S3 = S2.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
                .Package("B", p => p.Versions("1.0.0", "2.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")),
            Fixed.Pins(("B", "2.0.0")));

        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Equal(3, result.Iterations);
    }

    [Fact]
    public void T11_Pin_that_becomes_unreachable_is_not_mistaken_for_a_repeated_state()
    {
        // S2 = {A 1.0.0, Y 1.0.0, P 1.0.0} и S3 = {A 2.0.0, Y 1.0.0, P 1.0.0} и S4 = {A 2.0.0, Y 1.0.0}: значения
        // natural-пакетов в S3 и S4 совпадают, меняется только достижимость pin — это сходимость, а не повтор.
        var result = Resolve(
            NaturalResolutionScenarios.PinBecomingUnreachable().Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")),
            Fixed.Pins(("P", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("X", "1.0.0"), ("Y", "1.0.0")], Assignments(result));
        Assert.Equal("P", Assert.Single(result.UnreachablePins).Value);
        Assert.Equal(4, result.Iterations);
    }

    // ---- Root с диапазоном и в packages, и в constraints: фиксированная версия проверяется по обоим (ТЗ §4.1, §6.1) ----

    [Theory]
    [InlineData("[1.0.0,)", "[1.0.0,2.0.0)", "1.0.0", new string[0])]
    [InlineData("[1.5.0,2.0.0)", "[1.0.0,3.0.0)", "1.0.0", new[] { "RootRangeViolated" })]
    [InlineData("[1.0.0,)", "[1.0.0,2.0.0)", "2.0.0", new[] { "ConstraintViolated" })]
    [InlineData("[2.0.0,)", "[2.0.0,)", "1.0.0", new[] { "RootRangeViolated", "ConstraintViolated" })]
    public void Root_with_ranges_in_both_sections_is_checked_against_both(string packages, string constraints, string version, string[] expectedKinds)
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0").Package("B", p => p.Versions("1.0.0", "2.0.0")).Build(),
            TestRequirements.Roots(("B", packages)).WithConstraint("B", constraints).Build(),
            Fixed.Roots(("B", version)));

        Assert.Equal([("B", version)], Assignments(result));
        Assert.Equal(expectedKinds.Order(StringComparer.Ordinal), result.Violations.Select(static violation => violation.Kind.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Root_with_ranges_in_both_sections_keeps_both_ranges_and_gets_its_own_constraint_evaluation()
    {
        // Отчёт ТЗ §5 строится из этих полей: в ActiveConstraints — оба диапазона root с источником (packages и
        // constraints), в ConstraintEvaluations — оценка диапазона constraints для root, чей ID есть в обеих секциях.
        var result = Resolve(
            new SnapshotBuilder("net8.0").Package("B", p => p.Versions("1.0.0", "2.0.0")).Build(),
            TestRequirements.Roots(("B", "*")).WithConstraint("B", "[2.0.0,)").Build(),
            Fixed.Roots(("B", "2.0.0")));

        Assert.Equal(
            [("[2.0.0, )", RequirementsSection.Constraints), ("(, )", RequirementsSection.Packages)],
            UserRanges(result, "B"));
        var evaluation = Assert.Single(result.ConstraintEvaluations);
        Assert.Equal(new VersionConstraint(Id("B"), Range("[2.0.0,)"), new ConstraintSource.FromRequirements(RequirementsSection.Constraints)), evaluation.Constraint);
        Assert.Equal((ConstraintStatus.Satisfied, "2.0.0"), (evaluation.Status, evaluation.Version?.ToString()));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Pin_that_violates_its_constraint_is_Conflict_not_Pinned()
    {
        // Статусы constraints — absent, satisfied, pinned, conflict (ТЗ §5): закреплённая pin версия вне диапазона — conflict.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
                .Package("P", p => p.Versions("1.0.0", "2.0.0", "3.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Constraints(("P", "[3.0.0,)")).Build(),
            Fixed.Roots(("R", "1.0.0")),
            Fixed.Pins(("P", "2.0.0")));

        Assert.Equal([("P", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Equal((ConstraintStatus.Conflict, "2.0.0"), StatusOf(result, "P"));
        Assert.Equal(ViolationKind.ConstraintViolated, Assert.Single(result.Violations).Kind);
    }

    [Fact]
    public void Root_whose_two_ranges_do_not_intersect_is_a_resolution_error_naming_both_ranges()
    {
        // ТЗ §4.1: «Пустое пересечение для root — ошибка разрешения»; версии, удовлетворяющей обоим диапазонам, нет.
        var result = Resolve(
            new SnapshotBuilder("net8.0").Package("B", p => p.Versions("1.0.0", "2.0.0")).Build(),
            TestRequirements.Roots(("B", "[2.0.0,)")).WithConstraint("B", "[1.0.0,2.0.0)").Build(),
            Fixed.Roots(("B", "2.0.0")));

        var conflict = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.IncomingRangesConflict);
        Assert.Equal(
            new[]
            {
                new VersionConstraint(Id("B"), Range("[2.0.0,)"), new ConstraintSource.FromRequirements(RequirementsSection.Packages)),
                new VersionConstraint(Id("B"), Range("[1.0.0,2.0.0)"), new ConstraintSource.FromRequirements(RequirementsSection.Constraints)),
            }.OrderBy(static constraint => constraint.Range.ToString(), StringComparer.Ordinal).ToArray(),
            conflict.Constraints.OrderBy(static constraint => constraint.Range.ToString(), StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Violated_constraint_range_of_a_root_is_named_with_its_requirements_source()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0").Package("B", p => p.Versions("1.0.0", "2.0.0")).Build(),
            TestRequirements.Roots(("B", "*")).WithConstraint("B", "[1.0.0,2.0.0)").Build(),
            Fixed.Roots(("B", "2.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal(
            new VersionConstraint(Id("B"), Range("[1.0.0,2.0.0)"), new ConstraintSource.FromRequirements(RequirementsSection.Constraints)),
            Assert.Single(violation.Constraints));
    }

    // ---- Самозависимость: обычное ребро; в графе — петля (ТЗ §6.2 «циклы … обрабатывать явно») ----

    [Fact]
    public void Self_dependency_of_a_root_converges_and_the_loop_is_reported()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0").Package("S", p => p.Version("1.0.0", v => v.DependsOn("S", "[1.0.0,)"))).Build(),
            TestRequirements.Roots(("S", "*")).Build(),
            Fixed.Roots(("S", "1.0.0")));

        Assert.Equal([("S", "1.0.0")], Assignments(result));
        Assert.Equal(ViolationKind.DependencyCycleDetected, Assert.Single(result.Violations).Kind);
        Assert.Equal([["S"]], Cycles(result));
    }

    [Fact]
    public void Self_dependency_of_a_natural_package_selects_the_version_that_satisfies_its_own_range()
    {
        // R → A ≥ 1.0.0; A 1.0.0 → A ≥ 2.0.0; A 2.0.0 → A ≥ 2.0.0. С A 1.0.0 собственное ребро требует 2.0.0 —
        // неподвижная точка только A 2.0.0.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)")).Version("2.0.0", v => v.DependsOn("A", "[2.0.0,)")))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("R", "1.0.0")], Assignments(result));
    }

    // ---- Один ID в разных регистрах в требованиях, версиях и зависимостях — один пакет ----

    [Fact]
    public void Package_id_is_case_insensitive_between_requirements_versions_and_edges()
    {
        // Регистр ID в графе не нормализуется (он — для вывода), поэтому сравнение — без учёта регистра.
        var result = Resolve(
            NaturalResolutionScenarios.MixedCaseIds().Build(),
            TestRequirements.Roots(("packagea", "*"), ("PackageB", "*")).Build(),
            Fixed.Roots(("PACKAGEA", "2.0.0"), ("packageb", "1.0.0")));

        Assert.Equal(
            [("PACKAGEA", "2.0.0"), ("PACKAGEB", "1.0.0")],
            [.. Assignments(result).Select(static package => (package.Id.ToUpperInvariant(), package.Version))]);
        Assert.Equal(2, result.Graph!.Packages.Count);
    }

    [Fact]
    public void Case_variants_do_not_duplicate_constraints()
    {
        // Одно ребро на A и одна фиксация root — не по одному на каждое написание ID.
        var result = Resolve(
            NaturalResolutionScenarios.MixedCaseIds().Build(),
            TestRequirements.Roots(("PACKAGEA", "*"), ("packageb", "*")).Build(),
            Fixed.Roots(("PackageA", "2.0.0"), ("PackageB", "1.0.0")));

        Assert.Equal(
            [("PACKAGEA", "[2.0.0, )", "PACKAGEB", "1.0.0", NuGetOrg)],
            [.. Edges(result, "packagea").Select(static edge => (edge.Target.ToUpperInvariant(), edge.Range, edge.Parent.ToUpperInvariant(), edge.ParentVersion, edge.Feed))]);
        Assert.Equal([("2.0.0", FixedVersionKind.Root)], Fixations(result, "PACKAGEA"));
    }

    [Fact]
    public void Case_variants_form_a_single_cycle_of_two_roots()
    {
        var result = Resolve(
            NaturalResolutionScenarios.MixedCaseIds().Build(),
            TestRequirements.Roots(("PACKAGEA", "*"), ("packageb", "*")).Build(),
            Fixed.Roots(("PackageA", "2.0.0"), ("PackageB", "1.0.0")));

        Assert.Equal([["PACKAGEA", "PACKAGEB"]], Cycles(result).Select(cycle => cycle.Select(static id => id.ToUpperInvariant()).ToArray()));
        Assert.Empty(result.Violations);
    }

    // ---- Детерминизм: тот же вход — тот же результат; порядок объявления не влияет ----

    [Fact]
    public void Repeated_resolve_with_the_same_arguments_gives_an_equal_result()
    {
        var first = ResolveT11(Fixed.Pins(("PackageB", "2.0.0")));
        var second = ResolveT11(Fixed.Pins(("PackageB", "2.0.0")));

        Assert.Equal(first, second);
    }

    [Fact]
    public void Result_lists_are_ordered_by_package_id()
    {
        var result = Resolve(
            NaturalResolutionScenarios.Diamond().Build(),
            TestRequirements.Roots(("A", "*")).Constraints(("D", "[1.0.0,3.0.0)")).Build(),
            Fixed.Roots(("A", "1.0.0")));

        Assert.Equal(
            [.. result.ActiveConstraints.Select(static constraint => constraint.TargetId).Order(Comparer<PackageId>.Default).ToArray()],
            result.ActiveConstraints.Select(static constraint => constraint.TargetId).ToArray());
        Assert.Equal(
            [.. result.ConstraintEvaluations.Select(static evaluation => evaluation.Constraint.TargetId).Order(Comparer<PackageId>.Default).ToArray()],
            result.ConstraintEvaluations.Select(static evaluation => evaluation.Constraint.TargetId).ToArray());
    }

    [Fact]
    public void Declaration_order_of_packages_and_dependencies_does_not_change_the_result()
    {
        var requirements = TestRequirements.Roots(("A", "*"), ("D", "[1.0.0,3.0.0)")).Build();
        var roots = Fixed.Roots(("A", "1.0.0"), ("D", "1.5.0"));

        SnapshotBuilder Repository(bool reverse) =>
            new SnapshotBuilder("net8.0")
                .Package("D", p => p.Versions("1.0.0", "2.0.0").Version("1.5.0"))
                .Package(reverse ? "C" : "B", p => p.Version("1.0.0", v => v.DependsOn("D", reverse ? "[1.5.0,)" : "[1.0.0,2.0.0)")))
                .Package(reverse ? "B" : "C", p => p.Version("1.0.0", v => v.DependsOn("D", reverse ? "[1.0.0,2.0.0)" : "[1.5.0,)")))
                .Package("A", p => p.Version("1.0.0", v =>
                {
                    if (reverse)
                    {
                        v.DependsOn("C", "[1.0.0,)").DependsOn("B", "[1.0.0,)");
                    }
                    else
                    {
                        v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)");
                    }
                }));

        var forward = Resolve(Repository(false).Build(), requirements, roots);
        var reversed = Resolve(Repository(true).Build(), requirements, roots);

        Assert.Equal(forward, reversed);
    }

    // ---- Что читается из snapshot: только достигнутые ID, каждый индекс — один раз за вызов ----

    [Fact]
    public void Constraint_only_package_absent_from_the_graph_is_Absent_and_is_never_queried()
    {
        // Пакет X есть в источнике, но в граф не входит: требовать его наличия нельзя (ТЗ §13 T04, §9.1 п. 5).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Versions("1.0.0"))
            .Package("X", p => p.Versions("1.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Constraints(("X", "[1.0.0,)")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal((ConstraintStatus.Absent, (string?)null), StatusOf(result, "X"));
        Assert.Equal(["C", "R"], Ids(result));
        Assert.False(snapshot.Calls.WasRequested(Id("X")));
    }

    [Fact]
    public void Each_reached_package_is_looked_up_in_the_snapshot_once_per_resolve()
    {
        var snapshot = Load(T09Fixture);

        ResolveDiamond(snapshot);

        Assert.All(["PackageA", "PackageB", "PackageC", "PackageD"], id => Assert.Equal(1, snapshot.Calls.CountOf(SnapshotCallKind.GetVersionIndex, Id(id))));
    }

    [Fact]
    public void Cancelled_token_throws_OperationCanceledException_before_touching_the_snapshot()
    {
        var snapshot = Load(T09Fixture);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            Resolver(snapshot).Resolve(TestRequirements.Roots(("PackageA", "*")).Build(), Fixed.Roots(("PackageA", "1.0.0")), null, cancellation.Token));
        Assert.Equal(0, snapshot.Calls.Count);
    }

    // ---- Контракт аргументов ----

    [Fact]
    public void Resolve_rejects_null_arguments()
    {
        var resolver = Resolver(Load(T09Fixture));
        var requirements = TestRequirements.Roots(("PackageA", "*")).Build();
        var roots = Fixed.Roots(("PackageA", "1.0.0"));

        Assert.Throws<ArgumentNullException>(() => resolver.Resolve(null!, roots));
        Assert.Throws<ArgumentNullException>(() => resolver.Resolve(requirements, null!));
    }

    [Fact]
    public void Root_versions_must_cover_exactly_the_roots()
    {
        var resolver = Resolver(Load(T09Fixture));
        var requirements = TestRequirements.Roots(("PackageA", "*")).Build();

        Assert.Throws<ArgumentException>(() => resolver.Resolve(requirements, Fixed.Roots()));
        Assert.Throws<ArgumentException>(() => resolver.Resolve(requirements, Fixed.Roots(("PackageA", "1.0.0"), ("PackageB", "1.0.0"))));
    }

    [Fact]
    public void Root_versions_are_matched_to_roots_case_insensitively()
    {
        var result = Resolve(
            Load(T13Fixture),
            TestRequirements.Roots(("packagea", "*"), ("PackageB", "*")).Build(),
            Fixed.Roots(("PACKAGEA", "2.0.0"), ("packageb", "1.0.0")));

        Assert.Equal(1, NodeCount(result, "PACKAGEA"));
        Assert.Equal("2.0.0", Assert.Single(result.Graph!.Packages, package => package.Id.Equals(Id("packagea"))).Version.ToString());
    }

    [Fact]
    public void Pin_on_a_root_is_rejected()
    {
        var resolver = Resolver(Load(T11Fixture));

        Assert.Throws<ArgumentException>(() => resolver.Resolve(
            TestRequirements.Roots(("PackageA", "*")).Build(),
            Fixed.Roots(("PackageA", "1.0.0")),
            Fixed.Pins(("packagea", "1.0.0"))));
    }

    [Fact]
    public void Requirements_must_share_the_target_framework_and_the_prerelease_policy_of_the_resolver()
    {
        var resolver = Resolver(Load(T09Fixture));

        Assert.Throws<ArgumentException>(() => resolver.Resolve(TestRequirements.Roots(("PackageA", "*")).Build(targetFramework: "net6.0"), Fixed.Roots(("PackageA", "1.0.0"))));
        Assert.Throws<ArgumentException>(() => resolver.Resolve(TestRequirements.Roots(("PackageA", "*")).Build(prerelease: PrereleasePolicy.Allowed), Fixed.Roots(("PackageA", "1.0.0"))));
    }

    // ---- Контракт аргументов конструкторов (XML-документация NaturalResolver и NaturalResolutionOptions) ----

    [Theory]
    [InlineData("any")]
    [InlineData("net0")]
    [InlineData("net")]
    public void Resolver_rejects_a_target_framework_that_is_not_a_concrete_supported_platform(string framework)
    {
        var snapshot = Load(T09Fixture);

        Assert.Throws<ArgumentException>(() => new NaturalResolver(snapshot, NuGetFramework.Parse(framework), PrereleasePolicy.Disallowed));
    }

    [Fact]
    public void Resolver_rejects_unsupported_portable_and_zero_version_framework_objects()
    {
        var snapshot = Load(T09Fixture);

        Assert.Throws<ArgumentException>(() => new NaturalResolver(snapshot, NuGetFramework.UnsupportedFramework, PrereleasePolicy.Disallowed));
        Assert.Throws<ArgumentException>(() => new NaturalResolver(snapshot, new NuGetFramework(".NETCoreApp", System.Version.Parse("0.0.0.0")), PrereleasePolicy.Disallowed));
    }

    [Theory]
    [InlineData(42)]
    [InlineData(-1)]
    public void Resolver_rejects_an_unknown_prerelease_policy(int policy)
    {
        var snapshot = Load(T09Fixture);

        Assert.Throws<ArgumentOutOfRangeException>("prereleasePolicy", () => new NaturalResolver(snapshot, NuGetFramework.Parse("net8.0"), (PrereleasePolicy)policy));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Options_reject_limits_below_one(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>("maxIterations", () => new NaturalResolutionOptions(maxIterations: limit));
        Assert.Throws<ArgumentOutOfRangeException>("maxFixedPointProbes", () => new NaturalResolutionOptions(maxFixedPointProbes: limit));
    }

    [Fact]
    public void Options_accept_limits_of_one_and_defaults()
    {
        var one = new NaturalResolutionOptions(maxIterations: 1, maxFixedPointProbes: 1);
        var defaults = new NaturalResolutionOptions();

        Assert.Equal((1, 1), (one.MaxIterations, one.MaxFixedPointProbes));
        Assert.Equal((1000, 100000), (defaults.MaxIterations, defaults.MaxFixedPointProbes));
    }

    // ---- Серьёзность диагностик: блокирующая причина — Error, неблокирующее исключение версии — Warning ----

    [Fact]
    public void Non_blocking_exclusion_is_a_warning_in_a_converged_result()
    {
        // R → C ≥ 1.0.0; C 1.0.0 подтверждённо недоступна (403), C 1.1.0 доступна.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
                .Package("C", p => p.Version("1.0.0", v => v.Unavailable()).Version("1.1.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("C", "1.1.0"), ("R", "1.0.0")], Assignments(result));
        var exclusion = Assert.Single(result.Exclusions);
        Assert.Equal((DiagnosticSeverity.Warning, DiagnosticCode.VersionUnavailable, "1.0.0"), (exclusion.Severity, exclusion.Code, exclusion.Version!.Version.ToString()));
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void Blocking_conflict_is_an_error_diagnostic_shared_by_the_violation_and_the_result()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[5.0.0,)")))
                .Package("C", p => p.Versions("1.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal(DiagnosticSeverity.Error, violation.Diagnostic!.Severity);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Equals(violation.Diagnostic));
    }

    // ---- Пустой домен в переходном состоянии — не конфликт: конфликты оцениваются только в неподвижной точке ----

    [Fact]
    public void Transient_empty_domain_resolves_at_the_fixed_point()
    {
        // Пока A 1.0.0, диапазон C ≥ 3.0.0 пуст (C: 1.0.0, 2.0.0); D подтягивает A к 2.0.0, и C получает ≥ 1.0.0.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("X", p => p.Version("1.0.0", v => v.DependsOn("B", "*")))
                .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "*").DependsOn("D", "*")))
                .Package("D", p => p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)")))
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[3.0.0,)")).Version("2.0.0", v => v.DependsOn("C", "[1.0.0,)")))
                .Package("C", p => p.Versions("1.0.0", "2.0.0"))
                .Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "1.0.0"), ("C", "1.0.0"), ("D", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Unresolved_constraint_only_package_is_Conflict()
    {
        // R → C ≥ 5.0.0, а в источнике только C 1.0.0: C достигнут, но версии нет; constraint C ≥ 1.0.0 — Conflict.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[5.0.0,)")))
                .Package("C", p => p.Versions("1.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Constraints(("C", "[1.0.0,)")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal((ConstraintStatus.Conflict, (string?)null), StatusOf(result, "C"));
        Assert.Equal(ViolationKind.DependencyTargetMissing, Assert.Single(result.Violations).Kind);
    }

    // ---- Помощники ----

    private static InMemorySnapshot Load(string fileName) => RepositoryFixtures.Load(fileName).Snapshot;

    private static ResolutionResult ResolveT05(string constraintRange) =>
        Resolve(
            Load(T05Fixture),
            TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageC", constraintRange)).Build(),
            Fixed.Roots(("PackageA", "1.0.0")));

    private static ResolutionResult ResolveDiamond(InMemorySnapshot? snapshot = null) =>
        Resolve(snapshot ?? Load(T09Fixture), TestRequirements.Roots(("PackageA", "*")).Build(), Fixed.Roots(("PackageA", "1.0.0")));

    private static ResolutionResult ResolveT11(IReadOnlyDictionary<PackageId, PackageVersion>? pins = null, InMemorySnapshot? snapshot = null) =>
        Resolve(
            snapshot ?? Load(T11Fixture),
            TestRequirements.Roots(("PackageA", "*")).Build(),
            Fixed.Roots(("PackageA", "1.0.0")),
            pins);

    private static ResolutionResult ResolveT13(string rootVersionOfA, string rootVersionOfB = "1.0.0") =>
        Resolve(
            Load(T13Fixture),
            TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*")).Build(),
            Fixed.Roots(("PackageA", rootVersionOfA), ("PackageB", rootVersionOfB)));

    private static ResolutionResult ResolveSpec64(IReadOnlyDictionary<PackageId, PackageVersion>? pins = null) =>
        Resolve(
            NaturalResolutionScenarios.Spec64Example().Build(),
            TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)"), ("C", "[2.0.0,)")).Build(),
            Fixed.Roots(("A", "1.0.0")),
            pins);

    private static (ConstraintStatus Status, string? Version) StatusOf(ResolutionResult result, string id)
    {
        var evaluation = Assert.Single(result.ConstraintEvaluations, evaluation => evaluation.Constraint.TargetId.Equals(Id(id)));
        return (evaluation.Status, evaluation.Version?.ToString());
    }

    private static PackageSource SourceOf(ResolutionResult result, string id) =>
        Assert.Single(result.Graph!.Packages, package => package.Id.Equals(Id(id))).Identity.Source;
}
