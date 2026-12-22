using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// T14 (ТЗ §13): циклы зависимостей и повторные состояния — «поиск завершается с корректной диагностикой, без
/// зависания»; ТЗ §6.2: циклы, повторные состояния и неполные метаданные обрабатываются явно.
/// </summary>
/// <remarks>
/// <para>Доброкачественный цикл имеет неподвижную точку и разрешается; расходящийся (Hazards) — нет, и это доказанный
/// исход <c>NoFixedPoint</c>; осцилляция при существующей неподвижной точке решается полным поиском. Свойства самих
/// фикстур проверяет <see cref="NaiveCycleOracle"/> — наивный пересчёт и перебор неподвижных точек по данным фикстуры,
/// чтобы T14 не оказался сценарием, на котором сошлась бы и наивная реализация.</para>
/// <para>Цикл, который стандартный restore отклонит (NU1108: менее двух членов — roots или pins), в полученном графе —
/// нарушение правила 7; цикл с двумя и более закреплёнными членами допустим (план, D14).</para>
/// </remarks>
public sealed class DependencyCycleTests
{
    private const string BenignFixture = "t14-benign-cycle.json";
    private const string DivergentFixture = "t14-divergent-cycle.json";
    private const string FixedPointFixture = "t14-cycle-with-fixed-point.json";
    private const string TwoFixedPointsFixture = "t14-two-fixed-points.json";
    private const string ResolvedVsUnresolvedFixture = "t14-resolved-vs-unresolved.json";

    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    // ---- Фикстуры действительно создают описанную ситуацию: проверка наивным пересчётом и перебором ----

    [Fact]
    public void T14_Divergent_fixture_has_no_fixed_point_and_the_naive_iteration_never_settles()
    {
        var system = NaiveCycleOracle.Read(Load(DivergentFixture), "PackageX", Version("1.0.0"), "PackageA", "PackageB");

        // Наивная реализация «минимум пересечения активных диапазонов на каждой итерации» зацикливается — ни одно
        // состояние траектории не является неподвижной точкой, и она возвращается к уже виденному состоянию.
        var trajectory = NaiveCycleOracle.Trajectory(system, 12);
        Assert.All(trajectory, state => Assert.False(NaiveCycleOracle.Step(system, state).SameAs(state), state.ToString()));
        Assert.NotEqual(trajectory.Count, trajectory.Select(static state => state.ToString()).Distinct().Count());

        // Неподвижной точки нет ни в какой комбинации значений — доказанный отказ единственно возможен.
        Assert.Empty(NaiveCycleOracle.FixedPoints(system));
    }

    [Fact]
    public void T14_Divergent_fixture_trajectory_repeats_with_period_four()
    {
        var system = NaiveCycleOracle.Read(Load(DivergentFixture), "PackageX", Version("1.0.0"), "PackageA", "PackageB");

        Assert.Equal(
            [
                "PackageA=1.0.0",
                "PackageA=1.0.0, PackageB=1.0.0",
                "PackageA=2.0.0, PackageB=1.0.0",
                "PackageA=2.0.0, PackageB=2.0.0",
                "PackageA=1.0.0, PackageB=2.0.0",
                "PackageA=1.0.0, PackageB=1.0.0",
            ],
            NaiveCycleOracle.Trajectory(system, 6).Select(static state => state.ToString()));
    }

    [Fact]
    public void T14_Oscillating_fixture_with_a_fixed_point_really_oscillates()
    {
        // Наивный пересчёт не находит ни одного состояния-неподвижной точки за 12 шагов (период 4), хотя она есть.
        var system = NaiveCycleOracle.Read(Load(FixedPointFixture), "PackageX", Version("1.0.0"), "PackageA", "PackageB");

        Assert.All(NaiveCycleOracle.Trajectory(system, 12), state => Assert.False(NaiveCycleOracle.Step(system, state).SameAs(state), state.ToString()));
    }

    [Fact]
    public void T14_Oscillating_fixture_with_a_fixed_point_has_exactly_that_point()
    {
        var system = NaiveCycleOracle.Read(Load(FixedPointFixture), "PackageX", Version("1.0.0"), "PackageA", "PackageB");

        Assert.Equal(["PackageA=3.0.0, PackageB=3.0.0"], NaiveCycleOracle.FixedPoints(system).Select(static state => state.ToString()));
    }

