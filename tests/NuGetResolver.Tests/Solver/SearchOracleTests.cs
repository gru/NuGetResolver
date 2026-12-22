using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Случай сверки с эталонным полным перебором: репозиторий, требования (со стратегией), предел числа pins перебора
/// и — у больших фикстур с независимыми сценариями — ID пакетов только своего сценария (<see langword="OnlyIds"/>).
/// </summary>
public sealed record OracleCase(
    string Name,
    Func<FixtureRepository> Repository,
    Func<Requirements> Requirements,
    int MaxPins,
    string[]? OnlyIds = null)
{
    /// <summary>Вселенная перебора: пакеты сценария либо весь репозиторий.</summary>
    public IReadOnlyList<PackageId> IdsOf(FixtureRepository repository) =>
        OnlyIds is { } ids
            ? [.. ids.Select(PackageId.Create)]
            : [.. repository.Packages.Select(static package => package.Id)];
}

/// <summary>
/// Поиск против эталонного полного перебора (ТЗ §13 T26: «Optimal совпадает с эталонной целевой функцией»;
/// ТЗ §10.2: «Для небольших искусственных репозиториев использовать полный перебор как эталон в тестах»; задача 3, п. 6).
/// </summary>
/// <remarks>
/// Оракул (<see cref="SearchOracle"/>) перечисляет все комбинации версий roots и множества pins, для каждой выполняет
/// естественное разрешение и проверку графа задачей 2, а лучшее выбирает собственной целевой функцией по тексту §7 —
/// независимо от компаратора поиска. Ожидаемые каталоги здесь читаются из ТЗ и описаний фикстур, а не из реализации.
/// </remarks>
public sealed class SearchOracleTests
{
    private const OptimizationStrategy Minimal = OptimizationStrategy.Minimal;

    private const OptimizationStrategy Latest = OptimizationStrategy.Latest;

    // ---- T26: на малых фикстурах Optimal совпадает с эталонным полным перебором ----

