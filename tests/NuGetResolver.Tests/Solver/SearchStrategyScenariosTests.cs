using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;
using static NuGetResolver.Tests.Solver.SearchScenarioHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Сценарии стратегий оптимизации и политики (задача 3; ТЗ §7 — <c>minimal</c> против <c>latest</c> и метрика свежести,
/// §13 — T15, T16, T17): T17 — пример §7, где стратегии дают разные оптимальные каталоги; T16 — политика prerelease для
/// roots и для домена pins; T15 — dependency groups по TFM сквозь поиск; T13 — ранги по собственным диапазонам root.
/// Ожидания читаются в ТЗ, а не в устройстве движка.
/// </summary>
public sealed class SearchStrategyScenariosTests
{
    private const string T08Fixture = SearchFixtureScenarios.T08Fixture;
    private const string T13Fixture = "t13-root-also-transitive.json";
    private const string T15Fixture = ResolverFixtureScenarios.T15Fixture;
    private const string T17Fixture = SearchFixtureScenarios.T17Fixture;

    private const string ProvenVerdict = "Разрешение невозможно для net8.0.";

    /// <summary>Пример ТЗ §7: roots A и B, constraint C ≥ 2.10.0; A 5.0.0 → C ≥ 2.0.0; B 4.0.0 → E ≥ 1.0.0; B 3.0.0 → C ≥ 3.0.0.</summary>
    private static TestRequirementsBuilder ExampleOfSection7(OptimizationStrategy strategy) =>
        TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(strategy);

    private static TestRequirementsBuilder Exactly210(OptimizationStrategy strategy) =>
        TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0]")).Optimization(strategy);

    // ---- T17: пример ТЗ §7 — minimal даёт A 5.0.0 и B 3.0.0 без pins, latest — A 5.0.0, B 4.0.0 и pin C 2.10.0 ----

    [Fact]
    public void T17_MinimalPrefersFewerPins()
    {
        var result = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Minimal));

        // ТЗ §7: «minimal: A 5.0.0, B 3.0.0 (C естественно 3.0.0, дополнительных pins нет)» — хотя B 4.0.0 свежее.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "5.0.0"), ("B", "3.0.0")], CatalogOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 0, RankSum: 1), result.Score);
    }

    [Fact]
    public void T17_MinimalPrefersFewerPins_ConstraintIsSatisfiedNaturally()
    {
        var result = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Minimal));

        Assert.Equal(("C", ConstraintStatus.Satisfied, "3.0.0"), ConstraintOn(result, "C"));
        Assert.Equal([("A", "5.0.0"), ("B", "3.0.0"), ("C", "3.0.0")], GraphOf(result));
    }

    [Fact]
    public void T17_MinimalPrefersFewerPins_IsProvenWithinFewEvaluations()
    {
        var result = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Minimal));

        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.InRange(result.Statistics.StatesEvaluated, 1, 6);
    }

    [Fact]
    public void T17_LatestPrefersFresherRoots()
    {
        var result = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));

        // ТЗ §7: «latest: A 5.0.0, B 4.0.0, дополнительный pin C 2.10.0».
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "5.0.0"), ("B", "4.0.0"), ("C", "2.10.0")], CatalogOf(result));
        Assert.Equal([("C", "2.10.0")], PinsOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Latest, PinCount: 1, RankSum: 0), result.Score);
    }

    [Fact]
    public void T17_LatestPrefersFresherRoots_IsProvenWithinFewEvaluations()
    {
        var result = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));

        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.InRange(result.Statistics.StatesEvaluated, 1, 4);
    }

    [Fact]
    public void T17_StrategiesDifferOnTheSameSnapshot()
    {
        // Критерий готовности задачи 3: «Обе стратегии работают и различаются на фикстуре из §7».
        var snapshot = RepositoryFixtures.Load(T17Fixture).Snapshot;

        var minimal = Search(snapshot, ExampleOfSection7(OptimizationStrategy.Minimal));
        var latest = Search(snapshot, ExampleOfSection7(OptimizationStrategy.Latest));

        Assert.NotEqual(CatalogOf(minimal), CatalogOf(latest));
    }

    [Fact]
    public void T17_LatestChoosesTheMinimalPinVersion()
    {
        // Цель 3 обеих стратегий (ТЗ §7): «при прочих равных минимизировать версии дополнительных pins». Обе версии
        // C — 2.10.0 и 3.0.0 — дают допустимый граф; выбирается меньшая.
        var snapshot = RepositoryFixtures.Load(T17Fixture).Snapshot;
        var requirements = ExampleOfSection7(OptimizationStrategy.Latest).Build();
        var roots = Fixed.Roots(("A", "5.0.0"), ("B", "4.0.0"));
        Assert.Empty(Resolve(snapshot, requirements, roots, Fixed.Pins(("C", "2.10.0"))).Violations);
        Assert.Empty(Resolve(snapshot, requirements, roots, Fixed.Pins(("C", "3.0.0"))).Violations);

        var result = Search(snapshot, ExampleOfSection7(OptimizationStrategy.Latest));

        Assert.Equal([("C", "2.10.0")], PinsOf(result));
    }

    [Fact]
    public void T17_MinimalIsTheDefaultStrategy()
    {
        // ТЗ §7: «minimal (по умолчанию)» — требования без заданной стратегии ищут по minimal.
        var result = Search(T17Fixture, TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")));

        Assert.Equal(OptimizationStrategy.Minimal, result.Strategy);
        Assert.Equal([("A", "5.0.0"), ("B", "3.0.0")], CatalogOf(result));
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void Strategy_ComesFromTheRequirements(OptimizationStrategy strategy)
    {
        var result = Search(T17Fixture, ExampleOfSection7(strategy));

        Assert.Equal(strategy, result.Strategy);
        Assert.Equal(strategy, result.Score!.Strategy);
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T17_HardConstraintsOutrankFreshness_InBothStrategies(OptimizationStrategy strategy)
    {
        // ТЗ §7: «Жёсткие ограничения всегда имеют приоритет над любыми целями»: A 5.0.0 и A 4.0.0 несовместимы с
        // C = 2.10.0 даже с pins — latest не выбирает более свежий root ценой нарушения.
        var result = Search(T08Fixture, Exactly210(strategy));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "3.0.0"), ("C", "2.10.0")], CatalogOf(result));
    }

    [Fact]
    public void T17_LatestAmongEquallyFreshRoots_PrefersFewerPins()
    {
        // Цель 2 latest: «среди таких решений минимизировать количество дополнительных pins». Сумма рангов 1 достижима
        // дважды: {A 2.0.0, B 1.0.0} только с pin Z 2.0.0 (Z 1.0.0 тянет X ≥ 2.0.0 против X [1.0.0,2.0.0) родителя A),
        // {A 1.0.0, B 2.0.0} — без pins. Самая свежая пара {A 2.0.0, B 2.0.0} несовместима на W и не имеет решения.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p
                .Version("1.0.0")
                .Version("2.0.0", v => v.DependsOn("X", "[1.0.0,2.0.0)").DependsOn("Z", "[1.0.0,)").DependsOn("W", "[1.0.0,2.0.0)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("W", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.DependsOn("W", "[2.0.0,)")))
            .Package("X", p => p.Versions("1.0.0", "2.0.0"))
            .Package("Z", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("X", "[2.0.0,)"));
                p.Version("2.0.0");
            })
            .Package("W", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*"), ("B", "*")).Optimization(OptimizationStrategy.Latest));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0")], CatalogOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Latest, PinCount: 0, RankSum: 1), result.Score);
    }

    /// <summary>
    /// A 2.0.0 тянет C ≥ 1.0.0, A 1.0.0 от C не зависит; C: 1.0.0, 2.0.0; constraint C ≥ 2.0.0. Естественная 1.0.0
    /// нарушает ограничение — лечится только pin-ом C 2.0.0.
    /// </summary>
    private static SnapshotBuilder NewerRootReachesTheConstrainedPackage() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p =>
            {
                p.Version("1.0.0");
                p.Version("2.0.0", v => v.DependsOn("C", "[1.0.0,)"));
            })
            .Package("C", p => p.Versions("1.0.0", "2.0.0"));

    private static TestRequirementsBuilder ConstraintOnC(OptimizationStrategy strategy) =>
        TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.0.0,)")).Optimization(strategy);

    [Fact]
    public void T17_PresenceOfTheConstraintOnlyPackageIsPartOfTheSearchState_Minimal()
    {
        // С A 1.0.0 пакет C не достигается, и ограничение не действует: 0 pins лучше, чем более свежий root с pin-ом.
        var result = Search(NewerRootReachesTheConstrainedPackage().Build(), ConstraintOnC(OptimizationStrategy.Minimal));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0")], CatalogOf(result));
        Assert.Equal(("C", ConstraintStatus.Absent, (string?)null), ConstraintOn(result, "C"));
    }

    [Fact]
    public void T17_PresenceOfTheConstraintOnlyPackageIsPartOfTheSearchState_Latest()
    {
        // Свежесть roots важнее pins: A 2.0.0 с pin-ом C 2.0.0 (сумма рангов 0) лучше, чем A 1.0.0 без pins (сумма 1).
        var result = Search(NewerRootReachesTheConstrainedPackage().Build(), ConstraintOnC(OptimizationStrategy.Latest));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "2.0.0"), ("C", "2.0.0")], CatalogOf(result));
        Assert.Equal(("C", ConstraintStatus.Pinned, "2.0.0"), ConstraintOn(result, "C"));
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal, "1.0.0")]
    [InlineData(OptimizationStrategy.Latest, "2.0.0")]
    public void T10_AlternativeRootVersionOrPin_FollowsTheStrategy(OptimizationStrategy strategy, string expectedA)
    {
        // A 2.0.0 → B и C (конфликт диапазонов на D, снимается pin-ом B 2.0.0); A 1.0.0 → только B. Без pins допустима
        // только A 1.0.0: minimal жертвует свежестью root, latest — одним pin-ом.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)"));
                p.Version("2.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)"));
            })
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)"));
                p.Version("2.0.0", v => v.DependsOn("D", "[2.0.0,)"));
            })
            .Package("C", p => p.Version("1.0.0", v => v.DependsOn("D", "[2.0.0,)")))
            .Package("D", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Optimization(strategy));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal(expectedA, Assert.Single(result.Catalog.OfType<CatalogEntry.Root>()).Version.ToString());
        Assert.Equal(expectedA == "2.0.0" ? 1 : 0, result.Score!.PinCount);
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T13_RootRangeOnATransitiveRoot_ForcesAnOlderVersionOfTheOtherRoot(OptimizationStrategy strategy)
    {
        // Пакет A — root с диапазоном [1.0.0,2.0.0] и одновременно зависимость root-а B: B 2.0.0 требует A ≥ 3.0.0,
        // что вне диапазона root-а A, а pin на root невозможен. Свежая пара {A 2.0.0, B 2.0.0} недопустима — берётся B 1.0.0
        // при самой свежей допустимой A 2.0.0.
        var result = Search(
            T13Fixture,
            TestRequirements.Roots(("PackageA", "[1.0.0,2.0.0]"), ("PackageB", "*")).Optimization(strategy));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageA", "2.0.0"), ("PackageB", "1.0.0")], CatalogOf(result));
        Assert.Equal([("PackageA", "2.0.0"), ("PackageB", "1.0.0")], GraphOf(result));
    }

    // ---- T16: политика prerelease — запрещённые prerelease не выбираются ни для root, ни для pin ----

    [Theory]
    [InlineData(PrereleasePolicy.Disallowed, "2.0.0")]
    [InlineData(PrereleasePolicy.Allowed, "2.5.0-rc")]
    public void T16_PrereleasePolicyAppliesToRoots(PrereleasePolicy policy, string expected)
    {
        // A: 1.0.0, 2.0.0, 2.5.0-rc; диапазон * для root при разрешающей политике допускает prerelease.
        var result = Search(SearchFixtureScenarios.PrereleaseRoot().Build(), TestRequirements.Roots(("A", "*")), policy);

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", expected)], CatalogOf(result));
    }

    [Fact]
    public void T16_DisallowedPrerelease_IsExcludedFromThePinDomain()
    {
        // A 1.0.0 → C [2.0.0-rc,), C: 2.0.0, 2.5.0-rc; требуется C ≥ 2.5.0-rc. Единственная версия, удовлетворяющая
        // требованию, — prerelease: при запрещающей политике она не выбирается и pin-ом стать не может — доказанный
        // конфликт, а не неполнота метаданных.
        var result = Search(
            SearchFixtureScenarios.PrereleasePin().Build(),
            TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.5.0-rc,)")),
            PrereleasePolicy.Disallowed);

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.Empty(result.Incompleteness);
        Assert.Equal(1, result.Statistics.StatesEvaluated);
    }

    [Fact]
    public void T16_DisallowedPrerelease_ConflictNamesTheConstraintAndTheParentRange()
    {
        var result = Search(
            SearchFixtureScenarios.PrereleasePin().Build(),
            TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.5.0-rc,)")),
            PrereleasePolicy.Disallowed);

        AssertConflict(result, "C [2.5.0-rc, ) — requirements.json (constraints)", "C [2.0.0-rc, ) — зависимость A 1.0.0", ProvenVerdict);
    }

    [Fact]
    public void T16_AllowedPrerelease_CanBecomeAPin()
    {
        var result = Search(
            SearchFixtureScenarios.PrereleasePin().Build(),
            TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.5.0-rc,)")),
            PrereleasePolicy.Allowed);

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("C", "2.5.0-rc")], CatalogOf(result));
        Assert.Equal(("C", ConstraintStatus.Pinned, "2.5.0-rc"), ConstraintOn(result, "C"));
    }

    // ---- T15: группы net6.0, net8.0, net10.0 — для каждого запуска корректно выбираются кандидаты и группы ----

    [Theory]
    [InlineData("net6.0", "X6")]
    [InlineData("net8.0", "X8")]
    [InlineData("net10.0", "X10")]
    public void T15_GroupsPerTfm_AreChosenThroughSearch(string targetFramework, string expectedDependency)
    {
        // P 1.0.0 с группами net6.0 → X6, net8.0 → X8, net10.0 → X10 (и netstandard2.0 → XS); L в поиске не участвует.
        var result = Search(T15Fixture, TestRequirements.Roots(("P", "*")), targetFramework: targetFramework);

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("P", "1.0.0"), (expectedDependency, "1.0.0")], GraphOf(result));
        Assert.Equal([("P", "1.0.0")], CatalogOf(result));
    }

    // ---- T13: ранги root, чей ID есть в обеих секциях, считаются по пересечению его собственных диапазонов ----

    [Fact]
    public void T13_RanksComeFromTheOwnRangesOfTheRoot()
    {
        // packagea: * в packages и (,3.0.0) в constraints — кандидаты 2.0.0 и 1.0.0, ранг 2.0.0 равен 0; PackageB 1.0.0
        // (ранг 1) — единственная версия, совместимая с A ниже 3.0.0.
        var result = Search(T13Fixture, TestRequirements.Roots(("packagea", "*"), ("PackageB", "*")).WithConstraint("packagea", "(,3.0.0)"));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("packagea", "2.0.0", 0), ("PackageB", "1.0.0", 1)], RootsOf(result));
    }
}