    [Fact]
    public void T14_Two_fixed_points_fixture_has_exactly_two_fully_resolved_fixed_points()
    {
        var system = NaiveCycleOracle.Read(Load(TwoFixedPointsFixture), "PackageX", Version("1.0.0"), "PackageA", "PackageB");

        Assert.Equal(
            ["PackageA=1.0.0, PackageB=2.0.0", "PackageA=2.0.0, PackageB=1.0.0"],
            NaiveCycleOracle.FixedPoints(system).Select(static state => state.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void T14_Resolved_vs_unresolved_fixture_has_a_resolved_and_an_unresolved_fixed_point()
    {
        // Две неподвижные точки: разрешённая {A 2.0.0, B 2.0.0} и {A 1.0.0, B неразрешён} (диапазон B от A 1.0.0
        // не пересекается с диапазоном B от root) — результат обязан быть первой.
        var system = NaiveCycleOracle.Read(Load(ResolvedVsUnresolvedFixture), "PackageX", Version("1.0.0"), "PackageA", "PackageB");

        Assert.Equal(
            ["PackageA=1.0.0, PackageB=неразрешён", "PackageA=2.0.0, PackageB=2.0.0"],
            NaiveCycleOracle.FixedPoints(system).Select(static state => state.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void T14_Benign_fixture_has_a_single_fixed_point()
    {
        var system = NaiveCycleOracle.Read(Load(BenignFixture), "PackageX", Version("1.0.0"), "PackageA", "PackageB");

        Assert.Equal(["PackageA=1.0.0, PackageB=1.0.0"], NaiveCycleOracle.FixedPoints(system).Select(static state => state.ToString()));
    }

    // ---- Доброкачественный цикл: неподвижная точка есть, граф строится ----

    [Fact]
    public void T14_Benign_cycle_converges_to_the_minimum_versions()
    {
        var result = ResolveCycle(Load(BenignFixture));

        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "1.0.0"), ("PackageX", "1.0.0")], Assignments(result));
    }

    [Fact]
    public void T14_Benign_cycle_converges_in_three_synchronous_steps()
    {
        // S0 = {X}; S1 = {X, A 1.0.0}; S2 = {X, A 1.0.0, B 1.0.0}; S3 = S2.
        var result = ResolveCycle(Load(BenignFixture));

        Assert.Equal(3, result.Iterations);
    }

    [Fact]
    public void T14_Benign_cycle_without_two_fixed_members_is_reported_as_rejected_by_restore()
    {
        var result = ResolveCycle(Load(BenignFixture));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((GraphRule.NoSilentConflictBypass, ViolationKind.DependencyCycleDetected, "PackageA"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.DependencyCycle), (violation.Diagnostic!.Severity, violation.Diagnostic.Code));
        Assert.Contains("NU1108", violation.Message);
    }

    [Fact]
    public void T14_Benign_cycle_is_listed_among_the_dependency_cycles()
    {
        var result = ResolveCycle(Load(BenignFixture));

        Assert.Equal([["PackageA", "PackageB"]], Cycles(result));
    }

    [Fact]
    public void T14_Cycle_with_two_roots_inside_is_accepted_by_restore()
    {
        var result = ResolveTwoRootCycle();

        Assert.IsType<ResolutionOutcome.Converged>(result.Outcome);
        Assert.Empty(result.Violations);
        Assert.Equal([["A", "B"]], Cycles(result));
    }

    [Fact]
    public void T14_Accepted_cycle_is_an_informational_diagnostic()
    {
        var result = ResolveTwoRootCycle();

        var info = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticSeverity.Info, DiagnosticCode.DependencyCycle), (info.Severity, info.Code));
    }

    [Fact]
    public void T14_Cycle_with_a_root_and_a_pin_inside_is_accepted_by_restore()
    {
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
                .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("A", "*")).Build(),
            Fixed.Roots(("A", "1.0.0")),
            Fixed.Pins(("B", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void T14_Cycle_with_a_single_pin_inside_is_still_rejected_by_restore()
    {
        // Один закреплённый член — restore отклоняет цикл (NU1108): нужно не менее двух roots или pins среди членов.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
                .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")),
            Fixed.Pins(("B", "1.0.0")));

        Assert.Equal(ViolationKind.DependencyCycleDetected, Assert.Single(result.Violations).Kind);
    }

    [Fact]
    public void T14_Three_cycle_with_a_single_root_is_rejected_and_listed_in_edge_order()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("T1", p => p.Version("1.0.0", v => v.DependsOn("T2", "[1.0.0,)")))
            .Package("T2", p => p.Version("1.0.0", v => v.DependsOn("T3", "[1.0.0,)")))
            .Package("T3", p => p.Version("1.0.0", v => v.DependsOn("T1", "[1.0.0,)")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("T1", "*")).Build(), Fixed.Roots(("T1", "1.0.0")));

        Assert.Equal([("T1", "1.0.0"), ("T2", "1.0.0"), ("T3", "1.0.0")], Assignments(result));
        Assert.Equal([["T1", "T2", "T3"]], Cycles(result));
        Assert.Equal(ViolationKind.DependencyCycleDetected, Assert.Single(result.Violations).Kind);
    }

    [Fact]
    public void T14_Three_cycle_with_two_roots_is_accepted_by_restore()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("T1", p => p.Version("1.0.0", v => v.DependsOn("T2", "[1.0.0,)")))
            .Package("T2", p => p.Version("1.0.0", v => v.DependsOn("T3", "[1.0.0,)")))
            .Package("T3", p => p.Version("1.0.0", v => v.DependsOn("T1", "[1.0.0,)")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("T1", "*"), ("T2", "*")).Build(), Fixed.Roots(("T1", "1.0.0"), ("T2", "1.0.0")));

        Assert.Equal([("T1", "1.0.0"), ("T2", "1.0.0"), ("T3", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    // ---- Расходящийся цикл: неподвижной точки нет — доказанный исход с диагностикой, без зависания ----

    [Fact]
    public void T14_Divergent_cycle_ends_with_NoFixedPoint_instead_of_hanging()
    {
        var result = ResolveCycle(Load(DivergentFixture));

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Null(result.Graph);
    }

    [Fact]
    public void T14_Divergent_cycle_stops_after_six_synchronous_steps_when_the_state_repeats()
    {
        // S1 = {A 1.0.0}; S2 = {A 1.0.0, B 1.0.0}; S3 = {A 2.0.0, B 1.0.0}; S4 = {A 2.0.0, B 2.0.0}; S5 = {A 1.0.0, B 2.0.0};
        // S6 = S2 — повтор.
        var result = ResolveCycle(Load(DivergentFixture));

        Assert.Equal(6, result.Iterations);
    }

    [Fact]
    public void T14_Divergent_cycle_reports_the_dependency_cycle_and_the_repeated_states()
    {
        var outcome = Assert.IsType<ResolutionOutcome.NoFixedPoint>(ResolveCycle(Load(DivergentFixture)).Outcome);

        Assert.Equal(["PackageA", "PackageB"], outcome.Oscillation.Cycle.Select(static id => id.Value));
        Assert.Equal(
            [
                "PackageA=1.0.0, PackageB=1.0.0",
                "PackageA=2.0.0, PackageB=1.0.0",
                "PackageA=2.0.0, PackageB=2.0.0",
                "PackageA=1.0.0, PackageB=2.0.0",
            ],
            outcome.Oscillation.States.Select(static state => state.ToString()));
    }

    [Fact]
    public void T14_NoFixedPoint_diagnostic_names_the_cycle_the_repeated_states_the_root_and_the_TFM()
    {
        var result = ResolveCycle(Load(DivergentFixture));

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.DependencyCycle), (diagnostic.Severity, diagnostic.Code));
        Assert.Equal(
            [
                "PackageB [1.0.0, ) — зависимость PackageA 1.0.0 (nuget.org)",
                "PackageA [2.0.0, ) — зависимость PackageB 1.0.0 (nuget.org)",
                "Естественного графа нет: естественный выбор зацикливается по циклу PackageA → PackageB → PackageA.",
                "Затронутые roots: PackageX.",
                "Повторяющиеся состояния: PackageA=1.0.0, PackageB=1.0.0 | PackageA=2.0.0, PackageB=1.0.0 | PackageA=2.0.0, PackageB=2.0.0 | PackageA=1.0.0, PackageB=2.0.0.",
                "Разрешение невозможно для net8.0.",
            ],
            diagnostic.Message.Split('\n'));
    }

    [Fact]
    public void T14_Repeated_states_that_differ_only_by_reachability_are_printed_differently()
    {
        // Период: {A 1.0.0} → {A 1.0.0, C 2.0.0} → {A неразрешён, C 2.0.0} → {A неразрешён} → снова первый:
        // C то появляется, то исчезает — состояния обязаны различаться в записи.
        var result = ResolveEscapeCycle(static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked));

        var outcome = Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        Assert.Equal(
            ["A=1.0.0", "A=1.0.0, C=2.0.0", "A=неразрешён, C=2.0.0", "A=неразрешён"],
            outcome.Oscillation.States.Select(static state => state.ToString()));
    }

    [Fact]
    public void T14_NoFixedPoint_with_complete_data_reports_no_incompleteness_and_no_graph_parts()
    {
        var result = ResolveCycle(Load(DivergentFixture));

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Empty(result.Incompleteness);
        Assert.Empty(result.Exclusions);
        Assert.Empty(result.Violations);
        Assert.Empty(result.ActiveConstraints);
        Assert.Empty(result.DependencyCycles);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    public void T14_Ring_of_divergent_packages_terminates_with_NoFixedPoint(int size)
    {
        // Кольцо из size пакетов обобщает расходящийся цикл; полный перебор конечен (4^size комбинаций).
        var result = Resolve(
            NaturalResolutionScenarios.DivergentRing(size).Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.True(result.FixedPointProbes <= (int)Math.Pow(4, size));
    }

    [Fact]
    public void T14_Self_dependency_without_a_stable_version_is_proven_to_have_no_fixed_point()
    {
        // R → A ≥ 1.0.0; A 1.0.0 → A ≥ 2.0.0; A 2.0.0 → A ≥ 3.0.0: 1.0.0 → 2.0.0 → неразрешён → 1.0.0 → …
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)")).Version("2.0.0", v => v.DependsOn("A", "[3.0.0,)")))
                .Build(),
            TestRequirements.Roots(("R", "*")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        var outcome = Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Equal(["A"], outcome.Oscillation.Cycle.Select(static id => id.Value));
        Assert.Equal(4, result.Iterations);
    }

    // ---- Осцилляция без цикла зависимостей в повторившемся состоянии: цикл не выдумывается ----

    [Fact]
    public void T14_Repeated_state_without_a_dependency_cycle_does_not_invent_one()
    {
        // X → P0 [1.0.0,3.0.0); P0 1.0.0 → P0 [2.0.0,), P1 [3.0.0,); P0 2.0.0 → P1 [3.0.0,); P0 3.0.0 без зависимостей;
        // P1: 1.0.0, 2.0.0. Траектория: {P0 1.0.0, P1 неразрешён} → {P0 2.0.0, P1 неразрешён} → снова первая. В повторившемся
        // состоянии нет ни одного цикла зависимостей (P0 меняется из-за собственного ребра другой версии): неразрешённый
        // P1 — не цикл, и диагностика не должна его циклом называть.
        var result = Resolve(OscillationWithoutCycle().Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        var outcome = Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Empty(outcome.Oscillation.Cycle);
        Assert.Equal(["P0=2.0.0", "P0=1.0.0"], outcome.Oscillation.States.Select(static state => state.ToString()));
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal((DiagnosticCode.DependencyCycle, (PackageId?)null), (diagnostic.Code, diagnostic.Package));
        Assert.Contains("естественный выбор не приходит к неподвижной точке", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("по циклу", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Повторяющиеся состояния: P0=2.0.0 | P0=1.0.0.", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T14_Inconclusive_repeated_state_names_only_a_cycle_that_really_exists_in_it()
    {
        // Та же система с непроверенной P0 2.0.0: период — {P0 1.0.0} → {P0 неразрешён, P1 неразрешён} → снова {P0 1.0.0}.
        // В повторившемся состоянии есть настоящая петля P0 1.0.0 → P0 ≥ 2.0.0 — она и называется; неразрешённые узлы
        // циклом не объявляются.
        var result = Resolve(
            OscillationWithoutCycle(p0: static p => p.Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))).Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        var outcome = Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        Assert.Equal(["P0"], outcome.Oscillation.Cycle.Select(static id => id.Value));
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("естественный выбор зацикливается по циклу P0 → P0.", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(("P0", "2.0.0"), (Assert.Single(result.Incompleteness).Diagnostic.Package!.Value, result.Incompleteness[0].Diagnostic.Version!.Version.ToString()));
    }

    [Fact]
    public void T14_Probe_limit_diagnostic_names_the_cycle_only_when_the_repeated_state_has_one()
    {
        var requirements = TestRequirements.Roots(("X", "*")).Build();
        var roots = Fixed.Roots(("X", "1.0.0"));

        var withCycle = ResolveCycle(Load(DivergentFixture), options: new NaturalResolutionOptions(maxFixedPointProbes: 1));
        var withoutCycle = Resolve(OscillationWithoutCycle().Build(), requirements, roots, options: new NaturalResolutionOptions(maxFixedPointProbes: 1));

        Assert.Equal(DiagnosticCode.SearchLimitReached, Assert.Single(withCycle.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Code);
        Assert.Contains("Итерация зациклилась по циклу PackageA → PackageB.", Assert.Single(withCycle.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Message, StringComparison.Ordinal);
        var diagnostic = Assert.Single(withoutCycle.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(DiagnosticCode.SearchLimitReached, diagnostic.Code);
        Assert.Contains("Итерация зациклилась на повторяющихся состояниях; цикла зависимостей среди менявшихся пакетов нет.", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("по циклу", diagnostic.Message, StringComparison.Ordinal);
        Assert.Null(diagnostic.Package);
    }

    // ---- Осцилляция при существующей неподвижной точке: её находит только полный поиск ----

    [Fact]
    public void T14_Oscillation_with_an_existing_fixed_point_is_resolved_by_the_exact_search()
    {
        var result = ResolveCycle(Load(FixedPointFixture));

        Assert.Equal([("PackageA", "3.0.0"), ("PackageB", "3.0.0"), ("PackageX", "1.0.0")], Assignments(result));
        Assert.Equal(6, result.Iterations);
    }

    [Fact]
    public void T14_Resolved_fixed_point_of_a_rejected_cycle_still_reports_the_cycle()
    {
        var result = ResolveCycle(Load(FixedPointFixture));

        Assert.Equal(ViolationKind.DependencyCycleDetected, Assert.Single(result.Violations).Kind);
        Assert.Equal([["PackageA", "PackageB"]], Cycles(result));
    }

    [Fact]
    public void T14_Resolved_fixed_point_is_preferred_over_one_with_an_unresolved_node()
    {
        // Итерация даёт {A 1.0.0, B 2.0.0} → {A 2.0.0, B неразрешён} → …; из двух неподвижных точек полностью разрешена
        // только {A 2.0.0, B 2.0.0} — она и выбирается.
        var result = ResolveCycle(Load(ResolvedVsUnresolvedFixture));

        Assert.Equal([("PackageA", "2.0.0"), ("PackageB", "2.0.0"), ("PackageX", "1.0.0")], Assignments(result));
        Assert.Equal(3, result.Iterations);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void T14_System_with_two_fixed_points_takes_the_least_by_the_objective()
    {
        // Обе точки {A 1.0.0, B 2.0.0} и {A 2.0.0, B 1.0.0} разрешены и ацикличны; лексикон по ID выбирает первую.
        var result = ResolveCycle(Load(TwoFixedPointsFixture));

        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0"), ("PackageX", "1.0.0")], Assignments(result));
        Assert.Equal(3, result.Iterations);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void T14_Acyclic_fixed_point_is_preferred_over_a_cycle_restore_rejects()
    {
        var result = Resolve(
            NaturalResolutionScenarios.AcyclicVersusCycle().Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        Assert.Empty(result.DependencyCycles);
    }

    // ---- Сошедшийся результат фазы 1 с отклоняемым циклом — не окончательный: полный поиск ищет лучшую точку ----

    [Fact]
    public void T14_Converged_three_cycle_scenario_really_converges_and_has_exactly_two_fixed_points()
    {
        var system = NaiveCycleOracle.Read(NaturalResolutionScenarios.RejectedThreeCycleVersusTwoCycle().Build(), "X", Version("1.0.0"), "A", "B", "C");

        var trajectory = NaiveCycleOracle.Trajectory(system, 10);
        Assert.Equal("A=1.0.0, B=1.0.0, C=1.0.0", trajectory[^1].ToString());
        Assert.Equal(trajectory[^1].ToString(), trajectory[^2].ToString());
        Assert.Equal(
            ["A=1.0.0, B=1.0.0, C=1.0.0", "A=2.0.0, B=2.0.0"],
            NaiveCycleOracle.FixedPoints(system).Select(static state => state.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void T14_Converged_result_on_a_rejected_cycle_yields_to_the_fixed_point_with_fewer_rejected_nodes()
    {
        // Итерация сходится к {A 1.0.0, B 1.0.0, C 1.0.0} — цикл из трёх отклоняемых узлов; {A 2.0.0, B 2.0.0} —
        // цикл из двух — лучше по цели (число неразрешённых одинаково, узлов на отклоняемых циклах меньше).
        var result = Resolve(
            NaturalResolutionScenarios.RejectedThreeCycleVersusTwoCycle().Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "2.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Equal([["A", "B"]], Cycles(result));
    }

    [Fact]
    public void T14_Converged_result_on_a_rejected_cycle_took_four_synchronous_steps_and_keeps_the_cycle_violation()
    {
        // Синхронная итерация сошлась за четыре шага (S1 = A, S2 = A и B, S3 = A, B, C, S4 = S3); итог взят полным
        // поиском, а не этим сошедшимся состоянием.
        var result = Resolve(
            NaturalResolutionScenarios.RejectedThreeCycleVersusTwoCycle().Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal((4, ViolationKind.DependencyCycleDetected), (result.Iterations, Assert.Single(result.Violations).Kind));
    }

    // ---- Циклы внутри одной компоненты: петля и вложенный цикл оцениваются отдельно от «принятого» цикла ----
    // Restore отклоняет граф (NU1108), если хоть один простой цикл — петля или содержит менее двух roots/pins, даже
    // когда первый найденный путь компоненты выглядит принятым. Поэтому число узлов на отклоняемых циклах (цель
    // фазы 2) считается по всем простым циклам, а не по одному пути на компоненту.

    [Fact]
    public void T14_Self_loop_inside_a_two_root_cycle_is_rejected_and_named_as_a_loop()
    {
        // A → B → A с двумя roots — принятый цикл; петля B → B — восстановление отклоняет (NU1108: B → B).
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
                .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("B", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("A", "*"), ("B", "*")).Build(),
            Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyCycleDetected, "B"), (violation.Kind, violation.Package!.Value));
        Assert.Contains("B → B: петля", violation.Message, StringComparison.Ordinal);
        Assert.Equal([["A", "B"], ["B"]], Cycles(result));
        // Принятый цикл по-прежнему назван справкой, но утверждение «restore принимает» относится только к нему.
        var info = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Info);
        Assert.Contains("A → B → A: не менее двух членов", info.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T14_Self_loop_inside_a_three_cycle_with_root_and_pin_is_rejected()
    {
        // Контроль того же правила: трёхцикл с root и pin без петли restore принимает; с петлёй T3 → T3 — отклоняет.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("T1", p => p.Version("1.0.0", v => v.DependsOn("T2", "[1.0.0,)")))
            .Package("T2", p => p.Version("1.0.0", v => v.DependsOn("T3", "[1.0.0,)")))
            .Package("T3", p => p.Version("1.0.0", v => v.DependsOn("T1", "[1.0.0,)").DependsOn("T3", "[1.0.0,)")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("T1", "*")).Build(), Fixed.Roots(("T1", "1.0.0")), Fixed.Pins(("T2", "1.0.0")));

        Assert.Equal([("T1", "1.0.0"), ("T2", "1.0.0"), ("T3", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal(("T3", true), (violation.Package!.Value, violation.Message.Contains("петля", StringComparison.Ordinal)));
        Assert.Equal([["T1", "T2", "T3"], ["T3"]], Cycles(result));
    }

    [Theory]
    [InlineData("R1", "R2", "Z1", "Z2")]
    [InlineData("R1", "R2", "A", "B")]
    public void T14_Nested_cycle_without_fixed_members_inside_an_accepted_cycle_is_rejected(string first, string second, string nested1, string nested2)
    {
        // R1 → R2 → R1 — два roots, restore принимает; вложенный в ту же компоненту Z1 → Z2 → Z1 не содержит ни одного
        // закреплённого члена — restore отклоняет граф (NU1108: R1 → Z1 → Z2 → Z1). Порядок ID вложенного цикла
        // относительно корней не должен влиять на вывод.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package(first, p => p.Version("1.0.0", v => v.DependsOn(second, "[1.0.0,)").DependsOn(nested1, "[1.0.0,)")))
            .Package(second, p => p.Version("1.0.0", v => v.DependsOn(first, "[1.0.0,)")))
            .Package(nested1, p => p.Version("1.0.0", v => v.DependsOn(nested2, "[1.0.0,)")))
            .Package(nested2, p => p.Version("1.0.0", v => v.DependsOn(nested1, "[1.0.0,)").DependsOn(first, "[1.0.0,)")))
            .Build();
        var requirements = TestRequirements.Roots((first, "*"), (second, "*")).Build();
        var roots = Fixed.Roots((first, "1.0.0"), (second, "1.0.0"));

        var result = Resolve(snapshot, requirements, roots);

        Assert.Equal(4, result.Graph!.Packages.Count);
        Assert.All(result.Violations, static violation => Assert.Equal(ViolationKind.DependencyCycleDetected, violation.Kind));
        Assert.Contains(result.Violations, violation => violation.Message.Contains($"{nested1} → {nested2} → {nested1}", StringComparison.Ordinal));
        Assert.Contains(result.Violations, violation => violation.Message.Contains($"{first} → {nested1} → {nested2} → {first}", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Info && diagnostic.Message.Contains(nested1, StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Info && diagnostic.Message.Contains($"{first} → {second} → {first}", StringComparison.Ordinal));
        Assert.False(Resolver(snapshot).Validate(result.Graph, requirements, roots).IsValid);
    }

    [Fact]
    public void T14_Nested_cycle_with_a_single_fixed_member_inside_an_accepted_cycle_is_rejected()
    {
        // Root A + pin B: A → B → A принят; A → C → A содержит один закреплённый член — restore отклоняет.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
                .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Package("C", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("A", "*")).Build(),
            Fixed.Roots(("A", "1.0.0")),
            Fixed.Pins(("B", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyCycleDetected, "A → C → A"), (violation.Kind, violation.Message.Split(':')[0].Replace("Обнаружен цикл зависимостей ", string.Empty)));
    }

    [Fact]
    public void T14_Accepted_cycle_found_behind_a_self_loop_is_listed_once_around()
    {
        // A 1.0.0 → A, B; B 1.0.0 → A; roots A, B. Первый путь от A — петля A → A (отклоняемый); принятый цикл идёт
        // через ту же пару закреплённых членов, A → B → A, и печатается одним обходом — без повторного A в конце.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("B", "[1.0.0,)")))
                .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("A", "*"), ("B", "*")).Build(),
            Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0")));

        Assert.Equal([["A"], ["A", "B"]], Cycles(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal("A", violation.Package!.Value);
        Assert.Contains("A → A: петля", violation.Message, StringComparison.Ordinal);
        Assert.Equal(
            "Цикл зависимостей A → B → A: не менее двух членов закреплены как roots или pins — стандартный restore принимает такой цикл.",
            Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Info).Message);
    }

    [Fact]
    public void T14_Accepted_cycle_found_behind_a_rejected_sub_cycle_is_listed_once_around()
    {
        // X → P0, P1; P0 → X; P1 → X, P0; root X + pin P1. Первый путь от X — X → P0 → X (один закреплённый член,
        // отклоняемый); принятый цикл P1 → X → P1 находится через другую пару закреплённых членов.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)").DependsOn("P1", "[1.0.0,)")))
                .Package("P0", p => p.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
                .Package("P1", p => p.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)").DependsOn("P0", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")),
            Fixed.Pins(("P1", "1.0.0")));

        Assert.Equal([["P1", "X"], ["X", "P0"]], Cycles(result));
        var violation = Assert.Single(result.Violations);
        Assert.Contains("Обнаружен цикл зависимостей X → P0 → X:", violation.Message, StringComparison.Ordinal);
        Assert.Equal(
            "Цикл зависимостей P1 → X → P1: не менее двух членов закреплены как roots или pins — стандартный restore принимает такой цикл.",
            Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Info).Message);
    }

    [Fact]
    public void T14_Fixed_point_with_fewer_nodes_on_rejected_cycles_wins_over_one_with_a_hidden_longer_cycle()
    {
        // Две неподвижные точки: {P0 1.0.0, P1 1.0.0} — петля P0 и цикл P0 → P1 → P0 (два отклоняемых узла);
        // {P0 3.0.0, P1 1.0.0} — только петля P0 (один). Тривиальный путь [P0] не должен скрывать длинный цикл.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)").DependsOn("P1", "(,2.0.0)")))
                .Package("P0", p => p
                    .Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)").DependsOn("P1", "(,2.0.0)"))
                    .Version("3.0.0", v => v.DependsOn("P0", "[2.0.0,)")))
                .Package("P1", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("P0", "3.0.0"), ("P1", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal(("P0", true), (violation.Package!.Value, violation.Message.Contains("петля", StringComparison.Ordinal)));
        Assert.Equal([["P0"]], Cycles(result));
    }

    [Theory]
    [InlineData("C")]
    [InlineData("D")]
    public void T14_Self_loop_and_the_surrounding_cycle_count_all_their_nodes_in_the_objective(string dependent)
    {
        // {A 2.0.0, C 2.0.0}: петля A и цикл A → C → A — два отклоняемых узла; {A 1.0.0, C 2.0.0}: цикл A → C → A — тоже
        // два. По числу отклоняемых узлов точки равны, решает лексикон: A 1.0.0. Если считать только тривиальный путь
        // [A], первая точка выглядит лучше (один узел) — и выбирается ошибочно.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "*")))
                .Package("A", p => p
                    .Version("1.0.0", v => v.DependsOn(dependent, "[2.0.0,)"))
                    .Version("2.0.0", v => v.DependsOn("A", "[2.0.0]").DependsOn(dependent, "[2.0.0,)")))
                .Package(dependent, p => p.Version("2.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), (dependent, "2.0.0"), ("X", "1.0.0")], Assignments(result));
    }

    [Fact]
    public void T14_Nested_cycles_in_one_component_count_all_their_nodes_in_the_objective()
    {
        // {A 1.0.0, B 1.0.0, C 1.0.0}: циклы A → B → A и A → C → A — три отклоняемых узла; {A 2.0.0, B 2.0.0}: цикл
        // A → B → A — два. Первый найденный путь от A — всегда A → B → A: по одному пути на компоненту обе точки
        // выглядят равноценными и лексикон ошибочно берёт первую.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "*")))
                .Package("A", p => p
                    .Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)"))
                    .Version("2.0.0", v => v.DependsOn("B", "[2.0.0,)")))
                .Package("B", p => p
                    .Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)"))
                    .Version("2.0.0", v => v.DependsOn("A", "[2.0.0,)")))
                .Package("C", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "2.0.0"), ("X", "1.0.0")], Assignments(result));
    }

    [Fact]
    public void T14_Unresolved_nodes_outweigh_nodes_on_rejected_cycles_in_the_objective()
    {
        // Две неподвижные точки: {A 2.0.0, B 2.0.0} — разрешена, но с отклоняемым циклом A ↔ B; {A 1.0.0, B неразрешён} —
        // без цикла, но с неразрешённым узлом. Порядок компонентов цели (сначала неразрешённые, затем отклоняемые
        // циклы) здесь решает: выбирается первая.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("B", "[2.0.0,)")))
                .Package("A", p => p
                    .Version("1.0.0", v => v.DependsOn("B", "[1.0.0,2.0.0)"))
                    .Version("2.0.0", v => v.DependsOn("B", "[2.0.0,)")))
                .Package("B", p => p
                    .Version("1.0.0")
                    .Version("2.0.0", v => v.DependsOn("A", "[2.0.0,)")))
                .Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "2.0.0"), ("X", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyCycleDetected, "A → B → A"), (violation.Kind, violation.Message.Split(':')[0].Replace("Обнаружен цикл зависимостей ", string.Empty)));
    }


    [Fact]
    public void T14_Unverified_version_in_the_core_makes_the_absence_Inconclusive_not_NoFixedPoint()
    {
        var result = ResolveEscapeCycle(static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked));

        Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        Assert.Null(result.Graph);
        Assert.Equal(5, result.Iterations);
    }

    [Fact]
    public void T14_Inconclusive_reports_the_unverified_availability_as_blocking_the_proof()
    {
        var result = ResolveEscapeCycle(static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked));

        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, "C", "1.0.0"), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));
        Assert.True(gap.BlocksProof);
    }

    [Fact]
    public void T14_Inconclusive_diagnostic_says_not_confirmed_rather_than_impossible()
    {
        var result = ResolveEscapeCycle(static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked));

        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(DiagnosticCode.DependencyCycle, diagnostic.Code);
        Assert.Equal(
            [
                "Естественный граф не найден, а неполнота метаданных не позволяет доказать его отсутствие: естественный выбор не приходит к неподвижной точке.",
                "Затронутые roots: X.",
                "Повторяющиеся состояния: A=1.0.0 | A=1.0.0, C=2.0.0 | A=неразрешён, C=2.0.0 | A=неразрешён.",
                "Разрешение не подтверждено из-за неполноты метаданных для net8.0.",
            ],
            diagnostic.Message.Split('\n'));
    }

    [Fact]
    public void T14_Unverified_version_may_hide_an_acyclic_graph_which_is_found_once_it_is_available()
    {
        // С доступной C 1.0.0 итерация сходится к ациклическому графу {A 1.0.0, C 1.0.0} — вот почему Unknown не даёт NoFixedPoint.
        var result = ResolveEscapeCycle(static v => v.Available());

        Assert.Equal([("A", "1.0.0"), ("C", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Equal(3, result.Iterations);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void T14_Proven_unavailable_version_in_the_core_leaves_a_proven_NoFixedPoint()
    {
        var result = ResolveEscapeCycle(static v => v.Unavailable());

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Empty(result.Incompleteness);
        var exclusion = Assert.Single(result.Exclusions);
        Assert.Equal((DiagnosticCode.VersionUnavailable, "C", "1.0.0"), (exclusion.Code, exclusion.Package!.Value, exclusion.Version!.Version.ToString()));
    }

    [Fact]
    public void T14_Incomplete_index_of_a_package_in_the_core_makes_the_absence_Inconclusive()
    {
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(packageA: p => p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure)).Build();

        var result = ResolveCycle(snapshot);

        Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        Assert.Equal(
            (IncompletenessKind.VersionListIncomplete, "PackageA", MetadataUnavailableReason.TemporaryFailure),
            result.Incompleteness.Select(static gap => (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.MetadataReason)).Single());
    }

    [Fact]
    public void T14_Incomplete_index_of_the_root_alone_does_not_block_NoFixedPoint()
    {
        // Версия root задана извне: неполнота его собственного индекса — факт, но не препятствие доказательству. Факт
        // сообщается предупреждением, но не входит в Incompleteness: на результат «доказано при полной информации»
        // он повлиять не может и адресом для сбора не служит.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(packageX: p => p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure)).Build();

        var result = ResolveCycle(snapshot);

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Empty(result.Incompleteness);
        var warning = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning);
        Assert.Equal((DiagnosticCode.VersionListIncomplete, "PackageX", (string?)null), (warning.Code, warning.Package!.Value, warning.Version?.Version.ToString()));
    }

    [Fact]
    public void T14_Proven_NoFixedPoint_reports_unselectable_versions_only_as_warnings_not_as_incompleteness()
    {
        // Непроверенные версии, которые выбор заведомо не может взять (9.0.0 выше пригодной 2.0.0, проходящей те же
        // диапазоны; чужие версии root), — факты о данных: они остаются предупреждениями, но не Incompleteness с
        // BlocksProof/IsCollectable — иначе циклу «собрать недостающее» доставались бы лишние адреса.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(
            packageB: p => p.Version("9.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)),
            packageX: p => p.Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))).Build();

        var result = ResolveCycle(snapshot);

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Empty(result.Incompleteness);
        Assert.Equal(
            [("PackageB", "9.0.0"), ("PackageX", "2.0.0")],
            [.. result.Diagnostics
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning && diagnostic.Code == DiagnosticCode.AvailabilityUnknown)
                .Select(static diagnostic => (diagnostic.Package!.Value, diagnostic.Version!.Version.ToString()))]);
        Assert.EndsWith("Разрешение невозможно для net8.0.", Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T14_Inconclusive_lists_only_the_incompleteness_that_blocked_the_proof()
    {
        // Блокирует доказательство только непроверенная B 2.0.0; непроверенные X 2.0.0 (чужая версия root) и A 3.0.0
        // (перекрыта пригодной A 2.0.0) выбор взять не может — они предупреждения, а не адреса для сбора.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(
            packageA: p => p.Version("3.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)),
            packageB: p => p.Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)),
            packageX: p => p.Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))).Build();

        var result = ResolveCycle(snapshot);

        Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, "PackageB", "2.0.0"), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));
        Assert.True(gap.BlocksProof);
        // Все три факта сообщаются предупреждениями; в Incompleteness — только блокирующий.
        Assert.Equal(
            [("PackageA", "3.0.0"), ("PackageB", "2.0.0"), ("PackageX", "2.0.0")],
            [.. result.Diagnostics
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning && diagnostic.Code == DiagnosticCode.AvailabilityUnknown)
                .Select(static diagnostic => (diagnostic.Package!.Value, diagnostic.Version!.Version.ToString()))]);
    }

    [Fact]
    public void T14_Unverified_fact_of_the_root_version_blocks_the_proof_like_any_other()
    {
        // Исключены только индексы самих roots; непроверенная доступность их фиксированной версии — неполнота.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(
            packageX: p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))).Build();

        var result = ResolveCycle(snapshot);

        Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        Assert.Equal(
            (IncompletenessKind.AvailabilityUnknown, "PackageX", "1.0.0"),
            result.Incompleteness.Select(static gap => (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString())).Single());
    }

    [Fact]
    public void T14_Inconclusive_lists_incompleteness_of_every_touched_package()
    {
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(
            packageA: p => p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure),
            packageB: p => p.Version("2.0.0", static v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))).Build();

