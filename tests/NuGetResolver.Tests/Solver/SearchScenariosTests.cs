using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;
using static NuGetResolver.Tests.Solver.SearchScenarioHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Помощники сценарных тестов поиска (задача 3): запуск поиска на фикстуре каталога или билдере и компактные
/// ожидания в терминах ТЗ — «ID версия» для каталога, строки «ID диапазон — источник» для конфликтов (ТЗ §12), —
/// а не внутреннего устройства результата.
/// </summary>
internal static class SearchScenarioHelpers
{
    /// <summary>
    /// Ищет лучший каталог на фикстуре каталога. TFM и политика prerelease требований должны совпасть с параметрами поиска.
    /// </summary>
    public static SearchResult Search(
        string fixture,
        TestRequirementsBuilder requirements,
        PrereleasePolicy policy = PrereleasePolicy.Disallowed,
        string targetFramework = "net8.0",
        SearchOptions? options = null) =>
        Search(RepositoryFixtures.Load(fixture).Snapshot, requirements, policy, targetFramework, options);

    /// <summary>Ищет лучший каталог на snapshot билдера.</summary>
    public static SearchResult Search(
        InMemorySnapshot snapshot,
        TestRequirementsBuilder requirements,
        PrereleasePolicy policy = PrereleasePolicy.Disallowed,
        string targetFramework = "net8.0",
        SearchOptions? options = null) =>
        new SearchResolver(snapshot, TargetFrameworks.ParseInput(targetFramework), policy, options)
            .Search(requirements.Build(targetFramework, policy));

    /// <summary>«ID версия» всех записей каталога — в порядке каталога (стабильный порядок ID).</summary>
    public static (string Id, string Version)[] CatalogOf(SearchResult result) =>
        [.. result.Catalog.Select(static entry => (entry.Id.Value, entry.Version.ToString()))];

    /// <summary>«ID версия» только дополнительных pins — в порядке каталога.</summary>
    public static (string Id, string Version)[] PinsOf(SearchResult result) =>
        [.. result.Catalog.OfType<CatalogEntry.Pin>().Select(static pin => (pin.Id.Value, pin.Version.ToString()))];

    /// <summary>«ID версия ранг» только обязательных записей roots — в порядке каталога.</summary>
    public static (string Id, string Version, int Rank)[] RootsOf(SearchResult result) =>
        [.. result.Catalog.OfType<CatalogEntry.Root>().Select(static root => (root.Id.Value, root.Version.ToString(), root.Rank))];

    /// <summary>Единственная Pin-запись каталога; иначе утверждение об «этом pin» бессмысленно.</summary>
    public static CatalogEntry.Pin ThePin(SearchResult result) => Assert.Single(result.Catalog.OfType<CatalogEntry.Pin>());

    /// <summary>«ID версия» пакетов графа лучшего решения — в порядке графа (по ID).</summary>
    public static (string Id, string Version)[] GraphOf(SearchResult result) => Assignments(result.Resolution!);

    /// <summary>
    /// Среди конфликтов есть хотя бы один, сообщение которого называет все перечисленные строки — участвующие
    /// диапазоны с источником каждого, вывод и итог (ТЗ §12: «указывать ограничения, участвующие в конфликте, и источник каждого»).
    /// </summary>
    public static void AssertConflict(SearchResult result, params string[] lines) =>
        Assert.Contains(result.Conflicts, violation => lines.All(line => violation.Message.Contains(line, StringComparison.Ordinal)));

    /// <summary>Оценка условного ограничения секции <c>constraints</c> для ID: статус и версия пакета.</summary>
    public static (string Id, ConstraintStatus Status, string? Version) ConstraintOn(SearchResult result, string id)
    {
        var evaluation = Assert.Single(result.ConstraintEvaluations, evaluation => evaluation.Constraint.TargetId.Equals(Id(id)));
        return (evaluation.Constraint.TargetId.Value, evaluation.Status, evaluation.Version?.ToString());
    }

    /// <summary>Диапазоны диагностики с секцией файла требований, если источник — requirements.json.</summary>
    public static (string Range, RequirementsSection? Section)[] RangesOf(Diagnostic diagnostic) =>
        [.. diagnostic.Constraints.Select(static constraint => (constraint.Range.ToString(), constraint.Source is ConstraintSource.FromRequirements requirements ? requirements.Section : (RequirementsSection?)null))];
}

/// <summary>
/// Сценарии поиска по версиям roots и pins (задача 3; ТЗ §13): T01 — root без зависимостей, T03 — ID в обеих секциях,
/// T04 — constraint-only отсутствует в графе, T10 — ромб с несовместимыми диапазонами, T13 — root одновременно
/// транзитивен, T14 — циклы и повторные состояния. Ожидания читаются в ТЗ (§6.1, §6.3, §7, §10.2, §12), а не в
/// устройстве движка; числа оценок состояний — точные для случаев 0–1 и верхние оценки для остальных.
/// </summary>
/// <remarks>
/// Сценарий с JSON-фикстурой покрывается файлом каталога (имя файла — по соглашению, с ID сценария), мелкие вариации —
/// билдерами <see cref="SearchFixtureScenarios"/>. Фикстуры t13 и t14-*.json созданы задачей 2; здесь они впервые
/// пропускаются через поиск, который вправе перебирать версии roots и добавлять pins.
/// </remarks>
public sealed class SearchScenariosTests
{
    private const string T01Fixture = SearchFixtureScenarios.T01Fixture;
    private const string T03Fixture = SearchFixtureScenarios.T03Fixture;
    private const string T04Fixture = SearchFixtureScenarios.T04Fixture;
    private const string T10Fixture = SearchFixtureScenarios.T10Fixture;
    private const string T13Fixture = "t13-root-also-transitive.json";
    private const string T14BenignFixture = "t14-benign-cycle.json";
    private const string T14DivergentFixture = "t14-divergent-cycle.json";
    private const string T14FixedPointFixture = "t14-cycle-with-fixed-point.json";
    private const string T14TwoFixedPointsFixture = "t14-two-fixed-points.json";
    private const string T14ResolvedVsUnresolvedFixture = "t14-resolved-vs-unresolved.json";
    private const string T19PinCandidatesFixture = SearchFixtureScenarios.T19PinCandidatesFixture;

    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    private const string ProvenVerdict = "Разрешение невозможно для net8.0.";

