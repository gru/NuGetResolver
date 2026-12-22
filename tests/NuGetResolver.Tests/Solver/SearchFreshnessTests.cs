using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Метрика свежести (ТЗ §7 «Метрика свежести»: для каждого root — отсортированный по NuGet-версии список кандидатов,
/// допустимых его собственными диапазонами, TFM и prerelease-политикой, с учётом подтверждённой скачиваемости,
/// до межпакетных конфликтов; rank 0 — самый свежий; сумма рангов — по фиксированному набору roots; транзитивный граф
/// переменного размера не оценивается).
/// </summary>
/// <remarks>
/// Ожидания читаются из текста §7: в список не входят версии вне диапазона, запрещённые prerelease, несовместимые с TFM
/// и подтверждённо недоступные; непроверенные (<c>Unknown</c>) не выбираются и в ранги не входят; версия в двух feeds —
/// один кандидат; root, чей ID есть и в <c>packages</c>, и в <c>constraints</c>, ранжируется по пересечению диапазонов
/// (план задачи 3); версия root, конфликтующая с другим root, в списке остаётся.
/// </remarks>
public sealed class SearchFreshnessTests
{
    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    // ---- Ранги: по убыванию NuGet-версии, 0 — самый свежий ----

    [Fact]
    public void T01_Freshness_RanksNewestFirstByNuGetOrder()
    {
        // 2.10.0 > 2.9.0 по NuGet: строковый порядок дал бы обратный.
        var result = Search(SearchFixtureScenarios.T01().Build(), TestRequirements.Roots(("A", "*")));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal("A: 2.10.0, 2.9.0, 1.0.0", Freshness(result));
        Assert.Equal("A 2.10.0 root 0", Catalog(result));
    }

    [Theory]
    [InlineData("*", "2.10.0", 0, "2.10.0, 2.9.0, 1.0.0")]
    [InlineData("[1.0.0,2.10.0)", "2.9.0", 0, "2.9.0, 1.0.0")]
    [InlineData("[2.9.0]", "2.9.0", 0, "2.9.0")]
    [InlineData("[1.0.0,)", "2.10.0", 0, "2.10.0, 2.9.0, 1.0.0")]
    [InlineData("(,2.10.0)", "2.9.0", 0, "2.9.0, 1.0.0")]
    [InlineData("[1.0.0,2.9.0]", "2.9.0", 0, "2.9.0, 1.0.0")]
    public void T01_Freshness_ListsOnlyVersionsOfTheOwnRange(string range, string chosen, int rank, string ranking)
    {
        var result = Search(SearchFixtureScenarios.T01().Build(), TestRequirements.Roots(("A", range)));

        Assert.Equal($"A: {ranking}", Freshness(result));
        Assert.Equal($"A {chosen} root {rank}", Catalog(result));
    }

    [Fact]
    public void T08_Freshness_ConflictingRootVersionStillRanks()
    {
        // Пример T08: под A 5.0.0 и A 4.0.0 решения нет, но обе версии — собственные кандидаты root; выбранная
        // A 3.0.0 — третья по свежести.
        var result = Search(SearchFixtureScenarios.T08().Build(), TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0]")));

        Assert.Equal("A: 5.0.0, 4.0.0, 3.0.0", Freshness(result));
        Assert.Equal("A 3.0.0 root 2 | C 2.10.0 pin", Catalog(result));
        Assert.Equal((1, 2), (result.Score!.PinCount, result.Score.RankSum));
    }

    // ---- Собственные диапазоны: пересечение обеих секций ----

    [Fact]
    public void T03_Freshness_RootInBothSectionsRanksOverIntersection()
    {
        // ID в packages и constraints (в разном регистре): кандидаты — версии, допустимые обоими диапазонами.
        var result = Search(SearchFixtureScenarios.T03().Build(), TestRequirements.Roots(("packagea", "[1.0.0,3.0.0)")).WithConstraint("PackageA", "[2.10.0,)"));

        Assert.Equal("packagea: 2.10.0", Freshness(result));
        Assert.Equal("packagea 2.10.0 root 0", Catalog(result));
    }

    [Fact]
    public void T17_Freshness_OneRankingPerRootInIdOrderWithTheInputSpelling()
    {
        var repository = SearchFixtureScenarios.ManyRoots(2, 2).BuildRepository();

        // Roots объявлены в порядке, обратном порядку ID; написание — как в секции packages.
        var result = Search(repository.Snapshot, TestRequirements.Roots(("r01", "*"), ("R00", "*")));

        Assert.Equal(["R00", "r01"], result.Freshness.Select(static ranking => ranking.Id.Value).ToArray());
        Assert.Equal("R00: 2.0.0, 1.0.0 | r01: 2.0.0, 1.0.0", Freshness(result));
    }

    // ---- Одна версия в двух feeds — один кандидат ----

    [Fact]
    public void T22_Freshness_VersionInTwoFeedsCountsOnce()
    {
        // A 2.0.0 есть и в nuget.org, и в mirror: в ранговом списке одна запись, ранги не сдвинуты повтором.
        var repository = SearchFixtureScenarios.TwoFeedsSameVersion().BuildRepository();

        var result = Search(repository.Snapshot, TestRequirements.Roots(("A", "*")));

        Assert.Equal("A: 2.0.0, 1.0.0", Freshness(result));
        Assert.Equal("A 2.0.0 root 0", Catalog(result));
    }

    [Fact]
    public void T22_Freshness_VersionInTwoFeedsDoesNotShiftRanks()
    {
        // nuget.org: 1.0.0, 2.0.0, 3.0.0; mirror: те же 2.0.0 и 3.0.0. Повторы не сдвигают ранг: 2.0.0 — ранг 1.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source("mirror")
            .Package("A", p => p
                .Versions("1.0.0", "2.0.0", "3.0.0")
                .From("mirror", b => b.Versions("2.0.0", "3.0.0")))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "[1.0.0,3.0.0)")));

        Assert.Equal("A: 2.0.0, 1.0.0", Freshness(result));
        Assert.Equal("A 2.0.0 root 0", Catalog(result));
    }

    // ---- TFM, prerelease-политика и подтверждённая скачиваемость ----

    [Fact]
    public void T15_Freshness_TfmIncompatibleVersionIsNotARankCandidate()
    {
        // 3.0.0 — только lib/net472: для net8.0 она не кандидат, и 2.0.0 — самый свежий.
        var result = Search(SearchFixtureScenarios.TfmIncompatibleNewest().Build(), TestRequirements.Roots(("B", "*")));

        Assert.Equal((SearchStatus.Optimal, "B: 2.0.0"), (result.Status, Freshness(result)));
        Assert.Equal("B 2.0.0 root 0", Catalog(result));
    }

    [Fact]
    public void T15_Freshness_ExclusionsNameTheTfmIncompatibleVersion()
    {
        // ТЗ §5: отчёт называет причины исключения версий — подтверждённая несовместимость с TFM входит в результат.
        var result = Search(SearchFixtureScenarios.TfmIncompatibleNewest().Build(), TestRequirements.Roots(("B", "*")));

        Assert.Contains(result.Exclusions, static exclusion => exclusion.Code == DiagnosticCode.FrameworkIncompatible && exclusion.Version?.Version.ToString() == "3.0.0");
    }

    [Theory]
    [InlineData(PrereleasePolicy.Disallowed, "A: 2.0.0, 1.0.0", "A 2.0.0 root 0")]
    [InlineData(PrereleasePolicy.Allowed, "A: 2.5.0-rc, 2.0.0, 1.0.0", "A 2.5.0-rc root 0")]
    public void T16_Freshness_PrereleasePolicyAppliesToTheRanking(PrereleasePolicy policy, string ranking, string catalog)
    {
        var result = Search(SearchFixtureScenarios.PrereleaseRoot().Build(), TestRequirements.Roots(("A", "*")), policy);

        Assert.Equal((SearchStatus.Optimal, ranking), (result.Status, Freshness(result)));
        Assert.Equal(catalog, Catalog(result));
    }

    [Fact]
    public void T28_Freshness_ConfirmedUnavailableVersionIsNotARankCandidate()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0").Version("2.0.0", v => v.Unavailable(404))).Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")));

        Assert.Equal((SearchStatus.Optimal, "A: 1.0.0"), (result.Status, Freshness(result)));
        Assert.Equal("A 1.0.0 root 0", Catalog(result));
    }

    [Fact]
    public void T19_Freshness_UnknownAvailabilityVersionIsNotARankCandidate()
    {
        // Непроверенная R 2.0.0 свежее выбранной: в ранги она не входит, а её непроверенность делает результат Feasible.
        var result = Search(SearchFixtureScenarios.T19().Build(), TestRequirements.Roots(("R", "*")));

        Assert.Equal("R: 1.0.0", Freshness(result));
        Assert.Equal("R 1.0.0 root 0", Catalog(result));
        Assert.Equal("2.0.0", Assert.Single(result.Incompleteness).Diagnostic.Version!.Version.ToString());
        Assert.Equal(SearchStatus.Feasible, result.Status);
    }

    // ---- Сумма рангов — по фиксированному набору roots; транзитивный граф не оценивается ----

    [Fact]
    public void T17_Freshness_TransitiveGraphIsNotScored()
    {
        // A 2.0.0 тянет X, Y, Z; A 1.0.0 — ничего. Свежесть root решает, а не размер транзитивного графа.
        foreach (var strategy in new[] { OptimizationStrategy.Minimal, OptimizationStrategy.Latest })
        {
            var result = Search(SearchFixtureScenarios.TransitiveSizeDiffers().Build(), TestRequirements.Roots(("A", "*")).Optimization(strategy));

            Assert.Equal((SearchStatus.Optimal, "A 2.0.0 root 0", 0), (result.Status, Catalog(result), result.Score!.PinCount));
            Assert.Equal(0, result.Score.RankSum);
            Assert.Equal(4, result.Graph!.Packages.Count);
        }
    }

    [Theory]
    [InlineData("t01", "A=*", OptimizationStrategy.Minimal, "A: 2.10.0, 2.9.0, 1.0.0")]
    [InlineData("t01", "A=[1.0.0,2.10.0)", OptimizationStrategy.Latest, "A: 2.9.0, 1.0.0")]
    [InlineData("t08-upper-bound", "A=*;constraints:C=[2.10.0]", OptimizationStrategy.Minimal, "A: 5.0.0, 4.0.0, 3.0.0")]
    [InlineData("t13-root-transitive", "PackageA=*;PackageB=*", OptimizationStrategy.Minimal, "PackageA: 3.0.0, 2.0.0, 1.0.0 | PackageB: 2.0.0, 1.0.0")]
    [InlineData("t13-root-transitive", "PackageA=*;PackageB=*;constraints:packagea=(,3.0.0)", OptimizationStrategy.Minimal, "PackageA: 2.0.0, 1.0.0 | PackageB: 2.0.0, 1.0.0")]
    [InlineData("t17-strategies", "A=*;B=*;constraints:C=[2.10.0,)", OptimizationStrategy.Minimal, "A: 5.0.0 | B: 4.0.0, 3.0.0")]
    [InlineData("t17-strategies", "A=*;B=*;constraints:C=[2.10.0,)", OptimizationStrategy.Latest, "A: 5.0.0 | B: 4.0.0, 3.0.0")]
    public void T17_Freshness_ScoreIsSumOfCatalogRanks(string snapshotId, string requirements, OptimizationStrategy strategy, string rankings)
    {
        var result = Search(Snapshot(snapshotId).Build(), Parse(requirements).Optimization(strategy));

        Assert.Equal(rankings, Freshness(result));
        Assert.Equal(result.Catalog.OfType<CatalogEntry.Root>().Sum(static root => root.Rank), result.Score!.RankSum);
        Assert.Equal(result.Catalog.Count(static entry => entry is CatalogEntry.Pin), result.Score.PinCount);
        Assert.Equal(strategy, result.Score.Strategy);
    }

    // ---- Домены читаются один раз на пакет ----

    [Theory]
    [InlineData(OptimizationStrategy.Minimal)]
    [InlineData(OptimizationStrategy.Latest)]
    public void T17_Freshness_IndexesReadOncePerPackage(OptimizationStrategy strategy)
    {
        // Один каталог фактов на вызов: индексы A, B, C и E читаются по одному разу, а не заново на каждом шаге поиска.
        var snapshot = SearchFixtureScenarios.T17().Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(strategy));

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal(4, snapshot.Calls.CountOf(SnapshotCallKind.GetSources));
        Assert.Equal(4, snapshot.Calls.CountOf(SnapshotCallKind.GetVersionIndex));
    }

    [Theory]
    [InlineData("t03-both-sections", "packagea=[1.0.0,2.0.0);constraints:PACKAGEA=[3.0.0,)")]
    [InlineData("t03-both-sections", "packagea=[2.0.0,);constraints:PACKAGEA=(,2.0.0)")]
    public void T03_Freshness_EmptyOwnIntersectionReadsNothing(string snapshotId, string requirements)
    {
        // Пустое пересечение собственных диапазонов — ошибка разрешения без единого чтения snapshot.
        var snapshot = Snapshot(snapshotId).Build();

        var result = Search(snapshot, Parse(requirements));

        Assert.Equal((SearchStatus.Unsatisfiable, 0), (result.Status, snapshot.Calls.Count));
        Assert.Contains(result.Conflicts, static conflict => conflict.Diagnostic?.Code == DiagnosticCode.NoIntersectingVersions);
    }

    [Fact]
    public void T04_Freshness_AbsentConstraintOnlyIsNotRankedAndNotRequested()
    {
        // Constraint-only пакет вне графа: его диапазон не создаёт ни root, ни рангов, ни чтения snapshot.
        var snapshot = SearchFixtureScenarios.T04().Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("Zzz", "[2.10.0,)")));

        Assert.Equal((SearchStatus.Optimal, "A: 1.0.0"), (result.Status, Freshness(result)));
        Assert.False(snapshot.Calls.WasRequested(Id("Zzz")));
    }

    // ---- Помощники ----

    private static SearchResult Search(InMemorySnapshot snapshot, TestRequirementsBuilder requirements, PrereleasePolicy policy = PrereleasePolicy.Disallowed) =>
        new SearchResolver(snapshot, Net8, policy).Search(requirements.Build(prerelease: policy));

    private static SnapshotBuilder Snapshot(string snapshotId) =>
        snapshotId switch
        {
            "t01" => SearchFixtureScenarios.T01(),
            "t08-upper-bound" => SearchFixtureScenarios.T08(),
            "t13-root-transitive" => NaturalResolutionScenarios.T13(),
            "t17-strategies" => SearchFixtureScenarios.T17(),
            "t03-both-sections" => SearchFixtureScenarios.T03(),
            _ => throw new ArgumentOutOfRangeException(nameof(snapshotId), snapshotId, "Неизвестный репозиторий."),
        };

    // «A=*;B=*;constraints:C=[2.10.0,)» или «packagea=[1.0.0,2.0.0);constraints:PACKAGEA=[3.0.0,)»: roots и условные
    // диапазоны (несколько — через «|»); ID без диапазона — «*». Условный диапазон для ID, который есть среди roots, —
    // вторая секция root.
    private static TestRequirementsBuilder Parse(string requirements)
    {
        var parts = requirements.Split(';', StringSplitOptions.RemoveEmptyEntries);
        (string Id, string Range)[] roots = [.. parts
            .Where(static part => !part.StartsWith("constraints:", StringComparison.Ordinal))
            .Select(static part => part.Split('='))
            .Select(static pair => (pair[0], pair.Length > 1 ? pair[1] : "*"))];
        (string Id, string Range)[] constraints = [.. parts
            .Where(static part => part.StartsWith("constraints:", StringComparison.Ordinal))
            .SelectMany(static part => part["constraints:".Length..].Split('|'))
            .Select(static part => part.Split('='))
            .Select(static pair => (pair[0], pair[1]))];

        var builder = TestRequirements.Roots(roots);
        foreach (var (id, range) in constraints)
        {
            builder = roots.Any(root => string.Equals(root.Id, id, StringComparison.OrdinalIgnoreCase))
                ? builder.WithConstraint(id, range)
                : builder.Constraints((id, range));
        }

        return builder;
    }

    private static string Freshness(SearchResult result) =>
        string.Join(" | ", result.Freshness.Select(static ranking => $"{ranking.Id}: {string.Join(", ", ranking.NewestFirst.Select(static version => version.ToString()))}"));

    private static string Catalog(SearchResult result) =>
        string.Join(" | ", result.Catalog.Select(static entry => entry switch
        {
            CatalogEntry.Root root => $"{root.Id} {root.Version} root {root.Rank}",
            CatalogEntry.Pin pin => $"{pin.Id} {pin.Version} pin",
            _ => throw new InvalidOperationException($"Неизвестный вид записи каталога: {entry.Kind}."),
        }));
}