        var result = ResolveCycle(snapshot);

        Assert.Equal(
            [("PackageA", IncompletenessKind.VersionListIncomplete, (string?)null), ("PackageB", IncompletenessKind.CompatibilityUnverified, "2.0.0")],
            result.Incompleteness
                .Select(static gap => (gap.Diagnostic.Package!.Value, gap.Kind, gap.Diagnostic.Version?.Version.ToString()))
                .OrderBy(static gap => gap.Item1, StringComparer.Ordinal)
                .ToArray());
    }

    // ---- Какая неполнота блокирует доказательство: только та, что могла бы изменить выбор (ТЗ §9.4 п. 6, §9.5) ----

    [Theory]
    [InlineData("B9")]
    [InlineData("X2")]
    [InlineData("X1")]
    [InlineData("X0")]
    [InlineData("A3")]
    public void T14_Unverified_version_the_choice_could_never_take_does_not_block_NoFixedPoint(string unverified)
    {
        // Версии, которые выбор не возьмёт ни в одном состоянии: root зафиксирован на другой версии; версия выше
        // пригодной нижней, проходящей каждый применённый диапазон (минимум пересечения всегда возьмёт нижнюю).
        // Их непроверенность — факт о данных, но не препятствие доказательству.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(
            packageA: unverified == "A3" ? static p => p.Version("3.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)) : null,
            packageX: unverified switch
            {
                "X2" => static p => p.Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)),
                "X1" => static p => p.Version("1.0.1", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)),
                "X0" => static p => p.Version("0.9.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)),
                _ => null,
            },
            packageB: unverified == "B9" ? static p => p.Version("9.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)) : null).Build();

        var result = ResolveCycle(snapshot);

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.EndsWith("Разрешение невозможно для net8.0.", Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Message, StringComparison.Ordinal);
        // Сам факт непроверенности сообщается предупреждением, но не как Incompleteness: доказательству он не мешал.
        Assert.Empty(result.Incompleteness);
        Assert.Contains(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning && diagnostic.Code == DiagnosticCode.AvailabilityUnknown);
    }

    [Fact]
    public void T14_Unverified_version_the_choice_could_take_still_blocks_the_proof()
    {
        // Контроль: B 2.0.0 выбирается, когда действует только диапазон [2.0.0,) от A 2.0.0 (B 1.0.0 его не проходит) —
        // непроверенность такой версии блокирует: в возможном мире с ней неподвижная точка может найтись.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(
            packageB: static p => p.Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))).Build();

        var result = ResolveCycle(snapshot);

        Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        Assert.Equal(("PackageB", "2.0.0"), (Assert.Single(result.Incompleteness).Diagnostic.Package!.Value, result.Incompleteness[0].Diagnostic.Version!.Version.ToString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void T14_Root_version_absent_from_every_collected_index_blocks_the_proof_only_while_a_source_is_incomplete(bool incomplete)
    {
        // Root R зафиксирован на 9.0.0, в собранном индексе только 1.0.0. Индекс неполон: в несобранных данных версия
        // может быть, и её зависимости могли бы дать неподвижную точку — доказательства нет. Индекс полон: версии нет —
        // доказанный факт, под расходящимся циклом он ничего не меняет.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle().Package("R", p =>
        {
            p.Version("1.0.0");
            if (incomplete)
            {
                p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.SourceAccessDenied, "service index");
            }
        }).Build();

        var result = Resolve(
            snapshot,
            TestRequirements.Roots(("PackageX", "*"), ("R", "*")).Build(),
            Fixed.Roots(("PackageX", "1.0.0"), ("R", "9.0.0")));

        if (incomplete)
        {
            Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
            Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        }

        var gapOfR = result.Incompleteness.Where(gap => gap.Diagnostic.Package!.Value == "R").ToArray();
        if (incomplete)
        {
            Assert.Equal(IncompletenessKind.VersionListIncomplete, Assert.Single(gapOfR).Kind);
        }
        else
        {
            Assert.Empty(gapOfR);
        }
    }

    // ---- Pin вне циклической компоненты переживает точный поиск ----

    [Fact]
    public void T14_Pin_outside_the_cyclic_component_keeps_its_version_through_the_exact_search()
    {
        // Фаза 1 сходится на отклоняемом трёхцикле, фаза 2 перебирает значения компоненты {A, B, C}; Q лежит вне её
        // (DAG-компонента), и его pin обязан сохраниться — иначе финальная проверка F(S) = S отбросит все кандидаты
        // и получится ложное доказанное отсутствие.
        var result = Resolve(
            NaturalResolutionScenarios.RejectedThreeCycleVersusTwoCycle().Package("Q", p => p.Versions("1.0.0", "2.0.0")).Package("X2", p => p.Version("1.0.0", v => v.DependsOn("Q", "[1.0.0,)"))).Build(),
            TestRequirements.Roots(("X", "*"), ("X2", "*")).Build(),
            Fixed.Roots(("X", "1.0.0"), ("X2", "1.0.0")),
            Fixed.Pins(("Q", "2.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "2.0.0"), ("Q", "2.0.0"), ("X", "1.0.0"), ("X2", "1.0.0")], Assignments(result));
        Assert.True(result.FixedPointProbes > 0, "фаза 2 должна была запуститься");
        Assert.Equal([("2.0.0", FixedVersionKind.Pin)], Fixations(result, "Q"));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyCycleDetected, "A"), (violation.Kind, violation.Package!.Value));
    }

    [Fact]
    public void T14_Unreachable_pin_is_never_read_on_the_exact_search_path_either()
    {
        // Свойство «метаданные за недостижимым pin не читаются» — и на пути фазы 2: потенциальный граф строится,
        // но очередь в нём идёт только от roots, pin сам по себе вершиной не становится.
        var snapshot = NaturalResolutionScenarios.RejectedThreeCycleVersusTwoCycle()
            .Package("P", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")), Fixed.Pins(("P", "1.0.0")));

        Assert.True(result.FixedPointProbes > 0, "фаза 2 должна была запуститься");
        Assert.Equal(["A", "B", "X"], Ids(result));
        Assert.Equal("P", Assert.Single(result.UnreachablePins).Value);
        Assert.False(snapshot.Calls.WasRequested(Id("P")));
    }

    [Fact]
    public void T14_Cycle_diagnostic_lists_the_affected_roots_in_id_order_whatever_the_declaration_order()
    {
        // Два root ведут в расходящийся цикл (X1 → A, X2 → B); объявлены в обратном порядке — порядок в строке «Затронутые roots» всё равно по ID.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("X1", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("X2", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")).Version("2.0.0", v => v.DependsOn("B", "[2.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)")).Version("2.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("X2", "*"), ("X1", "*")).Build(), Fixed.Roots(("X2", "1.0.0"), ("X1", "1.0.0")));

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("Затронутые roots: X1, X2.", diagnostic.Message, StringComparison.Ordinal);
    }

    // ---- Пределы: неопределённость, ничего не утверждающая (ТЗ §12 SearchLimitReached) ----

    [Fact]
    public void T14_Iteration_limit_is_LimitReached_that_claims_nothing()
    {
        var result = ResolveCycle(Load(DivergentFixture), options: new NaturalResolutionOptions(maxIterations: 1));

        var limit = Assert.IsType<ResolutionOutcome.LimitReached>(result.Outcome);
        Assert.Equal((LimitKind.Iterations, 1, (Oscillation?)null), (limit.Kind, limit.Limit, limit.Oscillation));
        Assert.Null(result.Graph);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.SearchLimitReached), (diagnostic.Severity, diagnostic.Code));
        Assert.DoesNotContain("Разрешение невозможно", diagnostic.Message);
    }

    [Fact]
    public void T14_Iteration_limit_reports_incompleteness_and_exclusions_of_the_packages_the_trajectory_reached()
    {
        // Предел итераций срабатывает до построения потенциального графа; ID, прочитанные траекторией, всё равно
        // объясняются: неполнота A (индекс) и B 2.0.0 (assets) — в Incompleteness, недоступная версия — в Exclusions.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(
            packageA: p => p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure).Version("0.5.0", static v => v.Unavailable(404)),
            packageB: p => p.Version("2.0.0", static v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))).Build();

        var result = ResolveCycle(snapshot, options: new NaturalResolutionOptions(maxIterations: 2));

        Assert.Equal((LimitKind.Iterations, 2), (Assert.IsType<ResolutionOutcome.LimitReached>(result.Outcome).Kind, result.Iterations));
        Assert.Equal(
            [("PackageA", IncompletenessKind.VersionListIncomplete), ("PackageB", IncompletenessKind.CompatibilityUnverified)],
            [.. result.Incompleteness.Select(static gap => (gap.Diagnostic.Package!.Value, gap.Kind))]);
        var exclusion = Assert.Single(result.Exclusions);
        Assert.Equal(("PackageA", "0.5.0", DiagnosticCode.VersionUnavailable), (exclusion.Package!.Value, exclusion.Version!.Version.ToString(), exclusion.Code));
    }

    [Fact]
    public void T14_Iteration_limit_keeps_the_outcome_diagnostic_as_the_only_error()
    {
        // Неполнота и исключения — предупреждения; сообщение исхода (SearchLimitReached) остаётся единственной ошибкой.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle(packageA: static p => p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure)).Build();

        var result = ResolveCycle(snapshot, options: new NaturalResolutionOptions(maxIterations: 1));

        Assert.Equal(DiagnosticCode.SearchLimitReached, Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Code);
        Assert.All(result.Diagnostics.Where(static diagnostic => diagnostic.Severity != DiagnosticSeverity.Error), static diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
    }

    [Fact]
    public void T14_Probe_limit_is_LimitReached_without_claiming_absence_or_incompleteness()
    {
        // Неподвижная точка {A 3.0.0, B 3.0.0} существует, но одна проба её не находит: ни NoFixedPoint, ни Inconclusive.
        var result = ResolveCycle(Load(FixedPointFixture), options: new NaturalResolutionOptions(maxFixedPointProbes: 1));

        var limit = Assert.IsType<ResolutionOutcome.LimitReached>(result.Outcome);
        Assert.Equal((LimitKind.FixedPointProbes, 1), (limit.Kind, limit.Limit));
        Assert.NotNull(limit.Oscillation);
        Assert.Equal(1, result.FixedPointProbes);
        Assert.Null(result.Graph);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T14_Large_cyclic_component_stops_at_the_probe_limit_instead_of_hanging()
    {
        // 4^6 = 4096 комбинаций значений; отсечение по частичному назначению сокращает перебор этого кольца до
        // немногих десятков проверок, и предел ниже этого числа останавливает его на десятой.
        var result = Resolve(
            NaturalResolutionScenarios.DivergentRing(6).Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")),
            options: new NaturalResolutionOptions(maxFixedPointProbes: 10));

        var limit = Assert.IsType<ResolutionOutcome.LimitReached>(result.Outcome);
        Assert.Equal(LimitKind.FixedPointProbes, limit.Kind);
        Assert.Equal(10, result.FixedPointProbes);
        Assert.Null(result.Graph);
    }

    // ---- Отсечение по частичному назначению: циклическая компонента с десятками версий не вырождается в предел ----

    [Theory]
    [InlineData(5, 8)]
    [InlineData(6, 10)]
    [InlineData(8, 30)]
    public void T14_Ring_with_dozens_of_versions_per_package_is_resolved_well_under_the_probe_limit(int size, int versions)
    {
        // Произведение доменов (versions + 2)^size многократно превышает предел проб в 100 000. Узел, все родители
        // которого определены, имеет единственное значение — шаг по ним; поэтому кольцо перебирается за линейное
        // число проверок и наименьшая неподвижная точка (все 1.0.0) находится, а не объявляется пределом.
        var result = Resolve(Ring(size, versions).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        (string Id, string Version)[] expected = [.. Enumerable.Range(0, size).Select(i => ($"P{i}", "1.0.0")), ("X", "1.0.0")];
        Assert.Equal(expected, Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal(ViolationKind.DependencyCycleDetected, violation.Kind);
        Assert.True(result.FixedPointProbes < 1000, $"проверок: {result.FixedPointProbes}");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(20)]
    public void T14_Partial_assignment_pruning_cuts_the_not_reached_value_of_a_pending_node(int size)
    {
        // Первому в порядке исключения узлу кольца P0 родитель P(size−1) ещё не назначен («ожидаемый»), поэтому P0
        // перебирается всем доменом. Значение «не достигнут» отбрасывается частичной проверкой сразу: X объявляет P0, и
        // такое значение не исправить никаким продолжением. Без этого отсечения каждое значение P0 ведёт в цепочку из
        // size − 1 однозначно назначаемых узлов — 4·size проверок вместо 3·size + 1.
        var result = Resolve(
            NaturalResolutionScenarios.DivergentRing(size).Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.InRange(result.FixedPointProbes, 1, (3 * size) + 2);
    }

    [Theory]
    [InlineData(10, 3)]
    [InlineData(20, 3)]
    public void T14_Partial_assignment_pruning_cuts_values_below_the_known_minimum_of_a_pending_node(int size, int firstVersions)
    {
        // X → P0 ≥ 3.0.0, у P0 версии 1.0.0 … firstVersions.0.0, у остальных узлов кольца — по 1.0.0. Известный диапазон P0
        // даёт минимум 3.0.0: значения ниже него (и «не достигнут») отбрасываются частичной проверкой сразу — шаг P0 не
        // ниже этого минимума, какие бы диапазоны ни добавил ожидаемый родитель P(size−1). Без отсечения перебирается
        // весь домен P0, (firstVersions + 2)·size проверок вместо (firstVersions − 1)·size + 3.
        var builder = new SnapshotBuilder("net8.0").Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[3.0.0,)")));
        for (var i = 0; i < size; i++)
        {
            var next = $"P{(i + 1) % size}";
            builder.Package($"P{i}", p =>
            {
                for (var k = 1; k <= (i == 0 ? firstVersions : 1); k++)
                {
                    p.Version($"{k}.0.0", v => v.DependsOn(next, "[1.0.0,)"));
                }
            });
        }

        var result = Resolve(builder.Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        (string Id, string Version)[] expected = [("P0", "3.0.0"), .. Enumerable.Range(1, size - 1).Select(i => ($"P{i}", "1.0.0")), ("X", "1.0.0")];
        Assert.Equal(expected.OrderBy(static item => item.Id, StringComparer.Ordinal), Assignments(result));
        Assert.Equal(ViolationKind.DependencyCycleDetected, Assert.Single(result.Violations).Kind);
        Assert.InRange(result.FixedPointProbes, 1, ((firstVersions - 1) * size) + 4);
    }

    [Theory]
    [InlineData(3, 6)]
    [InlineData(5, 10)]
    public void T14_Partial_assignment_pruning_cuts_a_value_that_contradicts_the_step_of_an_earlier_node(int chain, int versions)
    {
        // X → A; A → B, C1; B 1.0.0 → A ≥ 1.0.0; B ≥ 2.0.0 → A ≥ 2.0.0; A → C1 → … → Ck → B; у A только 1.0.0. Порядок
        // исключения: A (родитель B ещё ожидаемый), B (родитель Ck ожидаемый), затем C1…Ck — однозначно. Когда B
        // назначено, все родители A определены и её шаг известен полностью: с B ≥ 2.0.0 он даёт «неразрешён», а A = 1.0.0 —
        // значение B отбрасывается сразу, а не после однозначного назначения C1…Ck. Без этого отсечения каждое такое
        // значение B стоит k + 1 проверку вместо одной: при k = 5, V = 10 — 142 проверки вместо 82.
        var result = Resolve(EarlierNodeStep(chain, versions).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0")], Assignments(result).Where(static item => item.Id is "A" or "B").Select(static item => (item.Id, item.Version)).OrderBy(static item => item.Id, StringComparer.Ordinal));
        Assert.Equal(ViolationKind.DependencyCycleDetected, Assert.Single(result.Violations).Kind);
        Assert.InRange(result.FixedPointProbes, 1, (2 * versions) + (versions * chain) + (2 * chain) + 10);
    }

    [Theory]
    [InlineData(3, 6)]
    [InlineData(5, 10)]
    public void T14_Partial_assignment_pruning_cuts_a_reached_value_of_a_node_that_nobody_declares(int chain, int versions)
    {
        // X → Z, X → B; Z 2.0.0 → A, но выбирается Z 1.0.0 — ребра в A нет; A → B; B 1.0.0 → A, D1; B ≥ 2.0.0 → D1;
        // B → D1 → … → Dk → B. Порядок исключения: A (родитель B ожидаемый), B (родитель Dk ожидаемый), затем D1…Dk.
        // A назначено значение, хотя на тот момент никто ребра в A не объявлял. Когда B назначено, все родители A
        // определены: B ≥ 2.0.0 (и «неразрешён») A не объявляет — достигнутое A не исправить никаким продолжением, и
        // значение B отбрасывается сразу. Без этого отсечения каждое такое B ведёт к назначению D1…Dk: при k = 5, V = 10 —
        // 194 проверки вместо 94.
        var result = Resolve(NobodyDeclares(chain, versions).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0"), ("Z", "1.0.0")], Assignments(result).Where(static item => item.Id is "A" or "B" or "Z").Select(static item => (item.Id, item.Version)).OrderBy(static item => item.Id, StringComparer.Ordinal));
        Assert.Equal(ViolationKind.DependencyCycleDetected, Assert.Single(result.Violations).Kind);
        Assert.InRange(result.FixedPointProbes, 1, (3 * versions) + (versions * chain) + (3 * chain) + 12);
    }

    [Fact]
    public void T14_Acyclic_fixed_point_is_found_among_hundreds_of_versions_of_a_cyclic_pair()
    {
        // A и B — по 400 версий; без отсечения полный перебор 402² = 161 604 проверок превышал предел, и существующая
        // ациклическая неподвижная точка {A 2.0.0, B 1.0.0} не возвращалась вовсе.
        var result = Resolve(AcyclicVersusCycle(400).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        Assert.True(result.FixedPointProbes < 5000, $"проверок: {result.FixedPointProbes}");
    }

    // ---- Помощники ----

    private static InMemorySnapshot Load(string fileName) => RepositoryFixtures.Load(fileName).Snapshot;

    private static ResolutionResult ResolveCycle(InMemorySnapshot snapshot, IReadOnlyDictionary<PackageId, PackageVersion>? pins = null, NaturalResolutionOptions? options = null) =>
        Resolve(snapshot, TestRequirements.Roots(("PackageX", "*")).Build(), Fixed.Roots(("PackageX", "1.0.0")), pins, options: options);

    // X → A ≥ 1.0.0; A 1.0.0 → B ≥ 1.0.0, C1 ≥ 1.0.0; B 1.0.0 → A ≥ 1.0.0; B v ≥ 2.0.0 → A ≥ 2.0.0;
    // C1 → C2 → … → Ck → B (все 1.0.0). Неподвижная точка — все 1.0.0 (цикл A ↔ B без закреплённых членов).
    private static SnapshotBuilder EarlierNodeStep(int chain, int versions)
    {
        var builder = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C1", "[1.0.0,)")))
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)"));
                for (var v = 2; v <= versions; v++)
                {
                    p.Version($"{v}.0.0", v2 => v2.DependsOn("A", "[2.0.0,)"));
                }
            });
        return WithChain(builder, "C", "B", chain);
    }

    // X → Z ≥ 1.0.0, B ≥ 1.0.0; Z: 1.0.0 без зависимостей, 2.0.0 → A ≥ 1.0.0 (выбирается 1.0.0 — ребра в A нет);
    // A 1.0.0 → B ≥ 1.0.0; B 1.0.0 → A ≥ 1.0.0, D1 ≥ 1.0.0; B v ≥ 2.0.0 → D1 ≥ 1.0.0; D1 → D2 → … → Dk → B (все 1.0.0).
    private static SnapshotBuilder NobodyDeclares(int chain, int versions)
    {
        var builder = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("Z", "[1.0.0,)").DependsOn("B", "[1.0.0,)")))
            .Package("Z", p => p.Version("1.0.0").Version("2.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("D1", "[1.0.0,)"));
                for (var v = 2; v <= versions; v++)
                {
                    p.Version($"{v}.0.0", v2 => v2.DependsOn("D1", "[1.0.0,)"));
                }
            });
        return WithChain(builder, "D", "B", chain);
    }

    // Цепочка prefix1 → prefix2 → … → prefixk → last из версий 1.0.0 (родитель первого узла цепочки уже описан).
    private static SnapshotBuilder WithChain(SnapshotBuilder builder, string prefix, string last, int chain)
    {
        for (var i = 1; i <= chain; i++)
        {
            var next = i == chain ? last : $"{prefix}{i + 1}";
            builder.Package($"{prefix}{i}", p => p.Version("1.0.0", v => v.DependsOn(next, "[1.0.0,)")));
        }

        return builder;
    }

    // Кольцо из size пакетов с versions версиями у каждого: X → P0 ≥ 1.0.0; каждая версия P_i k.0.0 → P(i+1 mod size) ≥ 1.0.0.
    private static SnapshotBuilder Ring(int size, int versions)
    {
        var builder = new SnapshotBuilder("net8.0").Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)")));
        for (var i = 0; i < size; i++)
        {
            var next = $"P{(i + 1) % size}";
            builder.Package($"P{i}", p =>
            {
                for (var k = 1; k <= versions; k++)
                {
                    p.Version($"{k}.0.0", v => v.DependsOn(next, "[1.0.0,)"));
                }
            });
        }

        return builder;
    }

    // «Ациклическая точка против отклоняемого цикла» с versions версиями у A и B (не ниже 2): A 1.0.0 → B ≥ 2.0.0,
    // остальные без зависимостей; B 1.0.0 → A ≥ 2.0.0; B ≥ 2.0.0 → A ≥ 1.0.0.
    private static SnapshotBuilder AcyclicVersusCycle(int versions) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("B", "[1.0.0,)")))
            .Package("A", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("B", "[2.0.0,)"));
                for (var k = 2; k <= versions; k++)
                {
                    p.Version($"{k}.0.0");
                }
            })
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)"));
                for (var k = 2; k <= versions; k++)
                {
                    p.Version($"{k}.0.0", v => v.DependsOn("A", "[1.0.0,)"));
                }
            });

    /// <summary>
    /// Осцилляция без цикла зависимостей в повторившемся состоянии: X → P0 [1.0.0,3.0.0); P0 1.0.0 → P0 [2.0.0,), P1 [3.0.0,);
    /// P0 2.0.0 → P1 [3.0.0,); P0 3.0.0 без зависимостей; P1: 1.0.0, 2.0.0.
    /// </summary>
    private static SnapshotBuilder OscillationWithoutCycle(Action<PackageBuilder>? p0 = null) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,3.0.0)")))
            .Package("P0", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("P0", "[2.0.0,)").DependsOn("P1", "[3.0.0,)"))
                    .Version("2.0.0", v => v.DependsOn("P1", "[3.0.0,)"))
                    .Version("3.0.0");
                p0?.Invoke(p);
            })
            .Package("P1", p => p.Versions("1.0.0", "2.0.0"));

    // A ↔ B, оба — roots с версией 1.0.0: цикл с двумя закреплёнными членами.
    private static ResolutionResult ResolveTwoRootCycle() =>
        Resolve(
            new SnapshotBuilder("net8.0")
                .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
                .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Build(),
            TestRequirements.Roots(("A", "*"), ("B", "*")).Build(),
            Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0")));

    private static ResolutionResult ResolveEscapeCycle(Action<VersionBuilder> escapeVersion) =>
        Resolve(
            NaturalResolutionScenarios.EscapeCycle(escapeVersion).Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));
}