    private const string UnprovenVerdict = "Разрешение не подтверждено из-за неполноты метаданных для net8.0.";

    /// <summary>
    /// Доказанный отказ (ТЗ §12: <c>Unsatisfiable</c> — «доказано отсутствие допустимого решения при полной необходимой
    /// информации»): пробелов в метаданных нет, конфликты названы и ни один не сведён к неполноте.
    /// </summary>
    private static void AssertNoSolutionIsProven(SearchResult result)
    {
        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
        Assert.Empty(result.Incompleteness);
        Assert.NotEmpty(result.Conflicts);
        Assert.All(result.Conflicts, static conflict => Assert.DoesNotContain(UnprovenVerdict, conflict.Message, StringComparison.Ordinal));
    }

    // ---- T01: root без зависимостей, несколько версий — выбрана самая свежая подходящая, в каталоге одна запись ----

    [Fact]
    public void T01_RootWithoutDependencies_NewestVersionIsTheOnlyCatalogEntry()
    {
        var result = Search(T01Fixture, TestRequirements.Roots(("A", "*")));

        // ТЗ §13 T01: «Выбрана подходящая свежая версия, один PackageVersion»; в репозитории A: 1.0.0, 2.9.0, 2.10.0.
        Assert.Equal([("A", "2.10.0")], CatalogOf(result));
        Assert.Equal(FixedVersionKind.Root, Assert.Single(result.Catalog).Kind);
    }

