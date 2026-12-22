using System.Globalization;
using System.Text.RegularExpressions;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Пределы поиска (ТЗ §12: «Лимит поиска исчерпан; сообщить лучший найденный вариант, если есть, как Feasible с
/// причиной остановки»; ТЗ §13 T19: предел не подменяет доказанный отказ) и завершимость на adversarial входах
/// (ТЗ §10.2 п. 8–9; ТЗ §13 T14 «без зависания»).
/// </summary>
/// <remarks>
/// Часы — только вводимые (<see cref="SearchOptions.Elapsed"/>): предел времени проверяется перебором точек истечения
/// на управляемых часах, без единого реального ожидания. Числа оценок состояний — верхние границы из плана задачи 3
/// («Закрепляет SearchLimitTests…»); точные — там, где они следуют из правил статусов (0 или 1 оценка, предел
/// исчерпан ровно).
/// </remarks>
public sealed class SearchLimitTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    // ---- Предел по числу состояний ----

    [Fact]
    public void T19_Limit_StateLimitWithoutSolution_IsSearchLimitReached()
    {
        // Пример §7 под latest: первая оценка решения не даёт, второй уже не разрешено — предел исчерпан.
        var result = Search(T17(), Latest(BothRoots), new SearchOptions(maxStates: 1));

        Assert.Equal((SearchStatus.SearchLimitReached, SearchStopReason.StateLimit), (result.Status, result.StopReason));
        Assert.Empty(result.Catalog);
        Assert.Null(result.Graph);
        Assert.Equal((1, 1), (result.Statistics.StatesEvaluated, result.Statistics.MaxStates));
    }

    [Fact]
    public void T19_Limit_WithSolutionIsFeasible()
    {
        // Пример §7 под minimal: найден вариант с pin C 2.10.0, а 0-pin вариант не исследован — он не оптимальный.
        var result = Search(T17(), BothRoots, new SearchOptions(maxStates: 2));

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.StateLimit), (result.Status, result.StopReason));
        Assert.Equal("A 5.0.0 root 0 | B 4.0.0 root 0 | C 2.10.0 pin", Catalog(result));
        Assert.Equal((2, 2), (result.Statistics.StatesEvaluated, result.Statistics.MaxStates));
    }

    [Fact]
    public void T19_Limit_WithSolution_HasNoErrorDiagnostics()
    {
        // Найденный вариант допустим; причина остановки — предупреждение, а не ошибка.
        var result = Search(T17(), BothRoots, new SearchOptions(maxStates: 2));

        Assert.Equal(DiagnosticSeverity.Warning, Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached).Severity);
        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void T19_Limit_WithoutSolution_HasNoMessagesBesidesTheLimit()
    {
        // Для не исследованного пространства не доказано ни «невозможно», ни «не подтверждено из-за неполноты».
        var result = Search(T17(), Latest(BothRoots), new SearchOptions(maxStates: 1));

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticCode.SearchLimitReached, DiagnosticSeverity.Error), (diagnostic.Code, diagnostic.Severity));
    }

    [Fact]
    public void T19_Limit_DiagnosticNamesTheStateLimit()
    {
        var result = Search(T17(), Latest(BothRoots), new SearchOptions(maxStates: 1));

        Assert.Equal(SearchStopReason.StateLimit, result.StopReason);
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached);
        Assert.Matches(Token(result.Statistics.MaxStates), diagnostic.Message);
    }

    [Fact]
    public void T19_Limit_WithoutSolution_DiagnosticNamesEvaluatedStates()
    {
        // План задачи 3: «Error-диагностика SearchLimitReached называет предел, его значение и StatesEvaluated».
        // Предел сработал после первой оценки — сообщение не должно утверждать, что оценок не было.
        var result = Search(T17(), Latest(BothRoots), new SearchOptions(maxStates: 1));

        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached);
        Assert.Equal(1, result.Statistics.StatesEvaluated);
        Assert.DoesNotContain("состояний — 0", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(50)]
    public void T19_Limit_NeverExceeded(int maxStates)
    {
        SearchResult[] results =
        [
            Search(T10(), RootA, new SearchOptions(maxStates: maxStates)),
            Search(T17(), BothRoots, new SearchOptions(maxStates: maxStates)),
            Search(T17(), Latest(BothRoots), new SearchOptions(maxStates: maxStates)),
            Search(SearchFixtureScenarios.OddRing(7).Build(), RootX, new SearchOptions(maxStates: maxStates)),
        ];

        Assert.All(results, result => Assert.True(result.Statistics.StatesEvaluated <= maxStates, $"Оценок {result.Statistics.StatesEvaluated} при пределе {maxStates}"));
        Assert.All(results, result => Assert.Equal(maxStates, result.Statistics.MaxStates));
    }

    // ---- Предел не подменяет доказанные статусы ----

    [Theory]
    [InlineData(2)]
    [InlineData(50)]
    public void T19_Limit_UnsatisfiableWithinTheLimitStaysUnsatisfiable(int maxStates)
    {
        // Ромб без решения доказывается за одну оценку: не понадобившийся предел статус не меняет.
        var result = Search(T10(), RootA, new SearchOptions(maxStates: maxStates));

        Assert.Equal((SearchStatus.Unsatisfiable, SearchStopReason.Exhausted, 1), (result.Status, result.StopReason, result.Statistics.StatesEvaluated));
        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void T19_Limit_LongChainWithoutSolutionIsProvenInOneEvaluation(bool twoVersions)
    {
        // 72 пакета цепочки по одной пригодной версии: перебирать нечего, решения нет — и предел ни при чём.
        var result = Search(SearchFixtureScenarios.LongChain(70, twoVersions).Build(), TestRequirements.Roots(("A", "*")).Constraints(("Z", "[5.0.0,)")));

        Assert.Equal((SearchStatus.Unsatisfiable, 1), (result.Status, result.Statistics.StatesEvaluated));
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T19_Limit_UnsatisfiableWithinDefaultLimit()
    {
        // Широкий ромб без решения: доказанный отказ в пределах умолчания, а не SearchLimitReached.
        var result = Search(SearchFixtureScenarios.WideDiamond(10, satisfiable: false).Build(), RootA);

        Assert.Equal((SearchStatus.Unsatisfiable, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Empty(result.Incompleteness);
        Assert.True(result.Statistics.StatesEvaluated <= 1_600, $"Оценок {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T19_Limit_IncompleteMetadataWithinTheLimitStaysIncompleteMetadata()
    {
        // Обе подтверждённые версии A конфликтуют, непроверенная 3.0.0 могла бы дать решение: пространство
        // исчерпано за две оценки — предел не достигнут, статус определяется неполнотой.
        var result = Search(IncompleteWithTwoFailingVersions().Build(), C2, new SearchOptions(maxStates: 2));

        Assert.Equal((SearchStatus.IncompleteMetadata, SearchStopReason.Exhausted, 2), (result.Status, result.StopReason, result.Statistics.StatesEvaluated));
        Assert.NotEmpty(result.Incompleteness);
    }

    [Fact]
    public void T19_Limit_StateLimitWithIncompletenessAndNoSolution()
    {
        var result = Search(IncompleteWithTwoFailingVersions().Build(), C2, new SearchOptions(maxStates: 1));

        Assert.Equal((SearchStatus.SearchLimitReached, SearchStopReason.StateLimit, 1), (result.Status, result.StopReason, result.Statistics.StatesEvaluated));
        Assert.Empty(result.Conflicts);
        Assert.NotEmpty(result.Incompleteness);
    }

    // ---- Предел времени: управляемые часы, без ожидания ----

    public static TheoryData<string> TimeLimitCases() =>
        new()
        {
            { "t17/minimal" },
            { "t17/latest" },
            { "t10" },
            { "t14-cycle-with-fixed-point" },
        };

    /// <summary>Случаи с решением: истечение после находки даёт Feasible, до неё — SearchLimitReached.</summary>
    public static TheoryData<string> SolvableTimeLimitCases()
    {
        var data = new TheoryData<string>();
        foreach (var name in new[] { "t17/minimal", "t17/latest", "t14-cycle-with-fixed-point" })
        {
            data.Add(name);
        }

        return data;
    }

    /// <summary>Случаи без решения (полные данные): как ни истекай, решения не появится.</summary>
    public static TheoryData<string> UnsatisfiableTimeLimitCases() => new() { "t10" };

    [Theory]
    [MemberData(nameof(TimeLimitCases))]
    public void T19_Limit_TimeLimitAtEveryVisit_StopsByTimeLimitWithoutWaiting(string scenario)
    {
        // Часы истекают на n-м посещении состояния, n = 1..T, где T — число посещений полного поиска: каждый запуск
        // остановлен пределом времени и имеет статус без решения либо Feasible.
        var results = ExpireAtEveryVisit(scenario, Hour);

        Assert.NotEmpty(results);
        Assert.All(results, static result => Assert.Equal(SearchStopReason.TimeLimit, result.StopReason));
        Assert.All(results, static result => Assert.Contains(result.Status, new[] { SearchStatus.SearchLimitReached, SearchStatus.Feasible }));
    }

    [Theory]
    [MemberData(nameof(TimeLimitCases))]
    public void T19_Limit_TimeLimitWithoutSolution_IsSearchLimitReachedWithError(string scenario)
    {
        // Истечение до первой оценки: решения нет, причина — предел времени (Error), каталог пуст.
        var result = ExpireAtEveryVisit(scenario, Hour)[0];

        Assert.Equal((SearchStatus.SearchLimitReached, 0), (result.Status, result.Statistics.StatesEvaluated));
        Assert.Empty(result.Catalog);
        Assert.Empty(result.Conflicts);
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Theory]
    [MemberData(nameof(TimeLimitCases))]
    public void T19_Limit_TimeLimitDiagnosticNamesTheLimit(string scenario)
    {
        // Предел — 1 час; его значение в мс названо в сообщении о причине остановки.
        var results = ExpireAtEveryVisit(scenario, Hour);

        Assert.All(results, result => Assert.Matches(Token((int)Hour.TotalMilliseconds), Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached).Message));
    }

    [Theory]
    [MemberData(nameof(TimeLimitCases))]
    public void T19_Limit_TimeLimitWithoutSolution_DiagnosticNamesEvaluatedStates(string scenario)
    {
        // План задачи 3: «Error-диагностика SearchLimitReached называет предел, его значение и StatesEvaluated».
        // Число оценок (меньше сотни) отлично от значения предела и должно быть названо верно.
        var results = ExpireAtEveryVisit(scenario, Hour);

        Assert.All(results, result => Assert.Matches(Token(result.Statistics.StatesEvaluated), Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached).Message));
    }

    [Theory]
    [MemberData(nameof(SolvableTimeLimitCases))]
    public void T19_Limit_TimeLimitWithSolution_IsFeasibleWithReasonAsWarning(string scenario)
    {
        // Решение найдено, а пространство ещё не исчерпано: лучший найденный вариант — Feasible с причиной остановки.
        var feasible = ExpireAtEveryVisit(scenario, Hour).Where(static result => result.Status == SearchStatus.Feasible).ToArray();

        Assert.NotEmpty(feasible);
        Assert.All(feasible, static result => Assert.NotEmpty(result.Catalog));
        Assert.All(feasible, static result => Assert.NotNull(result.Graph));
        Assert.All(feasible, static result => Assert.Equal(DiagnosticSeverity.Warning, Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached).Severity));
        Assert.All(feasible, static result => Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
    }

    [Theory]
    [MemberData(nameof(SolvableTimeLimitCases))]
    public void T19_Limit_TimeLimit_FoundSolutionsAreValidAndNotBetterThanTheOptimum(string scenario)
    {
        var full = Full(scenario, Hour);

        Assert.Equal(SearchStatus.Optimal, full.Status);
        Assert.All(
            ExpireAtEveryVisit(scenario, Hour).Where(static result => result.Status == SearchStatus.Feasible),
            result =>
            {
                Assert.Empty(result.Resolution!.Violations);
                Assert.Empty(result.Resolution.UnreachablePins);
                Assert.True(ByObjective(result.Score!, full.Score!) >= 0, $"Найденный вариант лучше доказанного оптимума: {result.Score} против {full.Score}");
            });
    }

    [Theory]
    [MemberData(nameof(UnsatisfiableTimeLimitCases))]
    public void T19_Limit_TimeLimit_NeverInventsASolutionWhereThereIsNone(string scenario)
    {
        var results = ExpireAtEveryVisit(scenario, Hour);

        Assert.Equal(SearchStatus.Unsatisfiable, Full(scenario, Hour).Status);
        Assert.All(results, static result => Assert.Equal(SearchStatus.SearchLimitReached, result.Status));
        Assert.All(results, static result => Assert.Empty(result.Catalog));
    }

    [Theory]
    [MemberData(nameof(SolvableTimeLimitCases))]
    public void T19_Limit_TimeLimit_LaterExpiryNeverGivesAWorseSolution(string scenario)
    {
        var found = ExpireAtEveryVisit(scenario, Hour).Where(static result => result.Status == SearchStatus.Feasible).ToArray();

        Assert.NotEmpty(found);
        for (var i = 1; i < found.Length; i++)
        {
            Assert.True(ByObjective(found[i].Score!, found[i - 1].Score!) <= 0, $"Позднее истечение дало худший вариант: {found[i - 1].Score} → {found[i].Score}");
        }
    }

    // ---- Старшинство причин остановки: StateLimit, затем TimeLimit, затем NaturalResolutionLimit ----

    [Fact]
    public void T19_Limit_StopReason_StateLimitOutranksNaturalResolutionLimit()
    {
        // Естественное разрешение каждого состояния упирается в предел итераций, а перебор — в предел состояний.
        var result = Search(NaturalResolutionScenarios.T14DivergentCycle().Build(), PackageX, new SearchOptions(maxStates: 1, naturalResolution: new NaturalResolutionOptions(maxIterations: 1)));

        Assert.Equal((SearchStatus.SearchLimitReached, SearchStopReason.StateLimit, 1), (result.Status, result.StopReason, result.Statistics.StatesEvaluated));
    }

    [Fact]
    public void T19_Limit_StopReason_TimeLimitOutranksNaturalResolutionLimit()
    {
        // Часы истекают на последнем посещении полного поиска: предел естественного разрешения уже встречался.
        var snapshot = NaturalResolutionScenarios.T14DivergentCycle().Build();
        var natural = new NaturalResolutionOptions(maxIterations: 1);
        var visits = 0;
        Search(snapshot, PackageX, new SearchOptions(timeLimit: Hour, elapsed: () => { visits++; return TimeSpan.Zero; }, naturalResolution: natural));
        var visit = 0;
        var result = Search(snapshot, PackageX, new SearchOptions(timeLimit: Hour, elapsed: () => ++visit >= visits ? Hour : TimeSpan.Zero, naturalResolution: natural));

        Assert.Equal((SearchStatus.SearchLimitReached, SearchStopReason.TimeLimit), (result.Status, result.StopReason));
    }

    // ---- Отмена ----

    [Fact]
    public void T19_Cancellation_PreCanceledToken_Throws()
    {
        Assert.Throws<OperationCanceledException>(() => new SearchResolver(T17(), Net8, PrereleasePolicy.Disallowed).Search(BothRoots.Build(), new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(20)]
    [InlineData(60)]
    public void T19_Cancellation_MidSearch_ThrowsOperationCanceled(int cancelAtVisit)
    {
        // Отмена приходит между посещениями состояний: результат не выдаётся, как бы далеко ни зашёл поиск.
        var source = new CancellationTokenSource();
        var visits = 0;
        var searcher = new SearchResolver(SearchFixtureScenarios.OddRing(7).Build(), Net8, PrereleasePolicy.Disallowed, new SearchOptions(timeLimit: Hour, elapsed: () => CancelAfter(++visits == cancelAtVisit, source)));
        SearchResult? produced = null;

        Assert.Throws<OperationCanceledException>(() => produced = searcher.Search(RootX.Build(), source.Token));
        Assert.Null(produced);
    }

    // ---- Adversarial: завершимость и честные статусы ----

    [Fact]
    public void T14_Adversarial_RingOfTwentyPackages()
    {
        // Кольцо из 20 пакетов по 3 версии: наивный DFS уходил вглубь на 65 642 оценки. Один pin разрывает кольцо;
        // при равном числе pins и ранге выигрывает закрепление на позднем ID — в ординальном порядке это P9.
        var result = Search(SearchFixtureScenarios.Ring(20, versions: 3).Build(), RootX);

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal("P9 2.0.0 pin", Pins(result));
        Assert.True(result.Statistics.StatesEvaluated <= 10, $"Оценок {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T10_Adversarial_DiamondWithManyAlternatives()
    {
        var result = Search(SearchFixtureScenarios.WideDiamond(5, satisfiable: true).Build(), RootA);

        Assert.Equal((SearchStatus.Optimal, "A 1.0.0 root 0 | B 3.0.0 pin"), (result.Status, Catalog(result)));
        Assert.Equal([("A", "1.0.0"), ("B", "3.0.0"), ("C", "1.0.0"), ("D", "3.0.0")], Assignments(result.Resolution!));
        Assert.True(result.Statistics.StatesEvaluated <= 30, $"Оценок {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T14_Adversarial_CycleBetweenTransitivesWithConstraint()
    {
        // Цикл A ↔ B и ограничение внутри цикла: pin A 2.0.0 размыкает цикл, B покидает граф, ограничение перестаёт действовать.
        var result = Search(SearchFixtureScenarios.CycleWithConstraint().Build(), TestRequirements.Roots(("X", "*")).Constraints(("B", "[1.0.0,2.0.0)")));

        Assert.Equal((SearchStatus.Optimal, "A 2.0.0 pin | X 1.0.0 root 0"), (result.Status, Catalog(result)));
        Assert.Equal([("A", "2.0.0"), ("X", "1.0.0")], Assignments(result.Resolution!));
        Assert.Equal(ConstraintStatus.Absent, Assert.Single(result.ConstraintEvaluations).Status);
        Assert.True(result.Statistics.StatesEvaluated <= 8, $"Оценок {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T14_Adversarial_CyclicSystemWithoutSolution_HonestLimit()
    {
        // Нечётное кольцо решений не имеет, но доказать это дороже предела: честный SearchLimitReached, а не
        // выданное за доказанное отсутствие решения.
        var result = Search(SearchFixtureScenarios.OddRing(7).Build(), RootX, new SearchOptions(maxStates: 200));

        Assert.Equal((SearchStatus.SearchLimitReached, SearchStopReason.StateLimit, 200), (result.Status, result.StopReason, result.Statistics.StatesEvaluated));
        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Catalog);
    }

    [Fact]
    public void T14_Adversarial_OddRingOfThree_IsProvenWithinDefaultLimit()
    {
        var result = Search(SearchFixtureScenarios.OddRing(3).Build(), RootX);

        Assert.Equal((SearchStatus.Unsatisfiable, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Empty(result.Incompleteness);
        Assert.True(result.Statistics.StatesEvaluated <= 260, $"Оценок {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T14_Adversarial_PairOfPinsOnly()
    {
        var result = Search(SearchFixtureScenarios.T14PinPair().Build(), TestRequirements.Roots(("A", "*")).Constraints(("P", "[2.0.0]")));

        Assert.Equal((SearchStatus.Optimal, "A 1.0.0 root 0 | P 2.0.0 pin | Q 2.0.0 pin"), (result.Status, Catalog(result)));
        Assert.True(result.Statistics.StatesEvaluated <= 10, $"Оценок {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T14_Adversarial_IndependentPinsAreEnumeratedBySetsNotByOrders()
    {
        // Десять независимых пакетов, решение — десять pins на последнем уровне (2^10 = 1024 различных состояния).
        // Перебор по порядкам добавления pins посещал бы Σ_j P(10, j)·(11 − j) ≈ 19,7 млн состояний ради 1024 оценок —
        // предел MaxStates его не видел; перебор по множествам посещает не больше суммы чисел детей оценённых состояний.
        // Число посещений наблюдается через вводимые часы: они вызываются на каждом посещении состояния.
        const int Count = 10;
        var snapshot = SearchFixtureScenarios.IndependentPins(Count).Build();
        (string Id, string Range)[] constraints = [.. Enumerable.Range(0, Count).Select(static i => ($"C{i.ToString("D2", CultureInfo.InvariantCulture)}", "[2.0.0,)"))];
        var visits = 0;
        var result = Search(
            snapshot,
            TestRequirements.Roots(("R", "*")).Constraints(constraints),
            new SearchOptions(timeLimit: Hour, elapsed: () => { visits++; return TimeSpan.Zero; }));

        Assert.Equal((SearchStatus.Optimal, Count), (result.Status, result.Score!.PinCount));
        Assert.Equal(1 << Count, result.Statistics.StatesEvaluated);
        Assert.InRange(visits, 1, 8 * result.Statistics.StatesEvaluated);
    }

    [Fact]
    public void T01_Adversarial_ManyRoots()
    {
        // Десять независимых roots по три версии: теоретический оптимум находится за одну оценку.
        (string Id, string Range)[] roots = [.. Enumerable.Range(0, 10).Select(i => ($"R{i.ToString("D2", CultureInfo.InvariantCulture)}", "*"))];
        var result = Search(SearchFixtureScenarios.ManyRoots(10, 3).Build(), TestRequirements.Roots(roots));

        Assert.Equal((SearchStatus.Optimal, 1), (result.Status, result.Statistics.StatesEvaluated));
        Assert.Equal(10, result.Catalog.Count);
        Assert.All(result.Catalog.OfType<CatalogEntry.Root>(), static root => Assert.Equal(("3.0.0", 0), (root.Version.ToString(), root.Rank)));
    }

    [Fact]
    public void T19_Limit_IsDeterministic()
    {
        // Одинаковые пределы дважды — равные результаты, включая статистику.
        var first = Search(SearchFixtureScenarios.OddRing(7).Build(), RootX, new SearchOptions(maxStates: 200));
        var second = Search(SearchFixtureScenarios.OddRing(7).Build(), RootX, new SearchOptions(maxStates: 200));

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Equal(ExpireAtEveryVisit("t17/minimal", Hour)[^1], ExpireAtEveryVisit("t17/minimal", Hour)[^1]);
    }

    // ---- Помощники ----

    private static TestRequirementsBuilder RootA => TestRequirements.Roots(("A", "*"));

    private static TestRequirementsBuilder RootX => TestRequirements.Roots(("X", "*"));

    private static TestRequirementsBuilder PackageX => TestRequirements.Roots(("PackageX", "*"));

    // Пример §7: roots A и B, constraint C ≥ 2.10.0.
    private static TestRequirementsBuilder BothRoots => TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)"));

    private static TestRequirementsBuilder C2 => TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.0.0,)"));

    private static TestRequirementsBuilder Latest(TestRequirementsBuilder builder) => builder.Optimization(OptimizationStrategy.Latest);

    private static InMemorySnapshot T10() => SearchFixtureScenarios.T10().Build();

    private static InMemorySnapshot T17() => SearchFixtureScenarios.T17().Build();

    private static SearchResult Search(InMemorySnapshot snapshot, TestRequirementsBuilder requirements, SearchOptions? options = null) =>
        new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed, options).Search(requirements.Build());

    private static (InMemorySnapshot Snapshot, TestRequirementsBuilder Requirements) Scenario(string name) =>
        name switch
        {
            "t17/minimal" => (T17(), BothRoots),
            "t17/latest" => (T17(), Latest(BothRoots)),
            "t10" => (T10(), RootA),
            "t14-cycle-with-fixed-point" => (RepositoryFixtures.Load("t14-cycle-with-fixed-point.json").Snapshot, TestRequirements.Roots(("PackageX", "*"))),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Неизвестный случай."),
        };

    /// <summary>Полный поиск с заданными часами, которые никогда не истекают.</summary>
    private static SearchResult Full(string name, TimeSpan limit)
    {
        var (snapshot, requirements) = Scenario(name);
        return Search(snapshot, requirements, new SearchOptions(timeLimit: limit, elapsed: static () => TimeSpan.Zero));
    }

    /// <summary>
    /// Часы истекают ровно на n-м посещении состояния: результаты запусков для n = 1..T, где T — число посещений
    /// полного поиска с теми же часами.
    /// </summary>
    private static SearchResult[] ExpireAtEveryVisit(string name, TimeSpan limit)
    {
        var (snapshot, requirements) = Scenario(name);
        var visits = 0;
        Search(snapshot, requirements, new SearchOptions(timeLimit: limit, elapsed: () => { visits++; return TimeSpan.Zero; }));
        var results = new List<SearchResult>(visits);
        for (var expireAt = 1; expireAt <= visits; expireAt++)
        {
            var visit = 0;
            results.Add(Search(snapshot, requirements, new SearchOptions(timeLimit: limit, elapsed: () => ++visit >= expireAt ? limit : TimeSpan.Zero)));
        }

        return [.. results];
    }

    private static TimeSpan CancelAfter(bool cancel, CancellationTokenSource source)
    {
        if (cancel)
        {
            source.Cancel();
        }

        return TimeSpan.Zero;
    }

    // Сравнение оценок по целям §7 (меньше — лучше): меньше нуля — left лучше right.
    private static int ByObjective(ObjectiveScore left, ObjectiveScore right) =>
        left.Strategy == OptimizationStrategy.Minimal
            ? (left.PinCount, left.RankSum).CompareTo((right.PinCount, right.RankSum))
            : (left.RankSum, left.PinCount).CompareTo((right.RankSum, right.PinCount));

    private static string Catalog(SearchResult result) =>
        string.Join(" | ", result.Catalog.Select(static entry => entry switch
        {
            CatalogEntry.Root root => $"{root.Id} {root.Version} root {root.Rank}",
            CatalogEntry.Pin pin => $"{pin.Id} {pin.Version} pin",
            _ => throw new InvalidOperationException($"Неизвестный вид записи каталога: {entry.Kind}."),
        }));

    private static string Pins(SearchResult result) =>
        string.Join(" | ", result.Catalog.OfType<CatalogEntry.Pin>().Select(static pin => $"{pin.Id} {pin.Version} pin"));

    // Число отдельным токеном сообщения (запись в инвариантной культуре).
    private static string Token(int value) => $"(?<!\\d){Regex.Escape(value.ToString(CultureInfo.InvariantCulture))}(?!\\d)";

    // A: 1.0.0 → C [1.0.0,), 2.0.0 → C [5.0.0,), 3.0.0 — непроверенная; C: 1.0.0; constraints C [2.0.0,): обе
    // подтверждённые версии A ведут к доказанному конфликту, а непроверенная могла бы дать решение.
    private static SnapshotBuilder IncompleteWithTwoFailingVersions() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("C", "[5.0.0,)"))
                .Version("3.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
            .Package("C", p => p.Version("1.0.0"));
}