    public static TheoryData<OracleCase> OptimalCases() =>
        new()
        {
            { Case("t01/minimal", Fixture(SearchFixtureScenarios.T01Fixture), 1, Minimal) },
            { Case("t01/latest", Fixture(SearchFixtureScenarios.T01Fixture), 1, Latest) },
            { Case("t03", Fixture(SearchFixtureScenarios.T03Fixture), 1, Minimal, () => TestRequirements.Roots(("packagea", "[1.0.0,3.0.0)")).WithConstraint("PackageA", "[2.10.0,)")) },
            { Case("t04", Fixture(SearchFixtureScenarios.T04Fixture), 1, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[2.10.0,)"))) },
            { Case("t05", Fixture("t05-constraint-satisfied-naturally.json"), 2, Minimal, () => TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageC", "[2.0.0,)"))) },
            { Case("t06", Fixture(SearchFixtureScenarios.T06Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"))) },
            { Case("t07", Fixture(SearchFixtureScenarios.T07Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"))) },
            { Case("t08/minimal", Fixture(SearchFixtureScenarios.T08Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0]"))) },
            { Case("t08/latest", Fixture(SearchFixtureScenarios.T08Fixture), 2, Latest, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0]"))) },
            { Case("t09", Fixture("t09-diamond-intersecting.json"), 2, Minimal, () => TestRequirements.Roots(("PackageA", "*"))) },
            { Case("t10-with-alternative/minimal", Builder(() => SearchFixtureScenarios.T10(withAlternative: true)), 3, Minimal) },
            { Case("t10-with-alternative/latest", Builder(() => SearchFixtureScenarios.T10(withAlternative: true)), 3, Latest) },
            { Case("t11", Fixture("t11-pin-b-changes-graph.json"), 2, Minimal, () => TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageB", "[2.0.0,)"), ("PackageD", "[2.0.0,)"))) },
            { Case("t12", Fixture(SearchFixtureScenarios.T12Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)"), ("C", "[2.0.0,)"))) },
            { Case("t13", Fixture("t13-root-also-transitive.json"), 1, Minimal, () => TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*"))) },
            { Case("t13+constraint", Fixture("t13-root-also-transitive.json"), 2, Minimal, () => TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*")).WithConstraint("packagea", "(,3.0.0)")) },
            { Case("t14-benign-cycle", Fixture("t14-benign-cycle.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))) },
            { Case("t14-cycle-with-fixed-point/minimal", Fixture("t14-cycle-with-fixed-point.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))) },
            { Case("t14-cycle-with-fixed-point/latest", Fixture("t14-cycle-with-fixed-point.json"), 2, Latest, () => TestRequirements.Roots(("PackageX", "*"))) },
            { Case("t14-divergent-cycle", Fixture("t14-divergent-cycle.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))) },
            { Case("t14-resolved-vs-unresolved", Fixture("t14-resolved-vs-unresolved.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))) },
            { Case("t14-two-fixed-points", Fixture("t14-two-fixed-points.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))) },
            { Case("t14-pin-pair/minimal", Fixture(SearchFixtureScenarios.T14PinPairFixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("P", "[2.0.0]"))) },
            { Case("t14-pin-pair/latest", Fixture(SearchFixtureScenarios.T14PinPairFixture), 2, Latest, () => TestRequirements.Roots(("A", "*")).Constraints(("P", "[2.0.0]"))) },
            { Case("t17/minimal", Fixture(SearchFixtureScenarios.T17Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)"))) },
            { Case("t17/latest", Fixture(SearchFixtureScenarios.T17Fixture), 2, Latest, () => TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)"))) },
            { Case("t26/minimal", Fixture(SearchFixtureScenarios.T26Fixture), 3, Minimal, () => TestRequirements.Roots(("A", "*"), ("B", "*"))) },
            { Case("t26/latest", Fixture(SearchFixtureScenarios.T26Fixture), 3, Latest, () => TestRequirements.Roots(("A", "*"), ("B", "*"))) },
            { Case("t26+constraint-D/minimal", Fixture(SearchFixtureScenarios.T26Fixture), 3, Minimal, () => TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("D", "[1.0.0]"))) },
            { Case("t26+constraint-D/latest", Fixture(SearchFixtureScenarios.T26Fixture), 3, Latest, () => TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("D", "[1.0.0]"))) },
            { Case("tie-two-pins/minimal", Builder(SearchFixtureScenarios.TwoPinTie), 3, Minimal) },
            { Case("tie-two-pins/latest", Builder(SearchFixtureScenarios.TwoPinTie), 3, Latest) },
            { Case("tie-even-ring-4/minimal", Builder(() => SearchFixtureScenarios.EvenRing(4)), 3, Minimal, () => TestRequirements.Roots(("X", "*"))) },
            { Case("tie-even-ring-4/latest", Builder(() => SearchFixtureScenarios.EvenRing(4)), 3, Latest, () => TestRequirements.Roots(("X", "*"))) },
            { Case("tie-root-vector/minimal", Builder(SearchFixtureScenarios.TieRootVector), 2, Minimal, () => TestRequirements.Roots(("A", "*"), ("B", "*"))) },
            { Case("tie-root-vector/latest", Builder(SearchFixtureScenarios.TieRootVector), 2, Latest, () => TestRequirements.Roots(("A", "*"), ("B", "*"))) },
            { Case("wide-diamond/minimal", Builder(() => SearchFixtureScenarios.WideDiamond(5, satisfiable: true)), 3, Minimal) },
            { Case("wide-diamond/latest", Builder(() => SearchFixtureScenarios.WideDiamond(5, satisfiable: true)), 3, Latest) },
            { Case("cycle-with-constraint", Builder(SearchFixtureScenarios.CycleWithConstraint), 2, Minimal, () => TestRequirements.Roots(("X", "*")).Constraints(("B", "[1.0.0,2.0.0)"))) },
            { Case("two-feeds-same-version", Builder(SearchFixtureScenarios.TwoFeedsSameVersion), 1, Minimal) },
            { Case("transitive-size-differs/minimal", Builder(SearchFixtureScenarios.TransitiveSizeDiffers), 1, Minimal) },
            { Case("transitive-size-differs/latest", Builder(SearchFixtureScenarios.TransitiveSizeDiffers), 1, Latest) },
        };

    [Theory]
    [MemberData(nameof(OptimalCases))]
    public void T26_OptimalMatchesExhaustiveOracle(OracleCase scenario)
    {
        var repository = scenario.Repository();
        var requirements = scenario.Requirements();
        long evaluated = 0;
        var snapshot = repository.Snapshot;

        var expected = SearchOracle.Best(SearchOracle.Enumerate(snapshot, scenario.IdsOf(repository), requirements, scenario.MaxPins, ref evaluated), requirements.Optimization);
        var actual = new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed).Search(requirements);

        Assert.NotNull(expected);
        Assert.Equal(SearchStatus.Optimal, actual.Status);
        Assert.Equal(expected!.Catalog, SearchOracle.CatalogOf(actual));
        Assert.Equal((expected.Pins.Count, expected.RankSum), (actual.Score!.PinCount, actual.Score.RankSum));
    }

    [Theory]
    [MemberData(nameof(OptimalCases))]
    public void T26_Oracle_RankingMatchesSearchFreshness(OracleCase scenario)
    {
        var repository = scenario.Repository();
        var requirements = scenario.Requirements();
        var snapshot = repository.Snapshot;

        var expected = SearchOracle.Rankings(snapshot, requirements);
        var actual = new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed).Search(requirements).Freshness;

        Assert.Equal(
            [.. requirements.Roots.Select((root, i) => $"{root.Id}: {string.Join(", ", expected[i].Select(static version => version.ToString()))}")],
            [.. actual.Select(ranking => $"{ranking.Id}: {string.Join(", ", ranking.NewestFirst.Select(static version => version.ToString()))}")]);
    }

    // ---- T26: где перебор не находит решений, поиск доказывает Unsatisfiable ----

    public static TheoryData<OracleCase> UnsatisfiableCases() =>
        new()
        {
            { Case("t10/minimal", Fixture(SearchFixtureScenarios.T10Fixture), 3, Minimal) },
            { Case("t10/latest", Fixture(SearchFixtureScenarios.T10Fixture), 3, Latest) },
            { Case("t08-without-alternative", Builder(() => SearchFixtureScenarios.T08(withAlternative: false)), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0]"))) },
            { Case("t08-root-fixed-to-5", Fixture(SearchFixtureScenarios.T08Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "[5.0.0]")).Constraints(("C", "[2.10.0]"))) },
            { Case("t08-parent-4", Fixture(SearchFixtureScenarios.T08Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "[4.0.0]")).Constraints(("C", "[2.10.0]"))) },
            { Case("t07-conflict", Builder(() => SearchFixtureScenarios.T07(conflict: true)), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"))) },
            { Case("t19-root-x", Fixture(SearchFixtureScenarios.T19Fixture), 1, Minimal, () => TestRequirements.Roots(("X", "*")), ["X", "W"]) },
            { Case("odd-ring-3", Builder(() => SearchFixtureScenarios.OddRing(3)), 3, Minimal, () => TestRequirements.Roots(("X", "*"))) },
            { Case("self-loop", Builder(SearchFixtureScenarios.SelfLoop), 2, Minimal, () => TestRequirements.Roots(("A", "*"))) },
            { Case("t01-no-version-in-range", Fixture(SearchFixtureScenarios.T01Fixture), 1, Minimal, () => TestRequirements.Roots(("A", "[3.0.0,)"))) },
        };

    [Theory]
    [MemberData(nameof(UnsatisfiableCases))]
    public void T26_UnsatisfiableAgreesWithOracle(OracleCase scenario)
    {
        var repository = scenario.Repository();
        var requirements = scenario.Requirements();
        long evaluated = 0;
        var snapshot = repository.Snapshot;

        var expected = SearchOracle.Enumerate(snapshot, scenario.IdsOf(repository), requirements, scenario.MaxPins, ref evaluated);
        var actual = new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed).Search(requirements);

        Assert.Empty(expected);
        Assert.Equal(SearchStatus.Unsatisfiable, actual.Status);
    }

    // ---- T26: при неполноте поиск выдаёт лучший каталог по подтверждённым данным ----

    public static TheoryData<OracleCase> FeasibleCases() =>
        new()
        {
            { Case("t19-root-r", Fixture(SearchFixtureScenarios.T19Fixture), 1, Minimal, () => TestRequirements.Roots(("R", "*")), ["R"]) },
            { Case("t19-root-t", Fixture(SearchFixtureScenarios.T19Fixture), 1, Minimal, () => TestRequirements.Roots(("T", "*")), ["T", "U"]) },
            { Case("pin-candidate-s1", Fixture(SearchFixtureScenarios.T19PinCandidatesFixture), 2, Minimal, () => TestRequirements.Roots(("S1", "*")).Constraints(("S1C", "[2.10.0,)")), ["S1", "S1C"]) },
            { Case("pin-candidate-s3", Fixture(SearchFixtureScenarios.T19PinCandidatesFixture), 2, Minimal, () => TestRequirements.Roots(("S3", "*")).Constraints(("S3C", "[2.10.0,)")), ["S3", "S3C"]) },
            { Case("pin-candidate-s5", Fixture(SearchFixtureScenarios.T19PinCandidatesFixture), 2, Minimal, () => TestRequirements.Roots(("S5", "*")).Constraints(("S5C", "[2.10.0,)")), ["S5", "S5C"]) },
            { Case("pin-candidate-s8", Fixture(SearchFixtureScenarios.T19PinCandidatesFixture), 2, Minimal, () => TestRequirements.Roots(("S8", "*")), ["S8", "SP", "SQ"]) },
            { Case("pin-candidate-u2", Fixture(SearchFixtureScenarios.T19PinCandidatesFixture), 3, Minimal, () => TestRequirements.Roots(("U2", "*")), ["U2", "U2B", "U2Y", "U2Z", "U2C"]) },
        };

    [Theory]
    [MemberData(nameof(FeasibleCases))]
    public void T26_FeasibleCatalogMatchesOracle(OracleCase scenario)
    {
        var repository = scenario.Repository();
        var requirements = scenario.Requirements();
        long evaluated = 0;
        var snapshot = repository.Snapshot;

        var expected = SearchOracle.Best(SearchOracle.Enumerate(snapshot, scenario.IdsOf(repository), requirements, scenario.MaxPins, ref evaluated), requirements.Optimization);
        var actual = new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed).Search(requirements);

        Assert.NotNull(expected);
        Assert.Contains(actual.Status, new[] { SearchStatus.Feasible, SearchStatus.Optimal });
        Assert.Equal(expected!.Catalog, SearchOracle.CatalogOf(actual));
    }

    // ---- Случайные малые системы: обе стратегии за одно перечисление оракула ----

    [Theory]
    [InlineData(20261222, 3)]
    [InlineData(20261223, 3)]
    [InlineData(20261224, 4)]
    public void T26_RandomSmallSystemsMatchOracle(int seed, int naturals)
    {
        const int Systems = 10;
        const int MaxPins = 3;
        var random = new Random(seed);
        var mismatches = new List<string>();
        var multiPinOptima = 0;
        var unsatisfiableSystems = 0;
        long evaluated = 0;

        for (var system = 0; system < Systems; system++)
        {
            var spec = Generate(random, naturals);
            var repository = spec.Build();
            var snapshot = repository.Snapshot;
            PackageId[] ids = [.. repository.Packages.Select(static package => package.Id)];
            var pool = SearchOracle.Enumerate(snapshot, ids, spec.Requirements(Minimal), MaxPins, ref evaluated);
            var best = SearchOracle.Best(pool, Minimal);
            if (best is null)
            {
                unsatisfiableSystems++;
            }
            else if (best.Pins.Count >= 2)
            {
                multiPinOptima++;
            }

            foreach (var strategy in new[] { Minimal, Latest })
            {
                var result = new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed).Search(spec.Requirements(strategy));
                if (result.HasSolution && result.Score!.PinCount > MaxPins)
                {
                    // Поиск нашёл больше pins, чем перебирал оракул: перебрать заново до этого числа.
                    Assert.True(result.Score.PinCount <= 5, $"Система #{system}: {result.Score.PinCount} pins — семейство подобрано с оптимумами не выше 5 pins.\n{spec.Describe()}");
                    pool = SearchOracle.Enumerate(snapshot, ids, spec.Requirements(strategy), result.Score.PinCount, ref evaluated);
                }

                var expected = SearchOracle.Best(pool, strategy);
                var expectedStatus = expected is null ? SearchStatus.Unsatisfiable : SearchStatus.Optimal;
                var actualCatalog = string.Join(" | ", SearchOracle.CatalogOf(result));
                var expectedCatalog = expected is null ? "нет решения" : string.Join(" | ", expected.Catalog);
                if (result.Status != expectedStatus || (expected is not null && !expected.Catalog.SequenceEqual(SearchOracle.CatalogOf(result))))
                {
                    mismatches.Add($"#{system} ({strategy}): поиск {result.Status} [{actualCatalog}]; оракул {expectedStatus} [{expectedCatalog}]\n{spec.Describe()}");
                }
            }
        }

        Assert.True(multiPinOptima > 0, $"seed={seed}, naturals={naturals}: ни одна из {Systems} систем не потребовала двух и более pins — семейство не проверяет много-pin оптимумы");
        Assert.True(unsatisfiableSystems > 0, $"seed={seed}, naturals={naturals}: ни одна из {Systems} систем не оказалась без решения");
        Assert.True(mismatches.Count == 0, $"seed={seed}, naturals={naturals}: расхождений {mismatches.Count} из {Systems * 2} прогонов; первые:\n{string.Join("\n", mismatches.Take(5))}");
    }

    // ---- Самопроверка компаратора оракула: он ранжирует по §7, а не по реализации ----

    [Fact]
    public void T26_Oracle_IsIndependentOfTheImplementationComparator()
    {
        var a1 = Root("A", "1.0.0", 1);
        var a2 = Root("A", "2.0.0", 0);
        var b = Root("B", "1.0.0", 0);

        // Свежее roots при равном числе pins — лучше в обеих стратегиях.
        AssertSmaller([a2, b], [], [a1, b], [], Minimal, "свежее roots при равном числе pins");
        AssertSmaller([a2, b], [], [a1, b], [], Latest, "свежее roots при равном числе pins");

        // Приоритет целей: minimal жертвует свежестью ради меньшего числа pins, latest — наоборот.
        AssertSmaller([a1, b], [], [a2, b], [Pin("C", "2.0.0")], Minimal, "меньше pins важнее свежести");
        AssertSmaller([a2, b], [Pin("C", "2.0.0")], [a1, b], [], Latest, "свежесть важнее числа pins");

        // При равной сумме рангов — вектор рангов в стабильном порядке ID: (0, 1) лучше (1, 0).
        var x1 = Root("A", "1.0.0", 0);
        var x2 = Root("A", "2.0.0", 1);
        var y1 = Root("B", "1.0.0", 1);
        var y2 = Root("B", "2.0.0", 0);
        AssertSmaller([x1, y1], [], [x2, y2], [], Minimal, "вектор рангов (0, 1) лучше (1, 0)");
        AssertSmaller([x1, y1], [], [x2, y2], [], Latest, "вектор рангов (0, 1) лучше (1, 0)");

        // Минимальные pin-версии в стабильном порядке ID: сначала сравнивается pin с меньшим ID.
        AssertSmaller([], [Pin("P", "1.0.0"), Pin("Q", "2.0.0")], [], [Pin("P", "2.0.0"), Pin("Q", "1.0.0")], Minimal, "минимальные pin-версии по порядку ID");
        AssertSmaller([], [Pin("P", "1.0.0")], [], [Pin("P", "1.0.0.1")], Latest, "NuGet-порядок версий, а не строковый");

        // «Pin отсутствует» лучше, чем «pin есть»: при равном числе pins выигрывает закрепление на позднем ID.
        AssertSmaller([], [Pin("PackageB", "2.0.0")], [], [Pin("PackageA", "2.0.0")], Minimal, "закрепление на позднем ID");
        AssertSmaller([], [Pin("b", "2.0.0")], [], [Pin("A", "2.0.0")], Minimal, "стабильный порядок ID не зависит от регистра");

        // Антисимметричность и рефлексивность.
        foreach (var strategy in new[] { Minimal, Latest })
        {
            var left = new SearchOracle.Candidate([a2, b], [Pin("P", "1.0.0"), Pin("Q", "2.0.0")]);
            var right = new SearchOracle.Candidate([a2, b], [Pin("P", "1.0.0"), Pin("R", "1.0.0")]);

            Assert.Equal(-SearchOracle.Compare(left, right, strategy), SearchOracle.Compare(right, left, strategy));
            Assert.Equal(0, SearchOracle.Compare(left, left, strategy));
        }
    }

    // ---- Независимая проверка фикстур задач 2–3: перебор даёт каталоги, описанные в фикстурах ----

    private static readonly (OracleCase Case, string Catalog)[] Known =
    [
        (Case("t05", Fixture("t05-constraint-satisfied-naturally.json"), 2, Minimal, () => TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageC", "[2.0.0,)"))), "PackageA 1.0.0 root 0"),
        (Case("t09", Fixture("t09-diamond-intersecting.json"), 2, Minimal, () => TestRequirements.Roots(("PackageA", "*"))), "PackageA 1.0.0 root 0"),
        (Case("t13", Fixture("t13-root-also-transitive.json"), 1, Minimal, () => TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*"))), "PackageA 3.0.0 root 0 | PackageB 2.0.0 root 0"),
        (Case("t14-resolved-vs-unresolved", Fixture("t14-resolved-vs-unresolved.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))), "PackageX 1.0.0 root 0"),
        (Case("t14-two-fixed-points", Fixture("t14-two-fixed-points.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))), "PackageX 1.0.0 root 0"),
        (Case("t14-benign-cycle", Fixture("t14-benign-cycle.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))), "PackageB 2.0.0 pin | PackageX 1.0.0 root 0"),
        (Case("t14-divergent-cycle", Fixture("t14-divergent-cycle.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))), "PackageB 2.0.0 pin | PackageX 1.0.0 root 0"),
        (Case("t14-cycle-with-fixed-point", Fixture("t14-cycle-with-fixed-point.json"), 2, Minimal, () => TestRequirements.Roots(("PackageX", "*"))), "PackageA 1.0.0 pin | PackageB 2.0.0 pin | PackageX 1.0.0 root 0"),
        (Case("t11", Fixture("t11-pin-b-changes-graph.json"), 2, Minimal, () => TestRequirements.Roots(("PackageA", "*")).Constraints(("PackageB", "[2.0.0,)"), ("PackageD", "[2.0.0,)"))), "PackageA 1.0.0 root 0 | PackageB 2.0.0 pin | PackageD 2.0.0 pin"),
        (Case("t12", Fixture(SearchFixtureScenarios.T12Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("B", "[2.0.0,)"), ("C", "[2.0.0,)"))), "A 1.0.0 root 0 | B 2.0.0 pin"),
        (Case("t14-pin-pair", Fixture(SearchFixtureScenarios.T14PinPairFixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("P", "[2.0.0]"))), "A 1.0.0 root 0 | P 2.0.0 pin | Q 2.0.0 pin"),
        (Case("t17/minimal", Fixture(SearchFixtureScenarios.T17Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)"))), "A 5.0.0 root 0 | B 3.0.0 root 1"),
        (Case("t17/latest", Fixture(SearchFixtureScenarios.T17Fixture), 2, Latest, () => TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)"))), "A 5.0.0 root 0 | B 4.0.0 root 0 | C 2.10.0 pin"),
        (Case("t06", Fixture(SearchFixtureScenarios.T06Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"))), "A 1.0.0 root 0 | C 2.10.0 pin"),
        (Case("t07", Fixture(SearchFixtureScenarios.T07Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"))), "A 1.0.0 root 0 | C 2.11.0 pin"),
        (Case("t08", Fixture(SearchFixtureScenarios.T08Fixture), 2, Minimal, () => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0]"))), "A 3.0.0 root 2 | C 2.10.0 pin"),
    ];

    public static TheoryData<OracleCase, string> KnownCatalogs()
    {
        var data = new TheoryData<OracleCase, string>();
        foreach (var (scenario, catalog) in Known)
        {
            data.Add(scenario, catalog);
        }

        return data;
    }

    public static TheoryData<OracleCase> GraphCases()
    {
        var data = new TheoryData<OracleCase>();
        foreach (var (scenario, _) in Known)
        {
            data.Add(scenario);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(KnownCatalogs))]
    public void T26_Oracle_ChecksTask2Fixtures(OracleCase scenario, string expectedCatalog)
    {
        var repository = scenario.Repository();
        var requirements = scenario.Requirements();
        long evaluated = 0;

        var best = SearchOracle.Best(SearchOracle.Enumerate(repository.Snapshot, scenario.IdsOf(repository), requirements, scenario.MaxPins, ref evaluated), requirements.Optimization);

        Assert.NotNull(best);
        Assert.Equal(expectedCatalog, string.Join(" | ", best!.Catalog));
    }

    [Theory]
    [MemberData(nameof(GraphCases))]
    public void T26_Oracle_SearchGraphMatchesNaturalResolutionAtTheSameFixedVersions(OracleCase scenario)
    {
        // Граф результата поиска — это естественный граф для выбранных версий roots и pins задачи 3: разрешение
        // задачи 2 с теми же фиксированными версиями даёт те же версии пакетов.
        var repository = scenario.Repository();
        var requirements = scenario.Requirements();
        var result = new SearchResolver(repository.Snapshot, Net8, PrereleasePolicy.Disallowed).Search(requirements);

        var roots = Fixed.Roots([.. result.Catalog.OfType<CatalogEntry.Root>().Select(static root => (root.Id.Value, root.Version.ToString()))]);
        var pins = result.Catalog.OfType<CatalogEntry.Pin>().ToArray();
        var natural = ResolutionTestHelpers.Resolve(
            repository.Snapshot,
            requirements,
            roots,
            pins.Length == 0 ? null : Fixed.Pins([.. pins.Select(static pin => (pin.Id.Value, pin.Version.ToString()))]));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal(ResolutionTestHelpers.Assignments(natural), ResolutionTestHelpers.Assignments(result.Resolution!));
    }

    // ---- Помощники ----

    private static OracleCase Case(
        string name,
        Func<FixtureRepository> repository,
        int maxPins,
        OptimizationStrategy strategy,
        Func<TestRequirementsBuilder>? requirements = null,
        string[]? onlyIds = null) =>
        new(
            name,
            repository,
            () => (requirements is null ? TestRequirements.Roots(("A", "*")) : requirements()).Optimization(strategy).Build(),
            maxPins,
            onlyIds);

    private static Func<FixtureRepository> Fixture(string fileName) => () => RepositoryFixtures.Load(fileName);

    private static Func<FixtureRepository> Builder(Func<SnapshotBuilder> builder) => () => builder().BuildRepository();

    private static SearchOracle.RootChoice Root(string id, string version, int rank) => new(Id(id), Version(version), rank);

    private static SearchOracle.PinChoice Pin(string id, string version) => new(Id(id), Version(version));

    private static void AssertSmaller(
        IReadOnlyList<SearchOracle.RootChoice> leftRoots,
        IReadOnlyList<SearchOracle.PinChoice> leftPins,
        IReadOnlyList<SearchOracle.RootChoice> rightRoots,
        IReadOnlyList<SearchOracle.PinChoice> rightPins,
        OptimizationStrategy strategy,
        string because)
    {
        var left = new SearchOracle.Candidate(leftRoots, leftPins);
        var right = new SearchOracle.Candidate(rightRoots, rightPins);

        Assert.True(SearchOracle.Compare(left, right, strategy) < 0, $"{strategy}: «{because}»: левый должен быть лучше");
        Assert.True(SearchOracle.Compare(right, left, strategy) > 0, $"{strategy}: «{because}»: обратное сравнение должно быть противоположным");
    }

    // ---- Случайные малые системы ----

    private sealed record Dep(string Target, string Range);

    private sealed record SmallPackage(string Id, string[] Versions);

    private sealed record SmallSystem(
        SmallPackage[] Packages,
        IReadOnlyDictionary<(string Id, string Version), Dep[]> Dependencies,
        (string Id, string Range)[] Constraints)
    {
        public FixtureRepository Build()
        {
            var builder = new SnapshotBuilder("net8.0");
            foreach (var package in Packages)
            {
                builder.Package(package.Id, declared =>
                {
                    foreach (var version in package.Versions)
                    {
                        declared.Version(version, v =>
                        {
                            foreach (var dep in Dependencies.GetValueOrDefault((package.Id, version)) ?? [])
                            {
                                v.DependsOn(dep.Target, dep.Range);
                            }
                        });
                    }
                });
            }

            return builder.BuildRepository();
        }

        public Requirements Requirements(OptimizationStrategy strategy) =>
            TestRequirements.Roots(("X", "*"), ("Y", "*")).Constraints([.. Constraints]).Optimization(strategy).Build();

        public string Describe() =>
            string.Join("; ", Packages.Select(package => package.Id + ": " + string.Join(", ", package.Versions.Select(version => version + "->" + string.Join(",", (Dependencies.GetValueOrDefault((package.Id, version)) ?? []).Select(dep => dep.Target + " " + dep.Range))))))
            + (Constraints.Length == 0 ? string.Empty : "; constraints " + string.Join(", ", Constraints.Select(constraint => constraint.Id + " " + constraint.Range)));
    }

    private static readonly string[] Ranges = ["[1.0.0,)", "[2.0.0,)", "[1.0.0,2.0.0)", "[2.0.0,3.0.0)", "*", "[1.0.0,3.0.0)"];

    // Два roots (до трёх версий у X, до двух у Y), 3–4 natural-пакета по две версии; зависимости между всеми парами
    // с вероятностью, создающей циклы и пересекающиеся диапазоны, — чтобы решения требовали pins.
    private static SmallSystem Generate(Random random, int naturals)
    {
        var rootVersions = new Dictionary<string, string[]>
        {
            ["X"] = [.. Enumerable.Range(1, random.Next(1, 4)).Select(static v => $"{v}.0.0")],
            ["Y"] = [.. Enumerable.Range(1, random.Next(1, 3)).Select(static v => $"{v}.0.0")],
        };
        string[] naturalIds = [.. Enumerable.Range(0, naturals).Select(static i => $"P{i}")];
        var packages = new List<SmallPackage> { new("X", rootVersions["X"]), new("Y", rootVersions["Y"]) };
        packages.AddRange(naturalIds.Select(id => new SmallPackage(id, ["1.0.0", "2.0.0"])));

        var dependencies = new Dictionary<(string Id, string Version), Dep[]>();
        Dep[] Deps(IEnumerable<string> targets, double probability) =>
            [.. targets.Where(_ => random.NextDouble() < probability).Select(target => new Dep(target, Ranges[random.Next(Ranges.Length)]))];

        foreach (var rootId in new[] { "X", "Y" })
        {
            foreach (var version in rootVersions[rootId])
            {
                dependencies[(rootId, version)] = Deps(naturalIds, 0.5);
            }
        }

        foreach (var id in naturalIds)
        {
            foreach (var version in new[] { "1.0.0", "2.0.0" })
            {
                dependencies[(id, version)] = Deps(naturalIds.Where(other => other != id), 0.4);
            }
        }

        (string Id, string Range)[] constraints = [.. naturalIds
            .Where(_ => random.NextDouble() < 0.3)
            .Select(id => (id, Ranges[random.Next(Ranges.Length)]))];

        return new SmallSystem([.. packages], dependencies, constraints);
    }
}