    [Fact]
    public void T01_RootWithoutDependencies_SolutionIsProvenOptimal()
    {
        var result = Search(T01Fixture, TestRequirements.Roots(("A", "*")));

        Assert.Equal((SearchStatus.Optimal, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 0, RankSum: 0), result.Score);
        Assert.Empty(result.Incompleteness);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void T01_RootWithoutDependencies_ExactlyOneStateIsEvaluated()
    {
        var result = Search(T01Fixture, TestRequirements.Roots(("A", "*")));

        // Одна комбинация версий roots, и она допустима: перебирать нечего, уровни pins не нужны.
        Assert.Equal(1, result.Statistics.StatesEvaluated);
    }

    [Theory]
    [InlineData("*", "2.10.0")]
    [InlineData("[1.0.0,)", "2.10.0")]
    [InlineData("[1.0.0,2.10.0)", "2.9.0")]
    [InlineData("[1.0.0,2.9.0)", "1.0.0")]
    [InlineData("(,2.10.0]", "2.10.0")]
    public void T01_RangePicksHighestSuitableVersionInsideRange(string range, string expected)
    {
        var result = Search(T01Fixture, TestRequirements.Roots(("A", range)));

        // 2.10.0 > 2.9.0 по NuGet: строковый порядок поставил бы на первое место 2.9.0.
        Assert.Equal([("A", expected)], CatalogOf(result));
    }

    [Fact]
    public void T01_ExactVersion_IsSelectedWithRankZero()
    {
        var result = Search(T01Fixture, TestRequirements.Roots(("A", "[2.9.0]")));

        // Точная версия — единственный кандидат root, её ранг свежести 0.
        Assert.Equal([("A", "2.9.0", 0)], RootsOf(result));
    }

    [Theory]
    [InlineData("*", "2.10.0")]
    [InlineData("[2.10.0.0]", "2.10.0")]
    [InlineData("[2.9.0.0]", "2.9.0")]
    [InlineData("[1.0]", "1.0.0")]
    public void T01_VersionIsPrintedAsTheIndexNormalizesIt(string range, string expected)
    {
        // В индексе версии записаны «1.0», «2.10.0.0», «2.9.0»: равные версии совпадают по NuGet, а в каталог
        // попадает нормализованное написание — не «2.10.0.0».
        var result = Search(SearchFixtureScenarios.VersionSpellings().Build(), TestRequirements.Roots(("A", range)));

        Assert.Equal([("A", expected)], CatalogOf(result));
    }

    [Fact]
    public void T01_VersionsAreComparedByNuGetNotAsStrings()
    {
        var result = Search(SearchFixtureScenarios.VersionSpellings().Build(), TestRequirements.Roots(("A", "*")));

        var ranking = Assert.Single(result.Freshness);
        Assert.Equal("A", ranking.Id.Value);
        Assert.Equal(["2.10.0", "2.9.0", "1.0.0"], ranking.NewestFirst.Select(static version => version.ToString()));
    }

    // ---- T03: ID в packages и constraints в разном регистре — одно центральное значение из пересечения ----

    [Theory]
    [InlineData("packagea", "PackageA", "packagea")]
    [InlineData("PACKAGEA", "packagea", "PACKAGEA")]
    public void T03_IdInBothSectionsInDifferentCase_GivesOneEntryFromIntersection(string packagesId, string constraintsId, string catalogId)
    {
        // Пересечение [1.0.0,3.0.0) ∩ [2.10.0,) по версиям 1.0.0, 2.10.0, 3.0.0 даёт единственного кандидата 2.10.0.
        var result = Search(T03Fixture, TestRequirements.Roots((packagesId, "[1.0.0,3.0.0)")).WithConstraint(constraintsId, "[2.10.0,)"));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([(catalogId, "2.10.0")], CatalogOf(result));
        Assert.Equal(FixedVersionKind.Root, Assert.Single(result.Catalog).Kind);
    }

    [Fact]
    public void T03_RootInBothSections_OnlyIntersectionCandidatesGetARank()
    {
        var result = Search(T03Fixture, TestRequirements.Roots(("packagea", "[1.0.0,3.0.0)")).WithConstraint("PackageA", "[2.10.0,)"));

        // ТЗ §7: кандидаты root — допустимые его собственными диапазонами, а собственных диапазонов два.
        var ranking = Assert.Single(result.Freshness);
        Assert.Equal("packagea", ranking.Id.Value);
        Assert.Equal(["2.10.0"], ranking.NewestFirst.Select(static version => version.ToString()));
        Assert.Equal(0, Assert.Single(result.Catalog.OfType<CatalogEntry.Root>()).Rank);
    }

    [Fact]
    public void T03_EmptyIntersection_IsResolutionErrorWithoutReadingTheSnapshot()
    {
        var snapshot = RepositoryFixtures.Load(T03Fixture).Snapshot;

        // Пустое пересечение — ошибка разрешения (Unsatisfiable), а не ошибка ввода: вход корректен.
        var result = Search(snapshot, TestRequirements.Roots(("packagea", "[1.0.0,2.0.0)")).WithConstraint("PACKAGEA", "[3.0.0,)"));

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(0, result.Statistics.StatesEvaluated);
        Assert.Equal(0, snapshot.Calls.Count);
    }

    [Fact]
    public void T03_EmptyIntersection_DiagnosesBothRangesWithTheirSections()
    {
        var result = Search(T03Fixture, TestRequirements.Roots(("packagea", "[1.0.0,2.0.0)")).WithConstraint("PACKAGEA", "[3.0.0,)"));

        // ТЗ §6.3: «пустое пересечение — ошибка разрешения с диагностикой обоих диапазонов»; §12 — источник каждого.
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(DiagnosticCode.NoIntersectingVersions, conflict.Diagnostic!.Code);
        Assert.Equal(
            [("[1.0.0, 2.0.0)", RequirementsSection.Packages), ("[3.0.0, )", RequirementsSection.Constraints)],
            RangesOf(conflict.Diagnostic));
        AssertConflict(result, "requirements.json (packages)", "requirements.json (constraints)", ProvenVerdict);
    }

    [Fact]
    public void T03_IntersectionWithoutAnEligibleVersion_IsAnEmptyDomainNotAnIntersectionError()
    {
        // Пересечение диапазонов непусто ([2.0.0,) лежит в [1.0.0,)), но единственная версия в нём подтверждённо
        // недоступна: доказанное отсутствие кандидата — не «пересечение диапазонов пусто» и не неполнота.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p =>
            {
                p.Version("1.0.0");
                p.Version("2.0.0", static v => v.Unavailable(404));
            })
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "[1.0.0,)")).WithConstraint("A", "[2.0.0,)"));

        AssertNoSolutionIsProven(result);
        Assert.DoesNotContain(result.Conflicts, static conflict => conflict.Kind == ViolationKind.IncomingRangesConflict);
    }

    // ---- T04: constraint-only отсутствует в графе — не попадает в каталог и не требует наличия в feeds ----

    [Fact]
    public void T04_ConstraintOnlyAbsentFromGraph_IsNotInTheCatalog()
    {
        var result = Search(T04Fixture, TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[2.10.0,)")));

        Assert.Equal([("A", "1.0.0")], CatalogOf(result));
        Assert.Equal(FixedVersionKind.Root, Assert.Single(result.Catalog).Kind);
    }

    [Fact]
    public void T04_ConstraintOnlyAbsentFromGraph_IsNotRequestedFromFeeds()
    {
        var snapshot = RepositoryFixtures.Load(T04Fixture).Snapshot;

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[2.10.0,)")));

        // ТЗ §13 T04: «не требует наличия пакета в feeds» — Zzz нет в репозитории, и поиск об этом не спрашивает.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.False(snapshot.Calls.WasRequested(Id("Zzz")));
    }

    [Fact]
    public void T04_ConstraintOnlyAbsentFromGraph_IsEvaluatedAsAbsent()
    {
        var result = Search(T04Fixture, TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[2.10.0,)")));

        Assert.Equal(("Zzz", ConstraintStatus.Absent, (string?)null), ConstraintOn(result, "Zzz"));
        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.PinAdded);
    }

    [Fact]
    public void T04_ConstraintOnlyAbsentFromGraph_DoesNotMakeTheResultIncomplete()
    {
        var result = Search(T04Fixture, TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[2.10.0,)")));

        // «Статус — не IncompleteMetadata» (задача 3): отсутствие отсутствующего пакета — не пробел в метаданных.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T04_ConstraintOnlyPackageWithIncompleteFeedData_IsNeitherReadNorPinned()
    {
        // Zzz есть в репозитории, но его индекс неполон, а версия не проверена; A от него не зависит — данные Zzz не нужны.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0"))
            .Package("Zzz", p => p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure).Version("9.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[1.0.0,)")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0")], CatalogOf(result));
        Assert.Empty(result.Incompleteness);
        Assert.False(snapshot.Calls.WasRequested(Id("Zzz")));
    }

    [Fact]
    public void T04_AvailableConstraintOnlyPackage_IsNotPinnedWhenAbsentFromGraph()
    {
        // Критерий готовности MVP (ТЗ §13): «Создание отсутствующей зависимости только на основании constraint невозможно»:
        // Zzz [2.10.0,) есть в feeds и полностью пригоден, но никто от него не зависит — pin не возникает.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0"))
            .Package("Zzz", p => p.Version("2.10.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[2.10.0,)")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0")], CatalogOf(result));
        Assert.Equal([("A", "1.0.0")], GraphOf(result));
        Assert.Equal(("Zzz", ConstraintStatus.Absent, (string?)null), ConstraintOn(result, "Zzz"));
    }

    [Fact]
    public void T04_ConstraintOnlyMentionedByUnverifiedVersionOnly_IsNotRequested()
    {
        // Zzz упомянут только внутри непроверенной версии U4B 2.0.0; в естественном графе его нет.
        var snapshot = RepositoryFixtures.Load(T19PinCandidatesFixture).Snapshot;

        var result = Search(snapshot, TestRequirements.Roots(("U4", "*")).Constraints(("Zzz", "[5.0.0,)")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("U4", "1.0.0")], CatalogOf(result));
        Assert.Empty(result.Incompleteness);
        Assert.False(snapshot.Calls.WasRequested(Id("Zzz")));
    }

    // ---- T04 / T19: пакет, достижимый только через версии, которые поиск не выбирает ----

    [Fact]
    public void T04_PackageBehindInadmissibleVersion_IsNotRequestedAndDoesNotBlockTheProvenFailure()
    {
        // A → B; у B версии 1.0.0 и 2.0.0 → Z; constraints B [3.0.0,). Естественная B 1.0.0 нарушает ограничение, а pin
        // возможен только на 2.0.0, которая его тоже нарушает, — отказа не избежать. Z достижим только через B 2.0.0:
        // версия, отсечённая пользовательским ограничением, не входит ни в одно допустимое решение, поэтому Z не входит
        // ни в одно состояние поиска — поиск не запрашивает его данные (здесь состояние ациклично, и естественное
        // разрешение их тоже не читает), и они не превращают доказанный отказ в неполноту (ТЗ §13 T04 «не требует
        // наличия пакета в feeds»; §9.5: неполнота блокирует, только если могла повлиять).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0").Version("2.0.0", v => v.DependsOn("Z", "[1.0.0,)")))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("B", "[3.0.0,)"), ("Z", "[2.10.0,)")));

        AssertNoSolutionIsProven(result);
        Assert.Contains(result.Conflicts, static conflict => conflict.Kind == ViolationKind.ConstraintViolated && conflict.Package!.Value == "B");
        Assert.False(snapshot.Calls.WasRequested(Id("Z")), "Пакет Z запрошен у snapshot, хотя не входит ни в одно состояние поиска.");
    }

    [Fact]
    public void T04_PackageBehindVersionCutByRootRange_IsNotRequestedAndDoesNotBlockTheProvenFailure()
    {
        // То же, но версия-родитель B 2.0.0 отсечена ребром root: A → B [1.0.0,2.0.0). Отказ — по ограничению C [5.0.0,)
        // при единственной версии C 1.0.0.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,2.0.0)").DependsOn("C", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0").Version("2.0.0", v => v.DependsOn("Z", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("C", "[5.0.0,)")));

        AssertNoSolutionIsProven(result);
        Assert.False(snapshot.Calls.WasRequested(Id("Z")), "Пакет Z запрошен у snapshot, хотя не входит ни в одно состояние поиска.");
    }

    [Fact]
    public void T04_UnreachedPackageWithMissingIndex_DoesNotMakeAProvenOptimumFeasible()
    {
        // Решение из двух pins — пара P 2.0.0 и Q 2.0.0 (T14). B достигнут, но его версия 2.0.0 → Z отсечена
        // ограничением B [1.0.0,2.0.0): Z не входит ни в один граф. Индекс Z не собран, но данные Z не могли бы изменить
        // результат — оптимум доказан, собирать Z не требуется, и обоснования pins не спорят с собственными нарушениями.
        var result = Search(PairWithUnreached(constraintOnB: true).Build(), PairWithUnreachedRequirements(constraintOnB: true));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("P", "2.0.0"), ("Q", "2.0.0")], PinsOf(result));
        Assert.Empty(result.Incompleteness);
        Assert.All(result.Catalog.OfType<CatalogEntry.Pin>(), static pin =>
        {
            Assert.True(pin.Justification.Proven, $"{pin}: необходимость не доказана при статусе {SearchStatus.Optimal}");
            Assert.All(pin.Justification.WithoutPin, violation => Assert.EndsWith(ProvenVerdict, violation.Message, StringComparison.Ordinal));
        });
    }

    [Fact]
    public void T04_UnreachedPackageBehindAnUnpinnedVersion_DoesNotMakeAProvenOptimumFeasible()
    {
        // То же без ограничения на B: Z появился бы в графе лишь после ещё одного pin-а (B 2.0.0) — три pins против
        // двух, такое решение хуже. Естественный выбор берёт B всегда 1.0.0 (минимум пригодных в [1.0.0,)), поэтому
        // данные Z и здесь не влияют на результат.
        var result = Search(PairWithUnreached(constraintOnB: false).Build(), PairWithUnreachedRequirements(constraintOnB: false));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("P", "2.0.0"), ("Q", "2.0.0")], PinsOf(result));
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T19_UnknownVersionUnderACycle_BlocksOptimality()
    {
        // Контроль к двум предыдущим: неполнота пакета под циклом блокирует доказательство. X → A; A 1.0.0 → B,
        // A 2.0.0 → p; B 1.0.0 → A; у p единственная версия не проверена. Решение — пара pins A 1.0.0 и B 1.0.0 (цикл
        // принимается лишь с двумя закреплёнными членами). Будь p доступна, pin A 2.0.0 разомкнул бы цикл — один pin
        // вместо двух: неполнота могла изменить результат, оптимум не доказан (ТЗ §9.5, §13 T19).
        var result = Search(CycleWithUnknownDownstream(pAvailable: false).Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal(SearchStatus.Feasible, result.Status);
        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0")], PinsOf(result));
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, "p", "1.0.0"), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));

        // Контроль: с доступной p оптимум — один pin A 2.0.0.
        var world = Search(CycleWithUnknownDownstream(pAvailable: true).Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal((SearchStatus.Optimal, 1), (world.Status, world.Score!.PinCount));
        Assert.Equal([("A", "2.0.0")], PinsOf(world));
    }

    [Fact]
    public void T19_UnknownVersionUnderACycle_BlocksOptimalityEvenWhenNoEvaluatedStateReachesThePackage()
    {
        // То же правило, когда p не достигается ни в одном оценённом состоянии: её неполнота попадает в результат только
        // из состояния без pins. Цикл X ↔ C с одним закреплённым членом (X); синхронная итерация осциллирует, и фаза 2
        // выбирает наименьшую неподвижную точку из двух: H = (A 2.0.0, C 1.0.0) — отклоняемый цикл — и
        // G = (A 1.0.0, C 2.0.0) — ациклическая, но с p (A 1.0.0 → p). При неизвестной p точка G проигрывает по числу
        // неразрешённых, и естественный граф — цикл H. Первый же кандидат уровня, pin C 1.0.0, принимает цикл H
        // (закреплены X и C), не меняя A, а остальные кандидаты отсекаются оценкой: оценены ровно два состояния, и в
        // обоих p не достигнута. Объясняющий проход фазы 2 затрагивает p — вершину полного потенциального графа по
        // A 1.0.0; p достижима от членов цикла, которые меняют версии между неподвижными точками, и её данные решают,
        // какая точка наименьшая: будь p доступна, естественный граф был бы ациклическим G без pins. Найденный pin не
        // доказан ни как необходимый, ни как оптимальный (ТЗ §9.5, §13 T19).
        var result = Search(CycleWithAlternativeFixedPoint(pAvailable: false).Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal(SearchStatus.Feasible, result.Status);
        Assert.Equal([("C", "1.0.0")], PinsOf(result));
        Assert.Equal(2, result.Statistics.StatesEvaluated);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, "p", "1.0.0"), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));

        // Контроль: с доступной p наименьшая неподвижная точка — ациклическая G, оптимум — граф без pins.
        var world = Search(CycleWithAlternativeFixedPoint(pAvailable: true).Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal((SearchStatus.Optimal, 0), (world.Status, world.Score!.PinCount));
    }

    [Fact]
    public void T19_Unsatisfiable_ConflictsAreProvenEvenWhenACycleStateTouchedAnUnrelatedGap()
    {
        // Отказ доказан, но состояние без pins содержит отклоняемый цикл A ↔ B, и фаза 2 естественного разрешения
        // строит свой потенциальный граф по всем пригодным версиям — в том числе по A 2.0.0 → Z — и затрагивает Z,
        // индекс которого не собран. Для поиска Z к состоянию не относится (не достигнут; A 2.0.0 отсечена ограничением
        // A [1.0.0,2.0.0), так что в графе поиска под циклом Z не лежит): неполноты нет, отказ доказан, и конфликты
        // перерисовываются доказанным итогом — статус «Unsatisfiable» не спорит с итогом «не подтверждено из-за
        // неполноты» (ТЗ §12, §13: доказанная невозможность и недостаток информации не смешиваются).
        var snapshot = CycleWithUnrelatedGap().Build();

        var result = Search(snapshot, TestRequirements.Roots(("X", "*")).Constraints(("C", "[5.0.0,)"), ("A", "[1.0.0,2.0.0)")));

        AssertNoSolutionIsProven(result);
        Assert.Contains(result.Conflicts, static conflict => conflict.Kind == ViolationKind.DependencyCycleDetected);
        Assert.Contains(result.Conflicts, static conflict => conflict.Kind == ViolationKind.ConstraintViolated && conflict.Package!.Value == "C");
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(ProvenVerdict, conflict.Message, StringComparison.Ordinal));
    }

    // ---- T10: ромб с несовместимыми диапазонами — перебор альтернатив, ошибка при отсутствии решения ----

    [Fact]
    public void T10_DiamondWithIncompatibleRanges_ReportsUnsatisfiable()
    {
        var result = Search(T10Fixture, TestRequirements.Roots(("A", "*")));

        // B 1.0.0 → D [1.0.0,2.0.0), C 1.0.0 → D [2.0.0,): пересечение пусто, у B и C по одной версии.
        AssertNoSolutionIsProven(result);
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(ProvenVerdict, conflict.Message, StringComparison.Ordinal));
        Assert.Null(result.Graph);
        Assert.Empty(result.Catalog);
    }

    [Fact]
    public void T10_DiamondWithIncompatibleRanges_ConflictNamesBothRangesWithTheirParents()
    {
        var result = Search(T10Fixture, TestRequirements.Roots(("A", "*")));

        // ТЗ §12: участвующие ограничения и источник каждого — какой версии родителя принадлежит диапазон.
        var conflict = Assert.Single(
            result.Conflicts,
            conflict => conflict.Kind == ViolationKind.DependencyTargetMissing && conflict.Package!.Value == "D");
        Assert.Equal(
            [("[1.0.0, 2.0.0)", "B"), ("[2.0.0, )", "C")],
            conflict.Constraints.Select(static constraint => (constraint.Range.ToString(), ((ConstraintSource.FromDependency)constraint.Source).Parent.Id.Value)));
        AssertConflict(result, "D [1.0.0, 2.0.0) — зависимость B 1.0.0", "D [2.0.0, ) — зависимость C 1.0.0", "Пересечение диапазонов пусто.", ProvenVerdict);
    }

    [Fact]
    public void T10_DiamondWithIncompatibleRanges_NoPinCanRepairIt()
    {
        var result = Search(T10Fixture, TestRequirements.Roots(("A", "*")));

        // Ни один pin не помогает: D 1.0.0 не проходит ребро C, D 2.0.0 — ребро B, а B и C единственны.
        Assert.Equal(1, result.Statistics.StatesEvaluated);
    }

    [Fact]
    public void T10_AlternativesAreEnumerated_PinOnOneParentRepairsTheDiamond()
    {
        // B 2.0.0 → D [2.0.0,) согласуется с C 1.0.0 → D [2.0.0,): конфликт снимается одним pin-ом.
        var result = Search(SearchFixtureScenarios.T10(withAlternative: true).Build(), TestRequirements.Roots(("A", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0")], CatalogOf(result));
        Assert.Equal([("A", "1.0.0"), ("B", "2.0.0"), ("C", "1.0.0"), ("D", "2.0.0")], GraphOf(result));
    }

    [Fact]
    public void T10_AlternativesAreEnumerated_WithinFewEvaluations()
    {
        var result = Search(SearchFixtureScenarios.T10(withAlternative: true).Build(), TestRequirements.Roots(("A", "*")));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 6);
    }

    [Fact]
    public void T10_SharedDependencyOfTwoRoots_APinCannotSatisfyBothDisjointEdges()
    {
        // D 1.0.0 проходит ребро A, D 2.0.0 — ребро B: закреплённая версия обязана удовлетворять каждому ребру (ТЗ §6.1
        // п. 4), поэтому pin на D конфликт не снимает; другие версии корней отсутствуют.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("D", "[2.0.0,)")))
            .Package("D", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*"), ("B", "*")));

        AssertNoSolutionIsProven(result);
        Assert.Equal(1, result.Statistics.StatesEvaluated);
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T10_RootAlternativesOnASharedDependency_AreEnumerated(OptimizationStrategy strategy)
    {
        // Свежая пара {A 2.0.0, B 2.0.0} несовместима на D и не лечится pin-ом; перебираются версии корней, и находится
        // единственная пара с суммой рангов 1: A 2.0.0 с B 1.0.0.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)"));
                p.Version("2.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)"));
            })
            .Package("B", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)"));
                p.Version("2.0.0", v => v.DependsOn("D", "[2.0.0,)"));
            })
            .Package("D", p => p.Versions("1.0.0", "2.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*"), ("B", "*")).Optimization(strategy));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "2.0.0"), ("B", "1.0.0")], CatalogOf(result));
        Assert.Equal(new ObjectiveScore(strategy, PinCount: 0, RankSum: 1), result.Score);
    }

    [Fact]
    public void T10_DirectDependencyDoesNotWin_TheConflictIsNotBypassed()
    {
        // ТЗ §6.1 п. 7: «Не зависеть от обхода конфликтующих диапазонов с помощью Direct Dependency Wins». Обычный NuGet
        // взял бы D 1.0.0 по прямой зависимости A с предупреждением; здесь это недопустимо, pin на D нарушает одно из рёбер.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)").DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("D", "[5.0.0,)")))
            .Package("D", p => p.Versions("1.0.0", "5.0.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")));

        AssertNoSolutionIsProven(result);
        Assert.Null(result.Graph);
    }

    // ---- T13: root одновременно транзитивен — остаётся в выходном каталоге ----

    [Fact]
    public void T13_RootAlsoTransitive_IsListedOnceAsRoot()
    {
        var result = Search(T13Fixture, TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageA", "3.0.0"), ("PackageB", "2.0.0")], CatalogOf(result));
        Assert.All(result.Catalog, static entry => Assert.Equal(FixedVersionKind.Root, entry.Kind));
    }

    [Fact]
    public void T13_RootAlsoTransitive_HasASingleNodeInTheGraph()
    {
        var result = Search(T13Fixture, TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*")));

        Assert.All(new[] { "PackageA", "PackageB" }, id => Assert.Equal(1, NodeCount(result.Resolution!, id)));
        Assert.Equal(2, result.Resolution!.Graph!.Packages.Count);
    }

    // ---- T14: циклы зависимостей и повторные состояния — корректная диагностика, без зависания ----

    [Fact]
    public void T14_BenignCycleIsFixedByOnePin()
    {
        // X → A; A 1.0.0 ↔ B 1.0.0 — цикл без закреплённых членов restore отклоняет; pin B 2.0.0 разрывает его.
        var result = Search(T14BenignFixture, TestRequirements.Roots(("PackageX", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageB", "2.0.0"), ("PackageX", "1.0.0")], CatalogOf(result));
        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0"), ("PackageX", "1.0.0")], GraphOf(result));
    }

    [Fact]
    public void T14_BenignCycle_PinIsJustifiedByTheRejectedCycle()
    {
        var result = Search(T14BenignFixture, TestRequirements.Roots(("PackageX", "*")));

        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.CycleRejected, true), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Equal([ViolationKind.DependencyCycleDetected], pin.Justification.WithoutPin.Select(static violation => violation.Kind));
    }

    [Fact]
    public void T14_BenignCycle_IsResolvedWithinFewEvaluations()
    {
        var result = Search(T14BenignFixture, TestRequirements.Roots(("PackageX", "*")));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 5);
    }

    [Fact]
    public void T14_DivergentCycleIsRepairedByPin_NotReportedAsNoSolution()
    {
        // Наивный пересчёт зацикливается (нет неподвижной точки), но решение существует: pin B 2.0.0.
        var result = Search(T14DivergentFixture, TestRequirements.Roots(("PackageX", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageB", "2.0.0"), ("PackageX", "1.0.0")], CatalogOf(result));
    }

    [Fact]
    public void T14_DivergentCycle_IsResolvedWithinFewEvaluations()
    {
        var result = Search(T14DivergentFixture, TestRequirements.Roots(("PackageX", "*")));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 5);
    }

    [Fact]
    public void T14_CycleWithFixedPoint_NeedsTwoPins()
    {
        // Единственная неподвижная точка {A 3.0.0, B 3.0.0} — цикл без закреплённых членов, restore его отклоняет;
        // одним pin-ом цикл не принять (A 2.0.0 тянет B 2.0.0, а тот — A ≥ 1.0.0: цикл с одним закреплённым), нужны два.
        var result = Search(T14FixedPointFixture, TestRequirements.Roots(("PackageX", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0"), ("PackageX", "1.0.0")], CatalogOf(result));
        Assert.Equal([("PackageA", "1.0.0"), ("PackageB", "2.0.0")], PinsOf(result));
    }

    [Fact]
    public void T14_CycleWithFixedPoint_IsResolvedWithinBoundedEvaluations()
    {
        var result = Search(T14FixedPointFixture, TestRequirements.Roots(("PackageX", "*")));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 15);
    }

    [Fact]
    public void T14_TwoFixedPointsNeedNoPin()
    {
        var result = Search(T14TwoFixedPointsFixture, TestRequirements.Roots(("PackageX", "*")));

        // Неподвижные точки {A 1.0.0, B 2.0.0} и {A 2.0.0, B 1.0.0} ациклические и равны по цели §7 (pins и ранги roots):
        // каталог — только root, без pins; в графе обе версии различны.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageX", "1.0.0")], CatalogOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 0, RankSum: 0), result.Score);
        var versions = GraphOf(result).Where(static package => package.Id is "PackageA" or "PackageB").Select(static package => package.Version).Order(StringComparer.Ordinal);
        Assert.Equal(["1.0.0", "2.0.0"], versions);
    }

    [Fact]
    public void T14_ResolvedVersusUnresolvedFixedPoint_ResolvedOneIsChosen()
    {
        var result = Search(T14ResolvedVsUnresolvedFixture, TestRequirements.Roots(("PackageX", "*")));

        // Полностью разрешённая неподвижная точка {A 2.0.0, B 2.0.0} ациклическая — pins не нужны.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("PackageX", "1.0.0")], CatalogOf(result));
        Assert.Equal([("PackageA", "2.0.0"), ("PackageB", "2.0.0"), ("PackageX", "1.0.0")], GraphOf(result));
    }

    [Fact]
    public void T14_SelfLoopWithoutAlternative_IsUnsatisfiable()
    {
        // B 1.0.0 → B [1.0.0,): петля; restore отклоняет её при любом числе pins.
        var result = Search(SearchFixtureScenarios.SelfLoop().Build(), TestRequirements.Roots(("A", "*")));

        AssertNoSolutionIsProven(result);
        Assert.Contains(result.Conflicts, static conflict => conflict.Kind == ViolationKind.DependencyCycleDetected);
    }

    [Fact]
    public void T14_SelfLoopOnTheRoot_IsUnsatisfiable()
    {
        // Петля на самом root: restore отклоняет её при любом числе pins.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("X", "*")));

        AssertNoSolutionIsProven(result);
        Assert.Contains(result.Conflicts, static conflict => conflict.Kind == ViolationKind.DependencyCycleDetected);
    }

    [Fact]
    public void T14_SelfLoopWithoutAlternative_EndsWithinFewEvaluations()
    {
        var result = Search(SearchFixtureScenarios.SelfLoop().Build(), TestRequirements.Roots(("A", "*")));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 3);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void T14_OddRing_IsUnsatisfiable(int size)
    {
        // Кольцо требует двухцветной раскраски: нечётное кольцо нельзя раскрасить, цикл нельзя ни принять, ни разомкнуть.
        var result = Search(SearchFixtureScenarios.OddRing(size).Build(), TestRequirements.Roots(("X", "*")));

        AssertNoSolutionIsProven(result);
    }

    [Fact]
    public void T14_OddRing_EndsWithinBoundedEvaluations()
    {
        var result = Search(SearchFixtureScenarios.OddRing(5).Build(), TestRequirements.Roots(("X", "*")));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 260);
    }

    [Fact]
    public void T14_EvenRingNeedsTwoPins()
    {
        var result = Search(SearchFixtureScenarios.EvenRing(4).Build(), TestRequirements.Roots(("X", "*")));

        // Цикл из четырёх членов принимается restore лишь с двумя закреплёнными; минимальные версии в стабильном порядке ID.
        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("P2", "1.0.0"), ("P3", "2.0.0"), ("X", "1.0.0")], CatalogOf(result));
        Assert.Equal([("P2", "1.0.0"), ("P3", "2.0.0")], PinsOf(result));
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 2, RankSum: 0), result.Score);
    }

    [Fact]
    public void T14_EvenRing_IsResolvedWithinBoundedEvaluations()
    {
        var result = Search(SearchFixtureScenarios.EvenRing(4).Build(), TestRequirements.Roots(("X", "*")));

        Assert.InRange(result.Statistics.StatesEvaluated, 1, 16);
    }

    [Fact]
    public void T14_CycleOfTwoRoots_IsAcceptedWithoutPins()
    {
        // Оба члена цикла — roots: стандартный restore принимает такой цикл (не менее двух членов закреплены).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("Y", "[1.0.0,)")))
            .Package("Y", p => p.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("X", "*"), ("Y", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("X", "1.0.0"), ("Y", "1.0.0")], CatalogOf(result));
        Assert.Equal(2, result.Resolution!.Graph!.Packages.Count);
    }

    /// <summary>
    /// Цикл P ↔ Q сценария T14 (A 1.0.0 → Q [1.0.0,); Q 1.0.0 → P [3.0.0,), Q 2.0.0 → P [2.0.0,); P 1.0.0 → Q [1.0.0,2.0.0),
    /// P 2.0.0 → Q [2.0.0,), P 3.0.0 без зависимостей) и A → B [1.0.0,): B 1.0.0 без зависимостей, B 2.0.0 → Z [1.0.0,);
    /// индекс Z не собран. При <paramref name="constraintOnB"/> ограничение B [1.0.0,2.0.0) отсекает версию, ведущую к Z.
    /// Решение обоих запусков — пара pins P 2.0.0 и Q 2.0.0; Z в графе не бывает.
    /// </summary>
    private static SnapshotBuilder PairWithUnreached(bool constraintOnB) =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("Q", "[1.0.0,)").DependsOn("B", "[1.0.0,)")))
            .Package("P", p => p
                .Version("1.0.0", v => v.DependsOn("Q", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.DependsOn("Q", "[2.0.0,)"))
                .Version("3.0.0"))
            .Package("Q", p => p
                .Version("1.0.0", v => v.DependsOn("P", "[3.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("P", "[2.0.0,)")))
            .Package("B", p => p.Version("1.0.0").Version("2.0.0", v => v.DependsOn("Z", "[1.0.0,)")))
            .Package("Z", p => p.IndexNotCollected(NuGetOrg));

    private static TestRequirementsBuilder PairWithUnreachedRequirements(bool constraintOnB) =>
        TestRequirements.Roots(("A", "*")).Constraints(constraintOnB
            ? [("P", "[2.0.0]"), ("B", "[1.0.0,2.0.0)")]
            : [("P", "[2.0.0]")]);

    /// <summary>
    /// Цикл X → A ↔ B: X 1.0.0 → A [1.0.0,), A 1.0.0 → B [1.0.0,), B 1.0.0 → A [1.0.0,); A 2.0.0 размыкает цикл, но
    /// тянет p [1.0.0,). У p единственная версия 1.0.0 — не проверена либо (при <paramref name="pAvailable"/>) доступна.
    /// </summary>
    private static SnapshotBuilder CycleWithUnknownDownstream(bool pAvailable) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")).Version("2.0.0", v => v.DependsOn("p", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("p", p => p.Version("1.0.0", v =>
            {
                if (!pAvailable)
                {
                    v.AvailabilityUnknown(AvailabilityReason.NotChecked);
                }
            }));

    /// <summary>
    /// Цикл X ↔ C с одним закреплённым членом и две неподвижные точки: X 1.0.0 → A [1.0.0,) и C [1.0.0,);
    /// A 1.0.0 → C [2.0.0,) и p [1.0.0,), A 2.0.0 без зависимостей; C 1.0.0 → A [2.0.0,) и X [1.0.0,), C 2.0.0 без
    /// зависимостей. У p единственная версия 1.0.0 — не проверена либо (при <paramref name="pAvailable"/>) доступна.
    /// Неподвижные точки: H = (A 2.0.0, C 1.0.0) — цикл X ↔ C, который restore отклоняет, и G = (A 1.0.0, C 2.0.0) —
    /// ациклическая, тянет p; синхронная итерация между ними осциллирует.
    /// </summary>
    private static SnapshotBuilder CycleWithAlternativeFixedPoint(bool pAvailable) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)").DependsOn("p", "[1.0.0,)"))
                .Version("2.0.0"))
            .Package("C", p => p
                .Version("1.0.0", v => v.DependsOn("A", "[2.0.0,)").DependsOn("X", "[1.0.0,)"))
                .Version("2.0.0"))
            .Package("p", p => p.Version("1.0.0", v =>
            {
                if (!pAvailable)
                {
                    v.AvailabilityUnknown(AvailabilityReason.NotChecked);
                }
            }));

    /// <summary>
    /// Цикл A ↔ B без закреплённых членов и отказ по ограничению C [5.0.0,) при единственной версии C: X 1.0.0 →
    /// A [1.0.0,) и C [1.0.0,); A 1.0.0 → B [1.0.0,), A 2.0.0 → Z [1.0.0,); B 1.0.0 → A [1.0.0,); Z без собранного
    /// индекса. Запуск: X *, constraints C [5.0.0,), A [1.0.0,2.0.0) — Unsatisfiable: C нельзя удовлетворить, а цикл
    /// принять можно лишь парой pins, которая ограничения не меняет. A 2.0.0 отсечена ограничением, так что Z в графе
    /// поиска не достижим; фаза 2 естественного разрешения в циклических состояниях читает индекс Z по своему полному
    /// потенциальному графу.
    /// </summary>
    private static SnapshotBuilder CycleWithUnrelatedGap() =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")).Version("2.0.0", v => v.DependsOn("Z", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0"))
            .Package("Z", p => p.IndexNotCollected(NuGetOrg));

    /// <summary>
    /// Цикл X → A → X с единственным root-членом: X 1.0.0 → A [1.0.0,), A 1.0.0 → X [1.0.0,); при
    /// <paramref name="withAlternative"/> у A есть ещё 2.0.0 без зависимости от X.
    /// </summary>
    private static SnapshotBuilder CycleWithSingleRootMember(bool withAlternative = true) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)"));
                if (withAlternative)
                {
                    p.Version("2.0.0");
                }
            });

    [Fact]
    public void T14_CycleWithASingleRootMember_IsRejectedWithoutPins()
    {
        // Предпосылка сценария: среди членов цикла один root, и restore отклоняет такой граф.
        var natural = Resolve(
            CycleWithSingleRootMember().Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.Contains(natural.Violations, static violation => violation.Kind == ViolationKind.DependencyCycleDetected);
    }

    [Fact]
    public void T14_CycleWithASingleRootMember_IsAcceptedWithOnePin()
    {
        // Решения без pins нет; pin делает второй член цикла закреплённым — restore принимает цикл с двумя
        // закреплёнными членами (root и pin). Более свежая альтернатива A 2.0.0, размыкающая цикл, даёт то же число pins.
        var result = Search(CycleWithSingleRootMember().Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal(new ObjectiveScore(OptimizationStrategy.Minimal, PinCount: 1, RankSum: 0), result.Score);
    }

    [Fact]
    public void T14_CycleWithASingleRootMember_PinTakesTheMinimalVersion()
    {
        // ТЗ §7, цель 3: «при прочих равных минимизировать версии дополнительных pins» — 1.0.0, а не 2.0.0.
        var result = Search(CycleWithSingleRootMember().Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal([("A", "1.0.0")], PinsOf(result));
        Assert.Equal([("A", "1.0.0"), ("X", "1.0.0")], GraphOf(result));
        var pin = ThePin(result);
        Assert.Equal((PinReasonKind.CycleRejected, true), (pin.Justification.Kind, pin.Justification.Proven));
        Assert.Equal([ViolationKind.DependencyCycleDetected], pin.Justification.WithoutPin.Select(static violation => violation.Kind));
    }

    [Fact]
    public void T14_CycleWithASingleRootMember_SoleVersionIsAPinCandidate()
    {
        // Единственная версия пакета на цикле — законный кандидат в pins: без pin-а цикл отклонён.
        var result = Search(CycleWithSingleRootMember(withAlternative: false).Build(), TestRequirements.Roots(("X", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal([("A", "1.0.0")], PinsOf(result));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void T14_LongChainWithoutSolution_EndsInOneEvaluation(bool twoVersions)
    {
        // Цепочка из 72 пакетов: подходящей версии Z нет, а промежуточные пакеты по одной версии — перебирать нечего.
        var result = Search(SearchFixtureScenarios.LongChain(70, twoVersions).Build(), TestRequirements.Roots(("A", "*")).Constraints(("Z", "[5.0.0,)")));

        AssertNoSolutionIsProven(result);
        Assert.Equal(1, result.Statistics.StatesEvaluated);
    }
}
