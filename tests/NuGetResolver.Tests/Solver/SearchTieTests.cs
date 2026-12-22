using System.Globalization;
using System.Text.Json.Nodes;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Правило разрешения равенств (ТЗ §7: «При равной сумме и одинаковом количестве pins использовать стабильный порядок
/// ID и предпочтение более свежих root-версий; затем минимальные pin-версии по стабильному порядку ID.
/// Формализовать окончательное правило разрешения равенства в реализации и тестах») и детерминизм (ТЗ §1
/// «объяснимый, детерминированный результат»; ТЗ §5 «повторный запуск с одинаковыми требованиями, политикой и snapshot
/// даёт одинаковый XML»).
/// </summary>
/// <remarks>
/// Формальное правило плана задачи 3: (1) <c>minimal</c> — число pins, <c>latest</c> — сумма рангов; (2) другая из
/// двух величин; (3) вектор рангов roots лексикографически в стабильном порядке ID; (4) вектор pins по объединению ID
/// в стабильном порядке ID — «pin отсутствует» лучше, чем «pin есть», а при pin-е у обоих лучше меньшая NuGet-версия.
/// Стабильный порядок ID — порядок <see cref="PackageId"/> (ординальный без учёта регистра), одинаковый для ASCII
/// с порядком ключей; на не-ASCII буквах проверяется поведением поиска и независимостью от культуры.
/// </remarks>
public sealed class SearchTieTests
{
    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    // ---- Ключ 3: при равной сумме рангов — более свежий root с меньшим ID ----

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T26_Tie_RootRankVectorInIdOrder(OptimizationStrategy strategy)
    {
        // Допустимы {A 2.0.0, B 1.0.0} и {A 1.0.0, B 2.0.0} — обе с суммой рангов 1: вектор (0, 1) лексикографически
        // меньше (1, 0).
        var result = Search(SearchFixtureScenarios.TieRootVector().Build(), TestRequirements.Roots(("A", "*"), ("B", "*")).Optimization(strategy));

        Assert.Equal((SearchStatus.Optimal, "A 2.0.0 root 0 | B 1.0.0 root 1"), (result.Status, Catalog(result)));
        Assert.Equal((0, 1), (result.Score!.PinCount, result.Score.RankSum));
    }

    [Fact]
    public void T26_Tie_RootRankVector_BeforePinIds()
    {
        // Ключ 3 (вектор рангов) сравнивается раньше ключа 4 (pins): {A 2.0.0, B 1.0.0, pin Cb 2.0.0} с вектором (0, 1)
        // лучше {A 1.0.0, B 2.0.0, pin Zb 2.0.0} с вектором (1, 0), хотя ключ 4 в одиночку предпочёл бы поздний ID Zb.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("Za", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("Ca", "[1.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("Ca", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("Za", "[1.0.0,)")))
            .Package("Ca", p => p.Version("1.0.0", v => v.DependsOn("Cb", "[1.0.0,)")).Version("2.0.0"))
            .Package("Cb", p => p.Version("1.0.0", v => v.DependsOn("Ca", "[1.0.0,)")).Version("2.0.0"))
            .Package("Za", p => p.Version("1.0.0", v => v.DependsOn("Zb", "[1.0.0,)")).Version("2.0.0"))
            .Package("Zb", p => p.Version("1.0.0", v => v.DependsOn("Za", "[1.0.0,)")).Version("2.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*"), ("B", "*")));

        Assert.Equal((SearchStatus.Optimal, "A 2.0.0 root 0 | B 1.0.0 root 1 | Cb 2.0.0 pin"), (result.Status, Catalog(result)));
    }

    // ---- Ключ 4: минимальные pin-версии в стабильном порядке ID ----

    [Fact]
    public void T17_Tie_PinVersionMinimal()
    {
        // Пример §7 под latest: pin C 2.10.0 и pin C 3.0.0 оба дают допустимый граф — выбирается меньшая версия.
        var result = Search(SearchFixtureScenarios.T17().Build(), TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(OptimizationStrategy.Latest));

        Assert.Equal((SearchStatus.Optimal, "A 5.0.0 root 0 | B 4.0.0 root 0 | C 2.10.0 pin"), (result.Status, Catalog(result)));
    }

    [Fact]
    public void T17_Tie_AlternativePinOfTheLevelIsStrictlyWorseAndNeedsNoEvaluation()
    {
        // На уровне одного pin-а дети перебираются по возрастанию версии: C 2.10.0 находится первым, а альтернатива
        // C 3.0.0 при тех же pins, сумме рангов и векторе рангов отличается только четвёртым ключом — версией pin-а, —
        // т. е. строго хуже, и отсекается оценкой без оценки состояния. Равных оценок у разных состояний одной
        // комбинации не бывает: цель §7 — полный порядок (оценка различает состояния по вектору pins), поэтому
        // «при равной оценке ветвь не отсекается» относится лишь к повторному посещению состояния действующего
        // решения и ничем не наблюдается; отсечение всегда строгое (Compare > 0).
        var result = Search(SearchFixtureScenarios.T17().Build(), TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(OptimizationStrategy.Latest));

        Assert.Equal("C 2.10.0 pin", Pins(result));
        Assert.Equal((2, 1), (result.Statistics.StatesEvaluated, result.Statistics.ValidFound));
    }

    [Fact]
    public void T14_Tie_PinSetPrefersLaterIds()
    {
        // Доброкачественный цикл разрывается pin-ом PackageA 2.0.0 или PackageB 2.0.0 — оценки равны: на PackageA
        // «pin отсутствует» лучше, чем «pin есть», — выигрывает закрепление на позднем ID.
        var result = Search(RepositoryFixtures.Load("t14-benign-cycle.json").Snapshot, TestRequirements.Roots(("PackageX", "*")));

        Assert.Equal((SearchStatus.Optimal, "PackageB 2.0.0 pin"), (result.Status, Pins(result)));
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T26_Tie_TwoPinsOnDifferentIds_MinimumVersionsInIdOrder(OptimizationStrategy strategy)
    {
        // Допустимы {P 2.0.0, Q 1.0.0}, {P 1.0.0, Q 2.0.0} и {P 2.0.0, Q 2.0.0}: первым сравнивается pin с меньшим ID —
        // P 1.0.0 меньше P 2.0.0, даже если Q при этом выше.
        var result = Search(SearchFixtureScenarios.TwoPinTie().Build(), TestRequirements.Roots(("A", "*")).Optimization(strategy));

        Assert.Equal((SearchStatus.Optimal, "A 1.0.0 root 0 | P 1.0.0 pin | Q 2.0.0 pin"), (result.Status, Catalog(result)));
        Assert.True(result.Statistics.StatesEvaluated <= 12, $"Оценок состояний: {result.Statistics.StatesEvaluated}");
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T14_Tie_TwoPinsOnEvenRing(OptimizationStrategy strategy)
    {
        // Чётное кольцо: два pins на любых двух пакетах; «отсутствует» лучше «есть» с меньшего ID — закрепляются два
        // поздних ID, P2 и P3, минимальными версиями.
        var result = Search(SearchFixtureScenarios.EvenRing(4).Build(), TestRequirements.Roots(("X", "*")).Optimization(strategy));

        Assert.Equal((SearchStatus.Optimal, "P2 1.0.0 pin | P3 2.0.0 pin | X 1.0.0 root 0"), (result.Status, Catalog(result)));
    }

    // ---- Стабильный порядок ID: порядок PackageId — полный, без учёта регистра и культуры ----

    public static TheoryData<string, string> LaterIdCases() =>
        new()
        {
            { "PackageA", "PackageB" },
            { "a", "B" },
            { "Ядро", "база" },
            { "Xi", "Xı" },
            { "strasse", "straße" },
            { "Σ-alpha", "ς-beta" },
        };

    [Theory]
    [MemberData(nameof(LaterIdCases))]
    public void T26_Tie_StableIdOrderIsThePackageIdOrder(string first, string second)
    {
        // Оба одно-pin решения равны по первым трём ключам; порядок PackageId (ординальный без учёта регистра)
        // решает: закрепление на позднем ID выигрывает.
        var result = Search(BenignCycleWith(first, second).Build(), TestRequirements.Roots(("Root", "*")));

        Assert.Equal((SearchStatus.Optimal, $"{Later(first, second)} 2.0.0 pin"), (result.Status, Pins(result)));
    }

    // Поздний ID в порядке PackageId: «a» позже «B» (ординально без учёта регистра), «Ядро» позже «база».
    private static string Later(string first, string second) =>
        Comparer<PackageId>.Default.Compare(PackageId.Create(first), PackageId.Create(second)) < 0 ? second : first;

    [Fact]
    public void T03_Tie_IdsDifferingOnlyByCaseAreOnePackage()
    {
        // PackageId считает «pACKAGEa» и «PackageA» одним ID — и поиск тоже: регистр зависимостей на решение не влияет.
        var declared = Search(BenignCycleWith("PackageA", "PackageB").Build(), TestRequirements.Roots(("Root", "*")));
        var mixed = Search(BenignCycleWith("PackageA", "PackageB", invertDependencyCase: true).Build(), TestRequirements.Roots(("Root", "*")));

        Assert.Equal((declared.Status, Catalog(declared), declared.Score, declared.Graph), (mixed.Status, Catalog(mixed), mixed.Score, mixed.Graph));
        Assert.Equal("PackageB", Pins(declared).Split(' ')[0]);
    }

    [Fact]
    public void T03_Tie_DiagnosticsUseTheIndexSpellingOfIds()
    {
        // ID сравниваются без учёта регистра, но печатается написание пакета в индексе источника: регистр, которым
        // зависимость пишет ID, не должен попадать в диагностику.
        var declared = Search(BenignCycleWith("PackageA", "PackageB").Build(), TestRequirements.Roots(("Root", "*")));
        var mixed = Search(BenignCycleWith("PackageA", "PackageB", invertDependencyCase: true).Build(), TestRequirements.Roots(("Root", "*")));

        Assert.Equal(declared, mixed);
        Assert.DoesNotContain("pACKAGE", declared.ToString() + string.Join(" ", mixed.Catalog.OfType<CatalogEntry.Pin>().SelectMany(static pin => pin.Justification.WithoutPin.Select(static violation => violation.Message))), StringComparison.Ordinal);
    }

    [Fact]
    public void T03_ConflictMessagesNameTheDependencyTargetInTheIndexSpelling()
    {
        // Родитель пишет цель зависимости в другом регистре («packagec»), пакет объявлен как PackageC: строка конфликта
        // называет цель написанием индекса — «PackageC [3.0.0, ) — зависимость A 5.0.0».
        var declared = Search(UpperBoundConflict(invert: false).Build(), TestRequirements.Roots(("A", "*")).Constraints(("PackageC", "[2.10.0]")));

        Assert.Equal(SearchStatus.Unsatisfiable, declared.Status);
        Assert.Contains(declared.Conflicts, static conflict => conflict.Message.Contains("PackageC [3.0.0, ) — зависимость A 5.0.0", StringComparison.Ordinal));
        Assert.DoesNotContain(declared.ToString() + string.Join(" ", declared.Conflicts.Select(static conflict => conflict.Message)), "packagec", StringComparison.Ordinal);
    }

    [Fact]
    public void T03_ResultDoesNotDependOnTheCaseOfDependencyIds()
    {
        // Тот же репозиторий, все зависимости пишут ID в ином регистре: конфликт диапазонов и весь результат те же.
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("PackageC", "[2.10.0]"));

        Assert.Equal(
            Search(UpperBoundConflict(invert: false).Build(), requirements),
            Search(UpperBoundConflict(invert: true).Build(), requirements));
    }

    [Fact]
    public void T14_RepeatedStatesAreReportedInTheIndexSpelling()
    {
        // Расходящийся цикл, pins в котором исключены ограничениями: отказ объясняется повторяющимися состояниями
        // естественного выбора, и цикл назван написанием индекса — независимо от регистра зависимостей.
        var requirements = TestRequirements.Roots(("PackageX", "*")).Constraints(("PackageA", "[1.0.0]"), ("PackageB", "[1.0.0]"));
        var declared = Search(DivergentCycle(invert: false).Build(), requirements);
        var inverted = Search(DivergentCycle(invert: true).Build(), requirements);

        Assert.Equal(SearchStatus.Unsatisfiable, declared.Status);
        Assert.Contains(declared.Conflicts, static conflict => conflict.Message.Contains("по циклу PackageA → PackageB → PackageA", StringComparison.Ordinal));
        Assert.Contains(declared.Conflicts, static conflict => conflict.Message.Contains("PackageA=1.0.0, PackageB=2.0.0", StringComparison.Ordinal));
        Assert.Equal(declared, inverted);
    }

    public static TheoryData<string> DependencyCaseNames() =>
        new()
        {
            { "t03" }, { "t03-root" }, { "t04" }, { "t05" }, { "t06" }, { "t07" }, { "t08" }, { "t08-A5" }, { "t08-A4" }, { "t09" }, { "t10" },
            { "t11" }, { "t12" }, { "t13" }, { "t13-constraint" }, { "t14-benign" }, { "t14-divergent" }, { "t14-divergent-pins-excluded" },
            { "t14-fixed-point" }, { "t14-pin-pair" }, { "t14-resolved" }, { "t14-two-fixed-points" }, { "t17" }, { "t26" },
            { "t19-R" }, { "t19-T" }, { "t19-N" }, { "t19-X" }, { "t19-S1" }, { "t19-U1" }, { "t19-F1" },
        };

    [Theory]
    [MemberData(nameof(DependencyCaseNames))]
    public void T03_ResultIsIndependentOfTheCaseOfDependencyIds(string name)
    {
        // Тот же репозиторий, но каждая зависимость пишет ID цели в ином регистре, чем объявлен пакет: ID сравниваются
        // без учёта регистра, а печатаются написанием пакета — весь результат (каталог, граф, конфликты, неполнота,
        // диагностика, исключения) тот же. Сценарии — T03–T19: решения с pins и без, доказанный отказ, неполнота, циклы.
        var (fixture, requirements) = DependencyCase(name);
        var json = File.ReadAllText(RepositoryFixtures.PathOf(fixture));
        var inverted = WithInvertedDependencyCase(json);
        Assert.NotEqual(json, inverted);

        var expected = Search(RepositoryFixtures.Load(fixture).Snapshot, requirements);
        var actual = Search(RepositoryFixtures.LoadText(inverted, fixture).Snapshot, requirements);

        Assert.Equal(expected, actual);
    }

    // ---- Детерминизм ----

    [Theory]
    [InlineData("t17/minimal")]
    [InlineData("t17/latest")]
    [InlineData("t14-pin-pair")]
    [InlineData("t19-R")]
    [InlineData("tie-root-vector")]
    public void T18_SameInputsGiveEqualResults(string name)
    {
        var first = Run(name);
        var second = Run(name);

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Equal(first.Statistics, second.Statistics);
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T18_Tie_IndependentOfDeclarationOrder(OptimizationStrategy strategy)
    {
        // Пакеты, версии, зависимости и группы объявлены в прямом и обратом порядке — результат тот же.
        var requirements = TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(strategy);
        var forward = Search(ForwardOrder().Build(), requirements);
        var reversed = Search(ReversedOrder().Build(), requirements);

        Assert.Equal(forward, reversed);
    }

    [Fact]
    public void T22_Tie_IndependentOfSourceOrderWithoutPriority()
    {
        // Источники равнозначны (Unordered) и содержат одни и те же метаданные: порядок их объявления не важен.
        var requirements = TestRequirements.Roots(("A", "*"));
        var nugetFirst = Search(TwoIdenticalFeeds(nugetOrgFirst: true).Build(), requirements);
        var mirrorFirst = Search(TwoIdenticalFeeds(nugetOrgFirst: false).Build(), requirements);

        Assert.Equal((SearchStatus.Optimal, "A 2.0.0 root 0"), (nugetFirst.Status, Catalog(nugetFirst)));
        Assert.Equal(nugetFirst, mirrorFirst);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public void T18_Tie_IndependentOfCulture(string cultureName)
    {
        // В турецкой культуре «i» и «I» — не пара «строчная/прописная», в немецкой «ß» сортируется как «ss»: порядок
        // ID и результат поиска от культуры не зависят.
        var previous = CultureInfo.CurrentCulture;
        SearchResult[] expected;
        SearchResult[] actual;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            expected = CultureScenarios();

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            actual = CultureScenarios();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        Assert.Equal(expected, actual);
        Assert.Equal("Ядро 2.0.0 pin", Pins(actual[0]));
        Assert.Equal("straße 2.0.0 pin", Pins(actual[1]));
        Assert.Equal("Xı 2.0.0 pin", Pins(actual[2]));
    }

    // ---- Помощники ----

    private static SearchResult Search(InMemorySnapshot snapshot, TestRequirementsBuilder requirements, PrereleasePolicy policy = PrereleasePolicy.Disallowed) =>
        new SearchResolver(snapshot, Net8, policy).Search(requirements.Build(prerelease: policy));

    private static SearchResult Run(string name) =>
        name switch
        {
            "t17/minimal" => Search(SearchFixtureScenarios.T17().Build(), TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)"))),
            "t17/latest" => Search(SearchFixtureScenarios.T17().Build(), TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(OptimizationStrategy.Latest)),
            "t14-pin-pair" => Search(SearchFixtureScenarios.T14PinPair().Build(), TestRequirements.Roots(("A", "*")).Constraints(("P", "[2.0.0]"))),
            "t19-R" => Search(SearchFixtureScenarios.T19().Build(), TestRequirements.Roots(("R", "*"))),
            "tie-root-vector" => Search(SearchFixtureScenarios.TieRootVector().Build(), TestRequirements.Roots(("A", "*"), ("B", "*"))),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Неизвестный случай."),
        };

    private static SearchResult[] CultureScenarios() =>
    [
        Search(BenignCycleWith("Ядро", "база").Build(), TestRequirements.Roots(("Root", "*"))),
        Search(BenignCycleWith("strasse", "straße").Build(), TestRequirements.Roots(("Root", "*"))),
        Search(BenignCycleWith("Xi", "Xı").Build(), TestRequirements.Roots(("Root", "*"))),
        Search(SearchFixtureScenarios.T17().Build(), TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)"))),
        Search(SearchFixtureScenarios.TieRootVector().Build(), TestRequirements.Roots(("a", "*"), ("b", "*"))),
    ];

    // Root 1.0.0 → first [1.0.0,); first 1.0.0 → second [1.0.0,); second 1.0.0 → first [1.0.0,); у каждого есть 2.0.0
    // без зависимостей: цикл принимается restore только с двумя закреплёнными членами, и его разрывает любой один pin.
    private static SnapshotBuilder BenignCycleWith(string first, string second, bool invertDependencyCase = false) =>
        new SnapshotBuilder("net8.0")
            .Package("Root", p => p.Version("1.0.0", v => v.DependsOn(invertDependencyCase ? InvertedCase(first) : first, "[1.0.0,)")))
            .Package(first, p => p
                .Version("1.0.0", v => v.DependsOn(invertDependencyCase ? InvertedCase(second) : second, "[1.0.0,)"))
                .Version("2.0.0"))
            .Package(second, p => p
                .Version("1.0.0", v => v.DependsOn(invertDependencyCase ? InvertedCase(first) : first, "[1.0.0,)"))
                .Version("2.0.0"));

    // Тот же ID в другом регистре: PackageId сравнивается без учёта регистра.
    private static string InvertedCase(string id) =>
        string.Concat(id.Select(static c => char.IsLower(c) ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)));

    private static string Catalog(SearchResult result) =>
        string.Join(" | ", result.Catalog.Select(static entry => entry switch
        {
            CatalogEntry.Root root => $"{root.Id} {root.Version} root {root.Rank}",
            CatalogEntry.Pin pin => $"{pin.Id} {pin.Version} pin",
            _ => throw new InvalidOperationException($"Неизвестный вид записи каталога: {entry.Kind}."),
        }));

    private static string Pins(SearchResult result) =>
        string.Join(" | ", result.Catalog.OfType<CatalogEntry.Pin>().Select(static pin => $"{pin.Id} {pin.Version} pin"));

    // Сценарий по имени: фикстура и требования (фактические статусы — любые: равенство проверяется при любом исходе).
    private static (string Fixture, TestRequirementsBuilder Requirements) DependencyCase(string name)
    {
        const string T03 = SearchFixtureScenarios.T03Fixture;
        const string T08 = SearchFixtureScenarios.T08Fixture;
        const string T19 = SearchFixtureScenarios.T19Fixture;
        TestRequirementsBuilder Of(string roots, params (string Id, string Range)[] constraints) =>
            TestRequirements.Roots([.. roots.Split('|').Select(static part => part.Split('=')).Select(static pair => (pair[0], pair[1]))])
                .Constraints(constraints);
        return name switch
        {
            "t03" => (T03, TestRequirements.Roots(("packagea", "[1.0.0,3.0.0)")).WithConstraint("PackageA", "[2.10.0,)")),
            "t03-root" => (T03, Of("PackageA=*")),
            "t04" => (SearchFixtureScenarios.T04Fixture, Of("A=*", ("Zzz", "[2.10.0,)"))),
            "t05" => ("t05-constraint-satisfied-naturally.json", Of("PackageA=*", ("PackageC", "[2.0.0,)"))),
            "t06" => (SearchFixtureScenarios.T06Fixture, Of("A=*", ("C", "[2.10.0,)"))),
            "t07" => (SearchFixtureScenarios.T07Fixture, Of("A=*", ("C", "[2.10.0,)"))),
            "t08" => (T08, Of("A=*", ("C", "[2.10.0]"))),
            "t08-A5" => (T08, Of("A=[5.0.0]", ("C", "[2.10.0]"))),
            "t08-A4" => (T08, Of("A=[4.0.0]", ("C", "[2.10.0]"))),
            "t09" => ("t09-diamond-intersecting.json", Of("PackageA=*")),
            "t10" => (SearchFixtureScenarios.T10Fixture, Of("A=*")),
            "t11" => ("t11-pin-b-changes-graph.json", Of("PackageA=*", ("PackageB", "[2.0.0,)"), ("PackageD", "[2.0.0,)"))),
            "t12" => (SearchFixtureScenarios.T12Fixture, Of("A=*", ("B", "[2.0.0,)"), ("C", "[2.0.0,)"))),
            "t13" => ("t13-root-also-transitive.json", Of("PackageA=*|PackageB=*")),
            "t13-constraint" => ("t13-root-also-transitive.json", TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*")).WithConstraint("packagea", "(,3.0.0)")),
            "t14-benign" => ("t14-benign-cycle.json", Of("PackageX=*")),
            "t14-divergent" => ("t14-divergent-cycle.json", Of("PackageX=*")),
            "t14-divergent-pins-excluded" => ("t14-divergent-cycle.json", Of("PackageX=*", ("PackageA", "[1.0.0]"), ("PackageB", "[1.0.0]"))),
            "t14-fixed-point" => ("t14-cycle-with-fixed-point.json", Of("PackageX=*")),
            "t14-pin-pair" => (SearchFixtureScenarios.T14PinPairFixture, Of("A=*", ("P", "[2.0.0]"))),
            "t14-resolved" => ("t14-resolved-vs-unresolved.json", Of("PackageX=*")),
            "t14-two-fixed-points" => ("t14-two-fixed-points.json", Of("PackageX=*")),
            "t17" => (SearchFixtureScenarios.T17Fixture, Of("A=*|B=*", ("C", "[2.10.0,)"))),
            "t26" => (SearchFixtureScenarios.T26Fixture, Of("A=*|B=*")),
            "t19-R" => (T19, Of("R=*")),
            "t19-T" => (T19, Of("T=*")),
            "t19-N" => (T19, Of("N=*")),
            "t19-X" => (T19, Of("X=*")),
            "t19-S1" => (SearchFixtureScenarios.T19PinCandidatesFixture, Of("S1=*", ("S1C", "[2.10.0,)"))),
            "t19-U1" => (SearchFixtureScenarios.T19PinCandidatesFixture, Of("U1=*", ("C1", "[5.0.0,)"))),
            "t19-F1" => (SearchFixtureScenarios.T19PinCandidatesFixture, Of("F1A=*|F1B=*")),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Неизвестный случай."),
        };
    }

    // Тот же JSON фикстуры, но каждый ключ зависимости внутри groups записан в ином регистре.
    private static string WithInvertedDependencyCase(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        void Visit(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (var key in obj.Select(static pair => pair.Key).ToArray())
                    {
                        if (key == "groups" && obj[key] is JsonObject groups)
                        {
                            foreach (var framework in groups.Select(static pair => pair.Key).ToArray())
                            {
                                var dependencies = groups[framework]!.AsObject();
                                foreach (var id in dependencies.Select(static pair => pair.Key).ToArray())
                                {
                                    var range = dependencies[id];
                                    dependencies.Remove(id);
                                    dependencies[InvertedCase(id)] = range;
                                }
                            }
                        }
                        else
                        {
                            Visit(obj[key]);
                        }
                    }

                    break;

                case JsonArray array:
                    foreach (var item in array)
                    {
                        Visit(item);
                    }

                    break;
            }
        }

        Visit(root);
        return root.ToJsonString();
    }

    // A 5.0.0 → C [3.0.0,) (пакет объявлен как PackageC; при invert зависимость пишет packagec); C: 2.0.0, 2.10.0, 3.0.0.
    private static SnapshotBuilder UpperBoundConflict(bool invert) =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("5.0.0", v => v.DependsOn(Spelled("PackageC", invert), "[3.0.0,)")))
            .Package("PackageC", p => p.Versions("2.0.0", "2.10.0", "3.0.0"));

    // Расходящийся цикл t14-divergent-cycle: X → A ≥ 1.0.0; A 1.0.0 → B ≥ 1.0.0; A 2.0.0 → B ≥ 2.0.0; B 1.0.0 → A ≥ 2.0.0;
    // B 2.0.0 без зависимостей. При invert все зависимости пишут ID в ином регистре, чем объявлены пакеты.
    private static SnapshotBuilder DivergentCycle(bool invert) =>
        new SnapshotBuilder("net8.0")
            .Package("PackageX", p => p.Version("1.0.0", v => v.DependsOn(Spelled("PackageA", invert), "[1.0.0,)")))
            .Package("PackageA", p => p
                .Version("1.0.0", v => v.DependsOn(Spelled("PackageB", invert), "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn(Spelled("PackageB", invert), "[2.0.0,)")))
            .Package("PackageB", p => p
                .Version("1.0.0", v => v.DependsOn(Spelled("PackageA", invert), "[2.0.0,)"))
                .Version("2.0.0"));

    private static string Spelled(string id, bool invert) => invert ? InvertedCase(id) : id;

    // Пример §7 с двумя группами у A 5.0.0 и двумя зависимостями в группе net8.0 — в порядке объявления.
    private static SnapshotBuilder ForwardOrder() =>
        new SnapshotBuilder("net8.0", snapshotId: "declaration-order")
            .Package("A", p => p.Version("5.0.0", v => v
                .Group("net8.0").DependsOn("C", "[2.0.0,)").DependsOn("E", "[1.0.0,)")
                .Group("net6.0").DependsOn("C", "[1.0.0,)")))
            .Package("B", p =>
            {
                p.Version("3.0.0", v => v.DependsOn("C", "[3.0.0,)"));
                p.Version("4.0.0", v => v.DependsOn("E", "[1.0.0,)"));
            })
            .Package("C", p => p.Versions("2.0.0", "2.10.0", "3.0.0"))
            .Package("E", p => p.Version("1.0.0"));

    // Тот же репозиторий в обратом порядке: пакеты, версии, зависимости и группы.
    private static SnapshotBuilder ReversedOrder() =>
        new SnapshotBuilder("net8.0", snapshotId: "declaration-order")
            .Package("E", p => p.Version("1.0.0"))
            .Package("C", p => p.Versions("3.0.0", "2.10.0", "2.0.0"))
            .Package("B", p =>
            {
                p.Version("4.0.0", v => v.DependsOn("E", "[1.0.0,)"));
                p.Version("3.0.0", v => v.DependsOn("C", "[3.0.0,)"));
            })
            .Package("A", p => p.Version("5.0.0", v => v
                .Group("net6.0").DependsOn("C", "[1.0.0,)")
                .Group("net8.0").DependsOn("E", "[1.0.0,)").DependsOn("C", "[2.0.0,)")));

    // nuget.org и mirror без приоритета; A 2.0.0 и E 1.0.0 в обоих с одними и теми же метаданными; блоки источников
    // заданы явно — какой источник объявлен первым, на содержимое не влияет.
    private static SnapshotBuilder TwoIdenticalFeeds(bool nugetOrgFirst)
    {
        var builder = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered, "identical-feeds");
        if (nugetOrgFirst)
        {
            builder.Source(NuGetOrg).Source("mirror");
        }
        else
        {
            builder.Source("mirror").Source(NuGetOrg);
        }

        return builder
            .Package("A", p => p
                .From(NuGetOrg, b => b.Version("1.0.0").Version("2.0.0", v => v.DependsOn("E", "[1.0.0,)")))
                .From("mirror", b => b.Version("2.0.0", v => v.DependsOn("E", "[1.0.0,)"))))
            .Package("E", p => p
                .From(NuGetOrg, b => b.Version("1.0.0"))
                .From("mirror", b => b.Version("1.0.0")));
    }
}
