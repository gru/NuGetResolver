using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Политика prerelease (задача 2, п. 2; ТЗ §4.1, §13 T16): при <c>allowPrerelease: false</c> prerelease не попадает
/// в домены кандидатов ни для roots, ни для зависимостей; при <c>true</c> root-диапазоны допускают prerelease по одной
/// политике (<see cref="PackageVersionRange.SatisfiesAsRoot"/>), диапазоны зависимостей — только с prerelease-границей
/// (<see cref="PackageVersionRange.SatisfiesAsDependency"/>, правило NuGet); явно запрошенная prerelease при
/// запрещающей политике диагностируется, а не пропускается молча.
/// </summary>
/// <remarks>
/// Сценарий — фикстура <c>t16-prerelease-policy.json</c>: P: 1.0.0, 1.5.0-beta, 2.0.0, 2.5.0-rc; PA: 1.0.0-beta, 1.0.0;
/// Q 1.0.0 → P *; R 1.0.0 → P [1.5.0-beta,2.0.0); S 1.0.0 → P [1.0.0,2.5.0); T 1.0.0 → P (,2.0.0); U 1.0.0 → PA *.
/// Q, R, S, T, U запускаются по одному — каждый диапазон проверяется отдельно.
/// </remarks>
public sealed class PrereleasePolicyTests
{
    private const string T16Fixture = ResolverFixtureScenarios.T16Fixture;

    private static readonly PackageId P = PackageId.Create("P");

    private static readonly PackageId PA = PackageId.Create("PA");

    // ---- Домены кандидатов: фильтр политикой не зависит от роли диапазона, правило prerelease-границы — зависит ----

    [Theory]
    [InlineData(RangeUsage.Root)]
    [InlineData(RangeUsage.Dependency)]
    public void T16_Disallowed_prerelease_is_not_a_candidate_for_any_range_usage(RangeUsage usage)
    {
        var set = Resolver(Load(T16Fixture), PrereleasePolicy.Disallowed).GetCandidates(P, [Range("*")], usage);

        Assert.Equal(["1.0.0", "2.0.0"], Versions(set));
    }

