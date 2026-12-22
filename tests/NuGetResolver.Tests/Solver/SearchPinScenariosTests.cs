using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;
using static NuGetResolver.Tests.Solver.SearchScenarioHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Сценарии условных ограничений и дополнительных pins (задача 3; ТЗ §6.3 — таблица условных ограничений, §6.4 —
/// пересчёт и минимизация pins, §10.2 — перебор pins): T05, T06, T07, T08, T10 (альтернатива), T11, T12, пример §6.4
/// и pin на достижимую зависимость без пользовательского constraint. Ожидания читаются в ТЗ, а не в устройстве движка;
/// числа оценок состояний — точные для случаев 0–1 и верхние оценки для остальных.
/// </summary>
/// <remarks>
/// Общий закон каждого сценария (ТЗ §6.2): сначала определяется фактическая (естественная) версия, затем проверяется
/// constraint; constraint никогда не подмешивается к естественному выбору. Pin ставится на минимальную доступную версию,
/// дающую допустимый граф, и только тогда, когда естественная версия нарушает требование.
/// </remarks>
public sealed class SearchPinScenariosTests
{
    private const string T05Fixture = "t05-constraint-satisfied-naturally.json";
    private const string T06Fixture = SearchFixtureScenarios.T06Fixture;
    private const string T07Fixture = SearchFixtureScenarios.T07Fixture;
    private const string T08Fixture = SearchFixtureScenarios.T08Fixture;
    private const string T11Fixture = "t11-pin-b-changes-graph.json";
    private const string T12Fixture = SearchFixtureScenarios.T12Fixture;
    private const string T14PinPairFixture = SearchFixtureScenarios.T14PinPairFixture;

    private const string ProvenVerdict = "Разрешение невозможно для net8.0.";

    private const string UnprovenVerdict = "Разрешение не подтверждено из-за неполноты метаданных для net8.0.";

    /// <summary>
    /// Все сценарии этой задачи, в которых находится решение с pins: имя, репозиторий (файл фикстуры или билдер
    /// <see cref="SearchFixtureScenarios"/>), единственный root с диапазоном <c>*</c>, constraints «ID=диапазон» через «;»
    /// и признак разрешающей политики prerelease.
    /// </summary>
    public static IEnumerable<object?[]> PinScenarios() =>
    [
        ["T06", T06Fixture, "A", "C=[2.10.0,)", false],
        ["T07", T07Fixture, "A", "C=[2.10.0,)", false],
        ["T08", T08Fixture, "A", "C=[2.10.0]", false],
        ["T10", "T10Alternative", "A", "", false],
        ["T11", T11Fixture, "PackageA", "PackageB=[2.0.0,);PackageD=[2.0.0,)", false],
        ["T12", T12Fixture, "A", "B=[2.0.0,);C=[2.0.0,)", false],
        ["T14", T14PinPairFixture, "A", "P=[2.0.0]", false],
        ["T14", "t14-benign-cycle.json", "PackageX", "", false],
        ["T14", "t14-divergent-cycle.json", "PackageX", "", false],
        ["T14", "t14-cycle-with-fixed-point.json", "PackageX", "", false],
        ["—", "PinSpelling", "A", "PackageC=[2.0.0,)", false],
        ["T16", "PrereleasePin", "A", "C=[2.5.0-rc,)", true],
    ];

    private static InMemorySnapshot SnapshotOf(string source) => source switch
    {
        "T10Alternative" => SearchFixtureScenarios.T10(withAlternative: true).Build(),
        "PinSpelling" => SearchFixtureScenarios.PinSpelling().Build(),
        "PrereleasePin" => SearchFixtureScenarios.PrereleasePin().Build(),
        _ => RepositoryFixtures.Load(source).Snapshot,
    };

    private static (InMemorySnapshot Snapshot, TestRequirementsBuilder Requirements) Scenario(string source, string root, string constraints) =>
        (
            SnapshotOf(source),
            TestRequirements.Roots((root, "*")).Constraints([.. constraints.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(ParseConstraint)])
        );

    private static (string Id, string Range) ParseConstraint(string item)
    {
        var separator = item.IndexOf('=');
        return (item[..separator], item[(separator + 1)..]);
    }

    // ---- T05 / ТЗ §6.3 строка 2: C естественно разрешился в 3.0.0, constraint C ≥ 2.0.0 — никакого pin ----

    private static TestRequirementsBuilder SatisfiedNaturally() =>
        TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageC", "[2.0.0,)"));

    [Fact]
    public void T05_SatisfiedNaturally_NoPin()
    {
        var result = Search(T05Fixture, SatisfiedNaturally());

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageA", "1.0.0")], CatalogOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 0, RankSum: 0), result.Score);
    }

    [Fact]
    public void T05_SatisfiedNaturally_NoPinAddedDiagnostic()
    {
        var result = Search(T05Fixture, SatisfiedNaturally());

        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.PinAdded);
    }

    [Fact]
    public void T05_SatisfiedNaturally_ConstraintIsEvaluatedAsSatisfied()
    {
        var result = Search(T05Fixture, SatisfiedNaturally());

        Assert.Equal(("PackageC", ConstraintStatus.Satisfied, "3.0.0"), ConstraintOn(result, "PackageC"));
    }

    [Fact]
    public void T05_SatisfiedNaturally_EvaluatesOneState()
    {
        var result = Search(T05Fixture, SatisfiedNaturally());

        Assert.Equal(1, result.Statistics.StatesEvaluated);
    }

    // ---- T06 / ТЗ §6.3 строка 3: C естественно 2.0.0, constraint C ≥ 2.10.0 — pin на 2.10.0 ----

    private static TestRequirementsBuilder MinimumAtLeast210() =>
        TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"));

    [Fact]
    public void T06_TransitiveBelowConstraint_PinAtMinimumRequiredVersion()
    {
        var result = Search(T06Fixture, MinimumAtLeast210());

        // ТЗ §13 T06: «Транзитивный C=2.0.0, требуется C≥2.10.0 — дополнительный pin C=2.10.0»: минимальная версия,
        // удовлетворяющая ограничению, а не самая свежая из допустимых (2.11.0); остальное — как в естественном графе.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("C", "2.10.0")], CatalogOf(result));
        Assert.Equal([("A", "1.0.0"), ("C", "2.10.0")], GraphOf(result));
    }

    [Fact]
    public void T06_PinIsJustifiedByTheUserConstraint()
    {
        var result = Search(T06Fixture, MinimumAtLeast210());

        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.UserConstraint, true), (pin.Justification.Kind, pin.Justification.Proven));
        var without = Assert.Single(pin.Justification.WithoutPin);
        Assert.Equal((ViolationKind.ConstraintViolated, "C"), (without.Kind, without.Package!.Value));
    }

    [Fact]
    public void T06_PinAddedDiagnosticIsInfoAboutThePinnedPackage()
    {
        var result = Search(T06Fixture, MinimumAtLeast210());

        var pin = ThePin(result);
        var diagnostic = pin.Justification.Diagnostic;
        Assert.Equal((DiagnosticCode.PinAdded, DiagnosticSeverity.Info), (diagnostic.Code, diagnostic.Severity));
        Assert.Equal(pin.Id, diagnostic.Package);
        Assert.Contains(diagnostic, result.Diagnostics);
    }

    [Fact]
    public void T06_PinAddedDiagnosticCarriesTheUserConstraint()
    {
        var result = Search(T06Fixture, MinimumAtLeast210());

        Assert.Equal([("[2.10.0, )", RequirementsSection.Constraints)], RangesOf(ThePin(result).Justification.Diagnostic));
    }

    [Fact]
    public void T06_ConstraintIsEvaluatedAsPinned()
    {
        var result = Search(T06Fixture, MinimumAtLeast210());

        Assert.Equal(("C", ConstraintStatus.Pinned, "2.10.0"), ConstraintOn(result, "C"));
    }

    [Fact]
    public void T06_IsResolvedWithinFewEvaluations()
    {
        var result = Search(T06Fixture, MinimumAtLeast210());

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 4);
    }

    // ---- T07 / ТЗ §6.3 строка 4: требуемая минимальная версия отсутствует — следующая минимальная допустимая ----

    [Fact]
    public void T07_MissingMinimumTakesNextAdmissibleVersion()
    {
        // Версии 2.10.0 нет в репозитории; следующая минимальная допустимая — 2.11.0.
        var result = Search(T07Fixture, MinimumAtLeast210());

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("C", "2.11.0")], CatalogOf(result));
    }

    [Fact]
    public void T07_NextAdmissibleIsTheVersionThatGivesAValidGraph()
    {
        // 2.10.0 подтверждённо недоступна; 2.11.0 доступна, но тянет E ≥ 5.0.0, пригодной версии которого нет; 2.12.0
        // без зависимостей. «Минимальная доступная версия, удовлетворяющая ограничениям и дающая допустимый граф» — 2.12.0.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p
                .Version("2.0.0")
                .Version("2.10.0", static v => v.Unavailable(404))
                .Version("2.11.0", static v => v.DependsOn("E", "[5.0.0,)"))
                .Version("2.12.0"))
            .Package("E", p => p.Version("1.0.0"))
            .Build();

        var result = Search(snapshot, MinimumAtLeast210());

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("C", "2.12.0")], CatalogOf(result));
    }

    [Fact]
    public void T07_NoAdmissibleVersion_IsProvenConflict()
    {
        // Родитель требует C [2.0.0,2.5.0): пересечение с constraint C ≥ 2.10.0 пусто (2.10.0 > 2.5.0), других версий
        // родителя и пакета нет.
        var result = Search(SearchFixtureScenarios.T07(conflict: true).Build(), MinimumAtLeast210());

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.Empty(result.Incompleteness);
        Assert.Empty(result.Catalog);
    }

    [Fact]
    public void T07_NoAdmissibleVersion_ConflictNamesConstraintAndParentRange()
    {
        var result = Search(SearchFixtureScenarios.T07(conflict: true).Build(), MinimumAtLeast210());

        // ТЗ §6.3 строка 7 — «диагностика обоих диапазонов», §12 — источник каждого и итог.
        AssertConflict(result, "C [2.10.0, ) — requirements.json (constraints)", "C [2.0.0, 2.5.0) — зависимость A 1.0.0", ProvenVerdict);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(410)]
    public void T07_UnavailableMinimumTakesTheNextAdmissibleVersion(int httpStatus)
    {
        // ТЗ §9.5: package-level 403/404/410 — версия исключается как подтверждённо недоступная; рассматриваются другие.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p
                .Version("2.0.0")
                .Version("2.10.0", v => v.Unavailable(httpStatus))
                .Version("2.11.0"))
            .Build();

        var result = Search(snapshot, MinimumAtLeast210());

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("C", "2.11.0")], CatalogOf(result));
    }

    [Fact]
    public void T07_TfmIncompatibleMinimum_IsSkippedForTheNextAdmissibleVersion()
    {
        // ТЗ §10.2 п. 2: несовместимые с TFM версии исключаются из доменов — pin C 2.10.0 (только lib/net472) невозможен.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p
                .Version("2.0.0")
                .Version("2.10.0", static v => v.Lib("net472"))
                .Version("2.11.0"))
            .Build();

        var result = Search(snapshot, MinimumAtLeast210());

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("C", "2.11.0")], CatalogOf(result));
    }

    [Fact]
    public void T07_NoVersionInsideConstraintAndParentRange_IsProvenConflict()
    {
        // Диапазоны пересекаются ([2.10.0,3.0.0) лежит в [2.0.0,)), но в пересечении нет ни одной версии, а pin C 3.0.0
        // вне ограничения. Подтверждённое отсутствие — не неполнота метаданных.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p.Versions("2.0.0", "3.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,3.0.0)")));

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.Empty(result.Incompleteness);
    }

    // ---- T08 / ТЗ §6.3 строка 5: C естественно 3.0.0, требуется строго 2.10.0 — альтернативный граф, без downgrade ----

    private static TestRequirementsBuilder Exactly210(string rootRange) =>
        TestRequirements.Roots(("A", rootRange)).Constraints(("C", "[2.10.0]"));

    [Fact]
    public void T08_ConflictingUpperBound_AlternativeParentVersionIsChosen()
    {
        // A 5.0.0 → C ≥ 3.0.0 и A 4.0.0 → C [2.0.0,2.5.0) несовместимы с C = 2.10.0; A 3.0.0 → C [2.0.0,3.0.0) совместима.
        var result = Search(T08Fixture, Exactly210("*"));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "3.0.0"), ("C", "2.10.0")], CatalogOf(result));
    }

    [Fact]
    public void T08_AlternativeParentVersion_IsRankedBelowTheConflictingOnes()
    {
        var result = Search(T08Fixture, Exactly210("*"));

        // ТЗ §7: свежесть root считается до межпакетных конфликтов — 5.0.0 и 4.0.0 остаются в рангах, выбранная 3.0.0 — ранг 2.
        Assert.Equal([("A", "3.0.0", 2)], RootsOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 1, RankSum: 2), result.Score);
    }

    [Fact]
    public void T08_AlternativeParentVersion_IsFoundWithinFewEvaluations()
    {
        var result = Search(T08Fixture, Exactly210("*"));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 6);
    }

    [Fact]
    public void T08_ExactVersionBelowNatural_NoInvalidDowngrade()
    {
        // A 5.0.0: C естественно 3.0.0, требуется строго 2.10.0. Pin C 2.10.0 нарушил бы ребро C ≥ 3.0.0 —
        // «Не добавлять недопустимый downgrade».
        var result = Search(T08Fixture, Exactly210("[5.0.0]"));

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.Empty(result.Catalog);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T08_ExactVersionBelowNatural_ConflictNamesConstraintAndParentRange()
    {
        var result = Search(T08Fixture, Exactly210("[5.0.0]"));

        AssertConflict(result, "C [2.10.0, 2.10.0] — requirements.json (constraints)", "C [3.0.0, ) — зависимость A 5.0.0", ProvenVerdict);
    }

    [Fact]
    public void T08_WithoutAlternativeParentVersion_IsUnsatisfiable()
    {
        // Остаются A 5.0.0 (C ≥ 3.0.0) и A 4.0.0 (C [2.0.0,2.5.0)): обе несовместимы с C = 2.10.0.
        var result = Search(SearchFixtureScenarios.T08(withAlternative: false).Build(), Exactly210("*"));

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T08_WithoutAlternativeParentVersion_ConflictsExplainEveryParentVersion()
    {
        var result = Search(SearchFixtureScenarios.T08(withAlternative: false).Build(), Exactly210("*"));

        AssertConflict(result, "C [2.10.0, 2.10.0] — requirements.json (constraints)", "C [2.0.0, 2.5.0) — зависимость A 4.0.0", ProvenVerdict);
        AssertConflict(result, "C [2.10.0, 2.10.0] — requirements.json (constraints)", "C [3.0.0, ) — зависимость A 5.0.0", ProvenVerdict);
    }

    [Fact]
    public void T08_WithoutAlternativeParentVersion_EndsWithinFewEvaluations()
    {
        var result = Search(SearchFixtureScenarios.T08(withAlternative: false).Build(), Exactly210("*"));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 4);
    }

    // ---- T08 / ТЗ §6.3 строка 6: родитель требует C [2.0.0,2.5.0), constraint C ≥ 2.10.0 — другая версия родителя или конфликт ----

    [Theory]
    [InlineData("[2.10.0]")]
    [InlineData("[2.10.0,)")]
    public void T08_Spec63Row6_ParentUpperBoundDisjointFromConstraint_ReportsEmptyIntersection(string constraint)
    {
        // 2.10.0 > 2.5.0 по NuGet: в пересечении диапазонов нет ни одной версии, а других версий родителя нет — конфликт.
        var result = Search(T08Fixture, TestRequirements.Roots(("A", "[4.0.0]")).Constraints(("C", constraint)));

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Empty(result.Incompleteness);
    }

    [Theory]
    [InlineData("[2.10.0]", "[2.10.0, 2.10.0]")]
    [InlineData("[2.10.0,)", "[2.10.0, )")]
    public void T08_Spec63Row6_ConflictIsTheExampleOfSection12(string constraint, string printed)
    {
        // ТЗ §12, пример диагностики конфликта: диапазон requirements.json, диапазон родителя, «No intersecting versions;
        // PackageB constrained to [4.0.0]» — вывод с фиксацией родителя, — и итог для TFM.
        var result = Search(T08Fixture, TestRequirements.Roots(("A", "[4.0.0]")).Constraints(("C", constraint)));

        AssertConflict(
            result,
            $"C {printed} — requirements.json (constraints)",
            "C [2.0.0, 2.5.0) — зависимость A 4.0.0",
            "Пересечение диапазонов пусто; A зафиксирован как root на версии 4.0.0.",
            ProvenVerdict);
    }

    [Fact]
    public void T08_Spec63Row6_AnotherParentVersionIsChosen()
    {
        // A 5.0.0 → C ≥ 3.0.0: C естественно 3.0.0 удовлетворяет и ребру, и constraint ≥ 2.10.0 — без pin-а.
        var result = Search(T08Fixture, TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "5.0.0")], CatalogOf(result));
        Assert.Equal(("C", ConstraintStatus.Satisfied, "3.0.0"), ConstraintOn(result, "C"));
    }

    // ---- T10: ромб — pin на достижимую зависимость без пользовательского constraint ----

    private static TestRequirementsBuilder RootA() => TestRequirements.Roots(("A", "*"));

    [Fact]
    public void PinWithoutUserConstraint_RequiresProvenNecessity()
    {
        // Ромб с альтернативой: pin B 2.0.0 (→ D [2.0.0,)) снимает конфликт B ↔ C на D; без pin-а D не имеет версии
        // в пересечении [1.0.0,2.0.0) ∩ [2.0.0,) — необходимость доказана нарушением, а не желанием обновить B.
        var result = Search(SearchFixtureScenarios.T10(withAlternative: true).Build(), RootA());

        Assert.Equal([("B", "2.0.0")], PinsOf(result));
        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.DependencyConflict, true), (pin.Justification.Kind, pin.Justification.Proven));
        var without = Assert.Single(pin.Justification.WithoutPin);
        Assert.Equal((ViolationKind.DependencyTargetMissing, "D"), (without.Kind, without.Package!.Value));
    }

    [Fact]
    public void PinWithoutUserConstraint_IsExplainedInDiagnostics()
    {
        // ТЗ §6.3: такие pins «должны объясняться в отчёте» — диагностика PinAdded о самом пакете.
        var result = Search(SearchFixtureScenarios.T10(withAlternative: true).Build(), RootA());

        var pin = ThePin(result);
        var diagnostic = pin.Justification.Diagnostic;
        Assert.Equal((DiagnosticCode.PinAdded, DiagnosticSeverity.Info), (diagnostic.Code, diagnostic.Severity));
        Assert.Equal("B", diagnostic.Package!.Value);
        Assert.Contains(diagnostic, result.Diagnostics);
    }

    [Fact]
    public void PinWithoutUserConstraint_DiagnosticCarriesNoUserRange()
    {
        var result = Search(SearchFixtureScenarios.T10(withAlternative: true).Build(), RootA());

        Assert.Empty(ThePin(result).Justification.Diagnostic.Constraints);
    }

    [Fact]
    public void PinOnlyToUpgradeTransitivePackage_IsNotAdded()
    {
        // ТЗ §6.3: «Не добавлять pins исключительно ради обновления обычных транзитивных пакетов»: у C есть 2.0.0,
        // но никто её не требует — естественная 1.0.0 остаётся при обеих стратегиях.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var minimal = Search(snapshot, RootA().Optimization(OptimizationStrategy.Minimal));
        var latest = Search(snapshot, RootA().Optimization(OptimizationStrategy.Latest));

        Assert.Equal([("A", "1.0.0")], CatalogOf(minimal));
        Assert.Equal([("A", "1.0.0")], CatalogOf(latest));
        Assert.Equal([("A", "1.0.0"), ("C", "1.0.0")], GraphOf(latest));
    }

    // ---- T11: изменение pin B меняет зависимости C/D — старые ограничения отзываются, недостижимые пакеты удаляются ----

    private static TestRequirementsBuilder PinBAndD() =>
        TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageB", "[2.0.0,)"), ("PackageD", "[2.0.0,)"));

    [Fact]
    public void T11_ChangingPinChangesGraph_AndWithdrawsTheStalePackage()
    {
        var result = Search(T11Fixture, PinBAndD());

        // B 2.0.0 тянет D вместо C: C покидает граф, каталог содержит A и два pins.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0"), ("PackageD", "2.0.0")], CatalogOf(result));
        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0"), ("PackageD", "2.0.0")], GraphOf(result));
    }

    [Fact]
    public void T11_ChangingPinChangesGraph_NoActiveConstraintOnTheWithdrawnPackage()
    {
        var result = Search(T11Fixture, PinBAndD());

        Assert.DoesNotContain(result.ActiveConstraints, static constraint => constraint.TargetId.Equals(Id("PackageC")));
    }

    [Fact]
    public void T11_UnreachablePinNeverAppears()
    {
        // Ограничение только на B: после pin-а B 2.0.0 пакет D возникает естественно в 1.0.0, C недостижим — pins только там,
        // где требуется (ТЗ §6.1 п. 6: «pin сам по себе не должен создавать новую корневую зависимость»).
        var result = Search(T11Fixture, TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageB", "[2.0.0,)")));

        Assert.Equal([("PackageB", "2.0.0")], PinsOf(result));
        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0"), ("PackageD", "1.0.0")], GraphOf(result));
    }

    [Fact]
    public void T11_PinThatMakesTheConstrainedPackageReachable_CreatesANewViolation()
    {
        // B 2.0.0 тянет C 1.0.0 — единственную версию, нарушающую constraint C ≥ 2.0.0: допустимого графа нет
        // (набор активных ограничений не монотонен — ТЗ §6.4).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p =>
            {
                p.Version("1.0.0");
                p.Version("2.0.0", v => v.DependsOn("C", "[1.0.0,)"));
            })
            .Package("C", p => p.Version("1.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)"), ("C", "[2.0.0,)")));

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.Empty(result.Incompleteness);
        AssertConflict(result, "C [2.0.0, ) — requirements.json (constraints)", ProvenVerdict);
    }

    // ---- T12 / пример ТЗ §6.4: изменение pin B естественно устраняет нужду в pin C ----

    private static TestRequirementsBuilder ExampleOfSection64() =>
        TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)"), ("C", "[2.0.0,)"));

    [Fact]
    public void T12_PinBRemovesNeedForPinC()
    {
        var result = Search(T12Fixture, ExampleOfSection64());

        // ТЗ §6.4: «A и pin B 2.0.0 присутствуют в каталоге, C не пинится: после обновления B его ограничение
        // выполняется естественно» (B 2.0.0 → C ≥ 3.0.0).
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0")], CatalogOf(result));
        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0"), ("C", "3.0.0")], GraphOf(result));
    }

    [Fact]
    public void T12_PinBRemovesNeedForPinC_BothConstraintsHold()
    {
        var result = Search(T12Fixture, ExampleOfSection64());

        Assert.Equal(("B", ConstraintStatus.Pinned, "2.0.0"), ConstraintOn(result, "B"));
        Assert.Equal(("C", ConstraintStatus.Satisfied, "3.0.0"), ConstraintOn(result, "C"));
    }

    [Fact]
    public void T12_PinB_NecessityNamesBothViolatedConstraints()
    {
        var result = Search(T12Fixture, ExampleOfSection64());

        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.UserConstraint, true), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Equal(
            [(ViolationKind.ConstraintViolated, "B"), (ViolationKind.ConstraintViolated, "C")],
            pin.Justification.WithoutPin.Select(static violation => (violation.Kind, violation.Package!.Value)));
    }

    [Fact]
    public void T12_TwoPinCandidateIsReducedToNecessaryPins()
    {
        // {B 2.0.0, C 3.0.0} — допустимый граф, но pin C лишний: без него все требования выполнены, и набор активных
        // ограничений уже другой (ТЗ §6.4: «Удаление не обязано сохранять прежние транзитивные версии»).
        var snapshot = RepositoryFixtures.Load(T12Fixture).Snapshot;
        var twoPins = Resolve(snapshot, ExampleOfSection64().Build(), Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("B", "2.0.0"), ("C", "3.0.0")));
        Assert.IsType<ResolutionOutcome.Converged>(twoPins.Outcome);
        Assert.Empty(twoPins.Violations);

        var result = Search(snapshot, ExampleOfSection64());

        Assert.Equal([("B", "2.0.0")], PinsOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 1, RankSum: 0), result.Score);
    }

    [Fact]
    public void T12_PinIsPartOfTheSearchState_AndTheGraphIsRecomputedForEachState()
    {
        // ТЗ §10.2 п. 6: «После каждого изменения учитывать новый граф». (A, {B 2.0.0}) и (A, {C 2.0.0}) — разные
        // состояния с разными графами: без pin-а B нарушено ограничение B.
        var snapshot = RepositoryFixtures.Load(T12Fixture).Snapshot;
        var requirements = ExampleOfSection64().Build();
        var withB = Resolve(snapshot, requirements, Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("B", "2.0.0")));
        var withC = Resolve(snapshot, requirements, Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("C", "2.0.0")));
        Assert.Empty(withB.Violations);
        Assert.Contains(withC.Violations, static violation => violation.Kind == ViolationKind.ConstraintViolated && violation.Package!.Value == "B");

        var result = Search(snapshot, ExampleOfSection64());

        Assert.Equal([("B", "2.0.0")], PinsOf(result));
        Assert.True(result.Statistics.StatesEvaluated >= 3, $"оценено состояний: {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T12_IsResolvedWithinFewEvaluations()
    {
        var result = Search(T12Fixture, ExampleOfSection64());

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 6);
    }

    [Fact]
    public void T12_Spec64_WhenThePinnedParentNoLongerReachesThePackage_ItsConstraintBecomesAbsent()
    {
        // B 2.0.0 не зависит от C: C покидает граф, ограничение на него перестаёт действовать, pin C не возникает —
        // «присутствие constraint-only пакета — часть состояния поиска» (задача 3, п. 3).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"));
                p.Version("2.0.0");
            })
            .Package("C", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)"), ("C", "[2.0.0,)")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0")], CatalogOf(result));
        Assert.Equal(("C", ConstraintStatus.Absent, (string?)null), ConstraintOn(result, "C"));
    }

    /// <summary>
    /// Пара pins или один: A → X, Y, Z; D и E — по 1.0.0 и 2.0.0. Без pins диапазоны X 1.0.0 → D [1.0.0,2.0.0) и
    /// Y 1.0.0 → D [2.0.0,) не пересекаются. {X 2.0.0, Y 2.0.0} допустима (D 2.0.0, E 2.0.0), но удаление любого из двух
    /// по отдельности недопустимо — диапазоны на E перестают пересекаться, — а один pin X 1.5.0 допустим (D 2.0.0, E 1.0.0).
    /// Z 1.0.0 без зависимостей.
    /// </summary>
    private static SnapshotBuilder PairOrSinglePin() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)").DependsOn("Y", "[1.0.0,)").DependsOn("Z", "[1.0.0,)")))
            .Package("X", p => p
                .Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)").DependsOn("E", "[1.0.0,2.0.0)"))
                .Version("1.5.0", v => v.DependsOn("D", "[1.0.0,)").DependsOn("E", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.DependsOn("D", "[2.0.0,)").DependsOn("E", "[2.0.0,)")))
            .Package("Y", p => p
                .Version("1.0.0", v => v.DependsOn("D", "[2.0.0,)").DependsOn("E", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.DependsOn("D", "[1.0.0,3.0.0)").DependsOn("E", "[2.0.0,)")))
            .Package("Z", p => p.Version("1.0.0"))
            .Package("D", p => p.Versions("1.0.0", "2.0.0"))
            .Package("E", p => p.Versions("1.0.0", "2.0.0"));

    [Fact]
    public void T12_Spec64_PairOfPinsIsLocallyMinimal_RemovingEitherAloneFails()
    {
        // Предпосылка примера: {X 2.0.0, Y 2.0.0} допустима, а {X 2.0.0} и {Y 2.0.0} по отдельности — нет, поэтому
        // жадное удаление по одному pin-у эту пару не сокращает.
        var snapshot = PairOrSinglePin().Build();
        var requirements = RootA().Build();

        var pair = Resolve(snapshot, requirements, Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("X", "2.0.0"), ("Y", "2.0.0")));
        var onlyX = Resolve(snapshot, requirements, Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("X", "2.0.0")));
        var onlyY = Resolve(snapshot, requirements, Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("Y", "2.0.0")));

        Assert.IsType<ResolutionOutcome.Converged>(pair.Outcome);
        Assert.Empty(pair.Violations);
        Assert.NotEmpty(onlyX.Violations);
        Assert.NotEmpty(onlyY.Violations);
    }

    [Fact]
    public void T12_Spec64_GreedyRemovalIsOnlyLocallyMinimal_FullSearchFindsTheSinglePin()
    {
        // ТЗ §6.4: «Жадное удаление обеспечивает лишь локальную (по одному pin) минимальность, не глобальный минимум;
        // для заявления глобальной оптимальности нужен полный поиск». Оптимум — один pin X 1.5.0, а не пара.
        var result = Search(PairOrSinglePin().Build(), RootA());

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("X", "1.5.0")], PinsOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 1, RankSum: 0), result.Score);
    }

    [Fact]
    public void PinReason_UserConstraintTakesPriorityOverTheRejectedCycle()
    {
        // Без pin B нарушены и constraint B ≥ 2.0.0 (естественно 1.0.0), и цикл B ↔ C без закреплённых членов; причина —
        // пользовательское ограничение, обе потребности названы в нарушениях без pin-а.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"));
                p.Version("2.0.0");
            })
            .Package("C", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)")));

        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.UserConstraint, true), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Equal(
            [nameof(ViolationKind.ConstraintViolated), nameof(ViolationKind.DependencyCycleDetected)],
            pin.Justification.WithoutPin.Select(static violation => violation.Kind.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void PinReason_UserConstraintTakesPriorityOverTheDependencyConflict()
    {
        // Ромб: pin B 2.0.0 одновременно удовлетворяет constraint B ≥ 2.0.0 и снимает конфликт диапазонов на D.
        var result = Search(SearchFixtureScenarios.T10(withAlternative: true).Build(), TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)")));

        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.UserConstraint, true), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Equal(
            [nameof(ViolationKind.ConstraintViolated), nameof(ViolationKind.DependencyTargetMissing)],
            pin.Justification.WithoutPin.Select(static violation => violation.Kind.ToString()).Order(StringComparer.Ordinal));
    }

    // ---- T14: pin, делающий цикл приемлемым, — с обоснованием ----

    private static TestRequirementsBuilder ExactlyP2() =>
        TestRequirements.Roots(("A", "*")).Constraints(("P", "[2.0.0]"));

    [Fact]
    public void T14_PinMakingCycleAcceptable_PairOfPinsIsTheOnlySolution()
    {
        // A → Q; Q 1.0.0 → P ≥ 3.0.0, Q 2.0.0 → P ≥ 2.0.0; P 1.0.0 → Q [1.0.0,2.0.0), P 2.0.0 → Q ≥ 2.0.0. Restore с
        // центральным transitive pinning отклоняет цикл P ↔ Q, среди членов которого меньше двух roots/pins: только пара
        // pins P 2.0.0 и Q 2.0.0 одновременно удовлетворяет constraint P = 2.0.0 и принимается restore.
        var result = Search(T14PinPairFixture, ExactlyP2());

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("P", "2.0.0"), ("Q", "2.0.0")], CatalogOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 2, RankSum: 0), result.Score);
    }

    [Fact]
    public void T14_PinMakingCycleAcceptable_PinUnderUserConstraintIsJustifiedByTheCycle()
    {
        var result = Search(T14PinPairFixture, ExactlyP2());

        // Без pin P (при закреплённом Q 2.0.0) P разрешается естественно в 2.0.0 — constraint выполнен; pin нужен
        // потому, что оставшийся цикл P ↔ Q имеет лишь один закреплённый член и restore его отклоняет.
        var pin = Assert.Single(result.Catalog.OfType<CatalogEntry.Pin>(), static pin => pin.Id.Value == "P");
        Assert.Equal((PinReasonKind.CycleRejected, true), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Equal([ViolationKind.DependencyCycleDetected], pin.Justification.WithoutPin.Select(static violation => violation.Kind));
        Assert.Equal(("P", ConstraintStatus.Pinned, "2.0.0"), ConstraintOn(result, "P"));
    }

    [Fact]
    public void T14_PinMakingCycleAcceptable_PinWithoutUserConstraintIsJustified()
    {
        var result = Search(T14PinPairFixture, ExactlyP2());

        // Q закреплён только ради приема цикла: без Q остаётся цикл с одним закреплённым членом (P) — restore отклоняет его.
        var pin = Assert.Single(result.Catalog.OfType<CatalogEntry.Pin>(), static pin => pin.Id.Value == "Q");
        Assert.Equal((PinReasonKind.CycleRejected, true), (pin.Justification.Kind, pin.Justification.Proven));
        var without = Assert.Single(pin.Justification.WithoutPin);
        Assert.Equal(ViolationKind.DependencyCycleDetected, without.Kind);
    }

    [Fact]
    public void T14_PinMakingCycleAcceptable_FinalGraphCarriesTheAcceptedCycle()
    {
        var result = Search(T14PinPairFixture, ExactlyP2());

        // Единственная компонента сильной связности — цикл P ↔ Q; restore принимает его: оба члена закреплены.
        var cycle = Assert.Single(Cycles(result.Resolution!));
        Assert.Equal(["P", "Q"], cycle.Order(StringComparer.Ordinal));
        Assert.Empty(result.Resolution!.Violations);
    }

    [Fact]
    public void T14_PinMakingCycleAcceptable_IsResolvedWithinFewEvaluations()
    {
        var result = Search(T14PinPairFixture, ExactlyP2());

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 8);
    }

    // ---- Обоснование pin, необходимость которого не доказана: удаление упёрлось в предел естественного разрешения ----

    [Fact]
    public void PinJustification_IsUnproven_WhenRemovalHitsNaturalResolutionLimit()
    {
        // Без pin-а итерация не успевает сойтись за два шага (A → B 1.0.0 → C); необходимость pin B 2.0.0 (B без
        // зависимости от C) не доказана, и результат — Feasible с причиной остановки.
        var result = Search(
            SearchFixtureScenarios.NaturalLimitWithPin().Build(),
            TestRequirements.Roots(("A", "*")).Constraints(("C", "[5.0.0,)")),
            options: new SearchOptions(naturalResolution: new NaturalResolutionOptions(maxIterations: 2)));

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.NaturalResolutionLimit), (result.Status, result.StopReason));
        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0")], CatalogOf(result));
        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.NoNaturalGraph, false), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Empty(pin.Justification.WithoutPin);
    }

    // ---- Обоснование pin, необходимость которого не доказана: неполнота метаданных без pin-а ----

    [Fact]
    public void PinJustification_IsUnproven_WhenRemovalIsInconclusive()
    {
        // Без pin-а естественное разрешение неопределённо из-за неполноты: X 1.0.0 → A [1.0.0,); A 1.0.0 → C [1.0.0,),
        // A 2.0.0 без зависимостей; C 1.0.0 не проверена, C 2.0.0 → A [2.0.0,). Графа без pin-а нет, но его отсутствие
        // не доказано — необходимость pin A 2.0.0 не доказана (ТЗ §6.3: pin без пользовательского constraint допустим
        // только при доказанной необходимости), и результат — Feasible с адресом неполноты.
        var snapshot = RemovalInconclusive().Build();
        var requirements = TestRequirements.Roots(("X", "*")).Build();
        var without = Resolve(snapshot, requirements, Fixed.Roots(("X", "1.0.0")));

        Assert.IsType<ResolutionOutcome.Inconclusive>(without.Outcome);
        var result = Search(snapshot, TestRequirements.Roots(("X", "*")));

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal([("A", "2.0.0"), ("X", "1.0.0")], CatalogOf(result));
        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.NoNaturalGraph, false), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Empty(pin.Justification.WithoutPin);
        Assert.Contains("Необходимость не доказана", pin.Justification.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal([("AvailabilityUnknown", "C", "1.0.0")], result.Incompleteness.Select(static item => (item.Kind.ToString(), item.Diagnostic.Package!.Value, item.Diagnostic.Version!.Version.ToString())).ToArray());
    }

    [Fact]
    public void PinJustification_IsUnproven_WhenViolationsWithoutThePinAreThemselvesUnproven()
    {
        // Без pin-а разрешение сходится с нарушением, но нарушение не доказано: X 1.0.0 → C [2.0.0,); C 2.0.0 → W [5.0.0,),
        // C 2.5.0 без зависимостей; W 5.0.0 не проверена. Будь W 5.0.0 доступна, граф без pin-а был бы допустим и pin
        // лишний (ТЗ §6.3, §6.4, §9.5): необходимость не доказана, и обоснование не спорит с собственными нарушениями.
        var result = Search(UnprovenViolationWithoutPin().Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal([("C", "2.5.0"), ("X", "1.0.0")], CatalogOf(result));
        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.DependencyConflict, false), (pin.Justification.Kind, pin.Justification.Proven));
        var violation = Assert.Single(pin.Justification.WithoutPin);
        Assert.Equal((ViolationKind.DependencyTargetMissing, "W"), (violation.Kind, violation.Package!.Value));
        Assert.EndsWith(UnprovenVerdict, violation.Message, StringComparison.Ordinal);
        Assert.Contains("Необходимость не доказана", pin.Justification.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal([("AvailabilityUnknown", "W", "5.0.0")], result.Incompleteness.Select(static item => (item.Kind.ToString(), item.Diagnostic.Package!.Value, item.Diagnostic.Version!.Version.ToString())).ToArray());
    }

    [Fact]
    public void PinJustification_IsProven_WhenTheGapWithoutThePinCannotChangeTheGraph()
    {
        // Контроль: то же нарушение без pin-а, но W 5.0.0 подтверждённо недоступна — граф без pin-а недопустим при любых
        // данных, необходимость доказана, и нарушения без pin-а названы доказанными.
        var result = Search(UnprovenViolationWithoutPin(wAvailable: false).Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.DependencyConflict, true), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.EndsWith(ProvenVerdict, Assert.Single(pin.Justification.WithoutPin).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Необходимость не доказана", pin.Justification.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(PinScenarios))]
    public void EveryPin_ProvenFlagAgreesWithTheViolationsAndTheDiagnostic(string scenario, string source, string root, string constraints, bool prerelease)
    {
        // ТЗ §6.3 «допустимы только при доказанной необходимости … и должны объясняться», §9.5 «неподтверждённое не
        // выдаётся за доказанное»: доказанная необходимость — только с нарушениями, чей итог «Разрешение невозможно»;
        // недоказанная — с оговоркой в диагностике.
        var (snapshot, requirements) = Scenario(source, root, constraints);
        var result = Search(snapshot, requirements, prerelease ? PrereleasePolicy.Allowed : PrereleasePolicy.Disallowed);

        Assert.All(result.Catalog.OfType<CatalogEntry.Pin>(), pin =>
        {
            var justification = pin.Justification;
            if (justification.Proven)
            {
                Assert.All(justification.WithoutPin, violation => Assert.EndsWith(ProvenVerdict, violation.Message, StringComparison.Ordinal));
                Assert.DoesNotContain("Необходимость не доказана", justification.Diagnostic.Message, StringComparison.Ordinal);
            }
            else
            {
                Assert.All(justification.WithoutPin, violation => Assert.EndsWith(UnprovenVerdict, violation.Message, StringComparison.Ordinal));
                Assert.Contains("Необходимость не доказана", justification.Diagnostic.Message, StringComparison.Ordinal);
            }

            Assert.True(justification.Proven || result.Status != SearchStatus.Optimal, $"{scenario}: {pin} — необходимость не доказана при статусе {SearchStatus.Optimal}");
        });
    }

    /// <summary>
    /// X 1.0.0 → A [1.0.0,); A 1.0.0 → C [1.0.0,), A 2.0.0 без зависимостей; C 1.0.0 не проверена, C 2.0.0 → A [2.0.0,).
    /// Без pins — Inconclusive; с pin A 2.0.0 — допустимый граф.
    /// </summary>
    private static SnapshotBuilder RemovalInconclusive() =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")).Version("2.0.0"))
            .Package("C", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0", v => v.DependsOn("A", "[2.0.0,)")));

    /// <summary>
    /// X 1.0.0 → C [2.0.0,); C 2.0.0 → W [5.0.0,), C 2.5.0 без зависимостей; W 5.0.0 не проверена либо (при
    /// <paramref name="wAvailable"/> равном <see langword="false"/>) подтверждённо недоступна.
    /// </summary>
    private static SnapshotBuilder UnprovenViolationWithoutPin(bool wAvailable = true) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p.Version("2.0.0", v => v.DependsOn("W", "[5.0.0,)")).Version("2.5.0"))
            .Package("W", p => p.Version("5.0.0", v =>
            {
                if (wAvailable)
                {
                    v.AvailabilityUnknown(AvailabilityReason.NotChecked);
                }
                else
                {
                    v.Unavailable(404);
                }
            }));

    // ---- T16: pin на единственную prerelease-версию при разрешающей политике ----

    [Fact]
    public void T16_Pin_OnSinglePrereleaseVersion_CanBeNecessary_UnderAllowedPolicy()
    {
        // У C единственная пригодная версия — prerelease; ребро A → C [2.0.0,) без prerelease-границы её не запрашивает
        // (правило NuGet для зависимостей), а закреплённая версия проходит ребро как в restore. Pin необходим.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p.Version("2.5.0-rc"))
            .Build();

        var result = Search(snapshot, RootA(), policy: PrereleasePolicy.Allowed);

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("C", "2.5.0-rc")], CatalogOf(result));
        Assert.Equal(PinReasonKind.DependencyConflict, ThePin(result).Justification.Kind);
    }

    // ---- Написание и форма записей каталога ----

    [Fact]
    public void PinIdUsesTheSpellingOfTheFeedIndex()
    {
        // Пакет объявлен как PackageC, зависимость A 1.0.0 пишет packagec: запись pin — в написании индекса источника.
        var result = Search(SearchFixtureScenarios.PinSpelling().Build(), TestRequirements.Roots(("A", "*")).Constraints(("PackageC", "[2.0.0,)")));

        var pin = ThePin(result);
        Assert.Equal(("PackageC", "2.0.0"), (pin.Id.Value, pin.Version.ToString()));
        Assert.Equal("PackageC", pin.Justification.Diagnostic.Package!.Value);
    }

    [Theory]
    [MemberData(nameof(PinScenarios))]
    public void EveryPin_HasJustificationAndPinAddedDiagnostic(string scenario, string source, string root, string constraints, bool prerelease)
    {
        // ТЗ §6.3: pin без пользовательского constraint допустим только при доказанной необходимости «и должны
        // объясняться»; ТЗ §5: причины pins — часть результата. Для каждого pin — либо доказанные нарушения без него,
        // либо отсутствие естественного графа без него.
        var (snapshot, requirements) = Scenario(source, root, constraints);
        var result = Search(snapshot, requirements, prerelease ? PrereleasePolicy.Allowed : PrereleasePolicy.Disallowed);

        var pins = result.Catalog.OfType<CatalogEntry.Pin>().ToArray();
        Assert.NotEmpty(pins);
        Assert.All(pins, pin =>
        {
            var justification = pin.Justification;
            Assert.Equal((DiagnosticCode.PinAdded, DiagnosticSeverity.Info), (justification.Diagnostic.Code, justification.Diagnostic.Severity));
            Assert.Equal(pin.Id, justification.Diagnostic.Package);
            Assert.Contains(justification.Diagnostic, result.Diagnostics);
            Assert.True(justification.WithoutPin.Count > 0 || justification.Kind == PinReasonKind.NoNaturalGraph, $"{scenario}: {pin}");
        });
    }

    [Theory]
    [MemberData(nameof(PinScenarios))]
    public void Catalog_HasExactlyOneEntryPerId_AndOnlyRootsAndPins(string scenario, string source, string root, string constraints, bool prerelease)
    {
        // ТЗ §6.1 п. 1 и п. 6: одна выбранная версия каждого достижимого ID — в каталоге по одной записи на ID; pin
        // не создаёт корневную зависимость — каждый pin достигается из roots.
        var (snapshot, requirements) = Scenario(source, root, constraints);
        var result = Search(snapshot, requirements, prerelease ? PrereleasePolicy.Allowed : PrereleasePolicy.Disallowed);

        Assert.True(result.HasSolution, $"{scenario}: {result.Status}");
        var ids = result.Catalog.Select(static entry => entry.Id).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(root, Assert.Single(result.Catalog.OfType<CatalogEntry.Root>()).Id.Value);
        Assert.Equal(result.Score!.PinCount, result.Catalog.OfType<CatalogEntry.Pin>().Count());
        Assert.All(ids, id => Assert.NotNull(result.Graph!.Find(id)));
    }
}