    [Fact]
    public void T16_Disallowed_excluded_prerelease_versions_are_named_as_exclusions()
    {
        // Исключение политикой — подтверждённый факт (исключение, а не неполнота), и он называет версию.
        var set = Resolver(Load(T16Fixture), PrereleasePolicy.Disallowed).GetCandidates(P, [Range("*")], RangeUsage.Root);

        Assert.Equal(2, set.Exclusions.Count);
        Assert.All(set.Exclusions, static exclusion => Assert.Equal((DiagnosticCode.PrereleaseExcluded, "P"), (exclusion.Code, exclusion.Package!.Value)));
        Assert.Contains(set.Exclusions, static exclusion => exclusion.Message.Contains("1.5.0-beta", StringComparison.Ordinal));
        Assert.Contains(set.Exclusions, static exclusion => exclusion.Message.Contains("2.5.0-rc", StringComparison.Ordinal));
        Assert.Empty(set.Incompleteness);
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void T16_Disallowed_domain_of_only_prerelease_versions_is_exhausted_by_the_policy()
    {
        var set = Resolver(Load(T16Fixture), PrereleasePolicy.Disallowed).GetCandidates(P, [Range("[2.5.0-rc,3.0.0)")], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal(CandidateExhaustionKind.PrereleaseExcluded, set.Exhaustion!.Kind);
        Assert.Equal(DiagnosticCode.PrereleaseExcluded, set.Exhaustion.Diagnostic.Code);
        Assert.Contains("исключены политикой prerelease", set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T16_Allowed_root_range_admits_prerelease_by_the_policy_alone()
    {
        // Для root-диапазона prerelease-граница не нужна: «*» и «[1.0.0,)» допускают prerelease.
        var resolver = Resolver(Load(T16Fixture), PrereleasePolicy.Allowed);

        Assert.Equal(["1.0.0", "1.5.0-beta", "2.0.0", "2.5.0-rc"], Versions(resolver.GetCandidates(P, [Range("*")], RangeUsage.Root)));
        Assert.Equal(["1.5.0-beta", "2.0.0", "2.5.0-rc"], Versions(resolver.GetCandidates(P, [Range("[1.5.0-beta,2.5.0]")], RangeUsage.Root)));
    }

    [Theory]
    [InlineData("*", "1.0.0,2.0.0")]
    [InlineData("[1.0.0,2.5.0)", "1.0.0,2.0.0")]
    [InlineData("(,2.0.0)", "1.0.0")]
    [InlineData("[1.5.0-beta,2.0.0)", "1.5.0-beta")]
    [InlineData("[2.0.0-beta,)", "2.0.0,2.5.0-rc")]
    [InlineData("[2.5.0-rc]", "2.5.0-rc")]
    public void T16_Allowed_dependency_range_admits_prerelease_only_through_a_prerelease_bound(string range, string expected)
    {
        // Правило NuGet: зависимость рассматривает prerelease, только если диапазон сам её запрашивает границей;
        // «[1.0.0,2.5.0)» содержит 2.5.0-rc, но restore такую версию не рассмотрит.
        var set = Resolver(Load(T16Fixture), PrereleasePolicy.Allowed).GetCandidates(P, [Range(range)], RangeUsage.Dependency);

        Assert.Equal(expected.Split(','), Versions(set));
    }

    [Fact]
    public void T16_Allowed_stable_version_below_a_prerelease_bound_still_wins_the_minimum()
    {
        // PA: 1.0.0-beta и 1.0.0; диапазон «*» prerelease не запрашивает — минимум 1.0.0, а не 1.0.0-beta
        // (отличает SatisfiesAsDependency от простого Satisfies: «*» удовлетворяет и 1.0.0-beta).
        var set = Resolver(Load(T16Fixture), PrereleasePolicy.Allowed).GetCandidates(PA, [Range("*")], RangeUsage.Dependency);

        Assert.Equal(["1.0.0"], Versions(set));
    }

    [Fact]
    public void T16_Allowed_prerelease_excluded_by_a_range_without_a_prerelease_bound_is_explained_by_the_NuGet_rule()
    {
        // Политика prerelease разрешена — «исключена политикой prerelease» было бы неверно: версию отсекает правило
        // NuGet «диапазон зависимости без prerelease-границы prerelease не запрашивает».
        var set = Resolver(Load(T16Fixture), PrereleasePolicy.Allowed).GetCandidates(P, [Range("[2.2.0,3.0.0)")], RangeUsage.Dependency);

        Assert.Empty(set.Eligible);
        Assert.Equal((CandidateExhaustionKind.PrereleaseExcluded, DiagnosticCode.PrereleaseExcluded), (set.Exhaustion!.Kind, set.Exhaustion.Diagnostic.Code));
        Assert.Contains("все версии (1) — prerelease, а диапазон зависимости без prerelease-границы их не запрашивает (правило NuGet)", set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("политикой prerelease", set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
        var exclusion = Assert.Single(set.Exclusions);
        Assert.Contains("Версия P 2.5.0-rc не рассматривается: диапазон зависимости [2.2.0, 3.0.0) без prerelease-границы", exclusion.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PrereleasePolicy.Disallowed, "исключены политикой prerelease")]
    [InlineData(PrereleasePolicy.Allowed, "их не запрашивает (правило NuGet)")]
    public void T16_Exhaustion_by_prerelease_names_the_reason_of_this_policy(PrereleasePolicy policy, string reason)
    {
        // Одна и та же ситуация (в диапазоне зависимости — только prerelease) имеет две разные причины: выбор версий
        // одинаков, текст — разные. Обе причины доказанные, «Разрешение невозможно».
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[2.2.0,3.0.0)")))
            .Package("P", p => p.Version("2.5.0-rc"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(prerelease: policy), Fixed.Roots(("R", "1.0.0")), policy: policy);

        var violation = Assert.Single(result.Violations);
        Assert.Equal((DiagnosticCode.PrereleaseExcluded, "P"), (violation.Diagnostic!.Code, violation.Package!.Value));
        Assert.Contains(reason, violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.EndsWith("Разрешение невозможно для net8.0.", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    // ---- Естественное разрешение: пять запусков по одному root (ТЗ §13 T16: «Запрещённые prerelease не выбираются») ----

    [Theory]
    [InlineData("Q", "P", "1.0.0")]
    [InlineData("S", "P", "1.0.0")]
    [InlineData("T", "P", "1.0.0")]
    [InlineData("U", "PA", "1.0.0")]
    public void T16_Disallowed_stable_versions_are_chosen_over_in_range_prerelease(string root, string dependency, string expected)
    {
        var result = ResolveSingle(root, PrereleasePolicy.Disallowed);

        Assert.Equal([(dependency, expected), (root, "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void T16_Disallowed_dependency_that_admits_only_a_prerelease_is_unresolved_not_silently_skipped()
    {
        // R → P [1.5.0-beta,2.0.0): в диапазоне одна версия, и она prerelease.
        var result = ResolveSingle("R", PrereleasePolicy.Disallowed);

        Assert.Equal([("R", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((GraphRule.OneVersionPerReachablePackage, ViolationKind.DependencyTargetMissing, "P"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Equal(DiagnosticCode.PrereleaseExcluded, violation.Diagnostic!.Code);
    }

    [Fact]
    public void T16_Disallowed_prerelease_exhaustion_names_the_policy_as_the_reason()
    {
        var result = ResolveSingle("R", PrereleasePolicy.Disallowed);

        Assert.Contains("исключены политикой prerelease", Assert.Single(result.Violations).Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Contains("Разрешение невозможно для net8.0.", Assert.Single(result.Violations).Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T16_Disallowed_prerelease_version_is_reported_as_a_confirmed_exclusion_not_as_incompleteness()
    {
        // R → P [1.5.0-beta,2.0.0): единственная версия диапазона исключена политикой — Warning об исключении, без неполноты.
        var result = ResolveSingle("R", PrereleasePolicy.Disallowed);

        var exclusion = Assert.Single(result.Exclusions);
        Assert.Equal((DiagnosticSeverity.Warning, DiagnosticCode.PrereleaseExcluded, "P"), (exclusion.Severity, exclusion.Code, exclusion.Package!.Value));
        Assert.Contains("1.5.0-beta", exclusion.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T16_Disallowed_prerelease_exclusions_above_the_chosen_version_are_not_reported()
    {
        // S → P [1.0.0,2.5.0): выбран 1.0.0; исключения версий выше выбранной результат не меняют и не сообщаются.
        var result = ResolveSingle("S", PrereleasePolicy.Disallowed);

        Assert.Equal([("P", "1.0.0"), ("S", "1.0.0")], Assignments(result));
        Assert.Empty(result.Exclusions);
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData("Q", "P", "1.0.0")]
    [InlineData("R", "P", "1.5.0-beta")]
    [InlineData("S", "P", "1.0.0")]
    [InlineData("T", "P", "1.0.0")]
    [InlineData("U", "PA", "1.0.0")]
    public void T16_Allowed_prerelease_follows_SatisfiesAsDependency(string root, string dependency, string expected)
    {
        var result = ResolveSingle(root, PrereleasePolicy.Allowed);

        Assert.Equal([(dependency, expected), (root, "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    // ---- Явно запрошенная prerelease при запрещающей политике — диагностика, а не молчаливый пропуск (ТЗ §4.1) ----

    [Fact]
    public void T16_Disallowed_root_fixed_on_a_prerelease_version_is_a_violation_naming_the_version()
    {
        var result = Resolve(
            Load(T16Fixture),
            TestRequirements.Roots(("P", "*")).Build(),
            Fixed.Roots(("P", "1.5.0-beta")));

        Assert.Equal([("P", "1.5.0-beta")], Assignments(result));
        var violation = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.PrereleaseNotAllowed);
        Assert.Equal((GraphRule.RootRangesSatisfied, "P"), (violation.Rule, violation.Package!.Value));
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.PrereleaseNotAllowed, "1.5.0-beta"), (violation.Diagnostic!.Severity, violation.Diagnostic.Code, violation.Diagnostic.Version!.Version.ToString()));
    }

    [Fact]
    public void T16_Disallowed_prerelease_root_version_is_still_outside_its_own_root_range()
    {
        // Одновременно нарушены правило 2 (политика) и диапазон root: SatisfiesAsRoot не пропускает prerelease.
        var result = Resolve(
            Load(T16Fixture),
            TestRequirements.Roots(("P", "[1.0.0,)")).Build(),
            Fixed.Roots(("P", "1.5.0-beta")));

        Assert.Contains(result.Violations, static violation => violation.Kind == ViolationKind.RootRangeViolated && violation.Diagnostic!.Code == DiagnosticCode.PrereleaseNotAllowed);
    }

    [Fact]
    public void T16_Disallowed_pin_on_a_prerelease_version_is_a_violation()
    {
        // Pin — не root: политика prerelease действует на любую выбранную версию графа.
        var result = Resolve(
            Load(T16Fixture),
            TestRequirements.Roots(("Q", "*")).Build(),
            Fixed.Roots(("Q", "1.0.0")),
            Fixed.Pins(("P", "1.5.0-beta")));

        Assert.Equal([("P", "1.5.0-beta"), ("Q", "1.0.0")], Assignments(result));
        Assert.Contains(result.Violations, static violation => violation.Kind == ViolationKind.PrereleaseNotAllowed && violation.Package!.Value == "P");
    }

    [Fact]
    public void T16_Allowed_prerelease_root_version_is_valid()
    {
        var result = Resolve(
            Load(T16Fixture),
            TestRequirements.Roots(("P", "*")).Build(prerelease: PrereleasePolicy.Allowed),
            Fixed.Roots(("P", "1.5.0-beta")),
            policy: PrereleasePolicy.Allowed);

        Assert.Equal([("P", "1.5.0-beta")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    // ---- Помощники ----

    private static InMemorySnapshot Load(string fileName) => RepositoryFixtures.Load(fileName).Snapshot;

    private static string[] Versions(CandidateSet set) => [.. set.Eligible.Select(static identity => identity.Version.ToString())];

    private static ResolutionResult ResolveSingle(string root, PrereleasePolicy policy) =>
        Resolver(Load(T16Fixture), policy).Resolve(TestRequirements.Roots((root, "*")).Build(prerelease: policy), Fixed.Roots((root, "1.0.0")));
}
