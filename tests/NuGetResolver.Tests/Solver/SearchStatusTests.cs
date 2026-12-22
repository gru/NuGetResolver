using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Статусы поиска (ТЗ §12 «Статусы», §9.5 последний абзац; ТЗ §13 T19 «Неполные метаданные / лимит поиска — не выдаётся
/// ложный Unsatisfiable или Optimal», T34, T38): <c>Optimal</c>, <c>Feasible</c>, <c>Unsatisfiable</c>,
/// <c>IncompleteMetadata</c> и <c>SearchLimitReached</c> не смешиваются — у каждого свой тест и своя диагностика;
/// исходы задачи 2 (<see cref="ResolutionOutcome.NoFixedPoint"/>, <see cref="ResolutionOutcome.Inconclusive"/>,
/// <see cref="ResolutionOutcome.LimitReached"/>) отображаются явно.
/// </summary>
/// <remarks>
/// Ожидания читаются из ТЗ: <c>Unsatisfiable</c> — только при достаточной полноте (неподтверждённая версия, которая
/// могла бы сделать решение допустимым, запрещает его); <c>Optimal</c> — только когда неполнота не могла бы сделать
/// решение свежее или дешевле по pins; неподтверждённая версия, не влияющая на найденный вариант, даёт <c>Feasible</c>
/// с явной диагностикой; все допустимые версии подтверждённо недоступны — доказанный факт. Таблица случаев
/// (<see cref="Runs"/>) одна на файл: по ней проверяются и статус каждого случая, и инварианты результата.
/// </remarks>
public sealed class SearchStatusTests
{
    private const string Proven = "Разрешение невозможно для net8.0.";

    private const string Unproven = "Разрешение не подтверждено из-за неполноты метаданных для net8.0.";

    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    // ---- Все случаи файла: имя → запуск (свежий snapshot на вызов) ----

    private static readonly IReadOnlyDictionary<string, Func<SearchResult>> Runs = new Dictionary<string, Func<SearchResult>>(StringComparer.Ordinal)
    {
        ["t06-pin"] = () => Search(SearchFixtureScenarios.T06().Build(), TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"))),
        ["t19-R"] = () => Search(SearchFixtureScenarios.T19().Build(), TestRequirements.Roots(("R", "*"))),
        ["t19-T"] = () => Search(SearchFixtureScenarios.T19().Build(), TestRequirements.Roots(("T", "*"))),
        ["t19-N"] = () => Search(SearchFixtureScenarios.T19().Build(), TestRequirements.Roots(("N", "*"))),
        ["t19-M"] = () => Search(SearchFixtureScenarios.T19().Build(), TestRequirements.Roots(("M", "*"))),
        ["t19-X"] = () => Search(SearchFixtureScenarios.T19().Build(), TestRequirements.Roots(("X", "*"))),
        ["root-index-incomplete"] = () => Search(SearchFixtureScenarios.RootIndexIncomplete().Build(), TestRequirements.Roots(("A", "*"))),
        ["root-absent"] = () => Search(SearchFixtureScenarios.RootAbsentFromSources().Build(), TestRequirements.Roots(("A", "*"))),
        ["t01-no-version-in-range"] = () => Search(SearchFixtureScenarios.T01().Build(), TestRequirements.Roots(("A", "[3.0.0,)"))),
        ["source-conflict"] = () => Search(SearchFixtureScenarios.SourceConflictWithoutPriority().Build(), TestRequirements.Roots(("PackageA", "*"))),
        ["proven-empty-dominates"] = () => Search(SearchFixtureScenarios.ProvenEmptyRootPlusIncompleteRoot().Build(), TestRequirements.Roots(("A", "*"), ("B", "*"))),
        ["t10"] = () => Search(SearchFixtureScenarios.T10().Build(), TestRequirements.Roots(("A", "*"))),
        ["t08-no-alternative"] = () => Search(SearchFixtureScenarios.T08(withAlternative: false).Build(), TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0]"))),
        ["t07-conflict"] = () => Search(SearchFixtureScenarios.T07(conflict: true).Build(), TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.10.0,)"))),
        ["self-loop"] = () => Search(SearchFixtureScenarios.SelfLoop().Build(), TestRequirements.Roots(("A", "*"))),
        ["odd-ring-3"] = () => Search(SearchFixtureScenarios.OddRing(3).Build(), TestRequirements.Roots(("X", "*"))),
        ["pin-U1"] = () => PinCandidates(TestRequirements.Roots(("U1", "*")).Constraints(("C1", "[5.0.0,)"))),
        ["pin-U2"] = () => PinCandidates(TestRequirements.Roots(("U2", "*"))),
        ["pin-U3"] = () => PinCandidates(TestRequirements.Roots(("U3", "*")).Constraints(("U3C", "[5.0.0,)"))),
        ["pin-S1"] = () => PinCandidates(TestRequirements.Roots(("S1", "*")).Constraints(("S1C", "[2.10.0,)"))),
        ["pin-S2"] = () => PinCandidates(TestRequirements.Roots(("S2", "*")).Constraints(("S2C", "[2.10.0,)"))),
        ["pin-S1-exact"] = () => PinCandidates(TestRequirements.Roots(("S1", "*")).Constraints(("S1C", "[2.10.0]"))),
        ["pin-S3"] = () => PinCandidates(TestRequirements.Roots(("S3", "*")).Constraints(("S3C", "[2.10.0,)"))),
        ["pin-S5"] = () => PinCandidates(TestRequirements.Roots(("S5", "*")).Constraints(("S5C", "[2.10.0,)"))),
        ["pin-S7"] = () => PinCandidates(TestRequirements.Roots(("S7", "*"))),
        ["pin-S8"] = () => PinCandidates(TestRequirements.Roots(("S8", "*"))),
        ["pin-S9"] = () => PinCandidates(TestRequirements.Roots(("S9", "*"))),
        ["pin-F1"] = () => PinCandidates(TestRequirements.Roots(("F1A", "*"), ("F1B", "*"))),
        ["unavailable-source"] = () => Search(SearchFixtureScenarios.UnavailableSource().Build(), TestRequirements.Roots(("A", "*"))),
        ["escape-available"] = () => Search(NaturalResolutionScenarios.EscapeCycle(v => v.Available()).Build(), TestRequirements.Roots(("X", "*"))),
        ["escape-unknown"] = () => Search(NaturalResolutionScenarios.EscapeCycle(v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Build(), TestRequirements.Roots(("X", "*"))),
        ["escape-unavailable"] = () => Search(NaturalResolutionScenarios.EscapeCycle(v => v.Unavailable(404)).Build(), TestRequirements.Roots(("X", "*"))),
        ["divergent-cycle"] = () => Search(NaturalResolutionScenarios.T14DivergentCycle().Build(), TestRequirements.Roots(("PackageX", "*"))),
        ["prerelease-excluded"] = () => Search(PrereleaseOnlyRoot().Build(), TestRequirements.Roots(("A", "*"))),
        ["tfm-incompatible"] = () => Search(SearchFixtureScenarios.TfmIncompatibleNewest().Build(), TestRequirements.Roots(("B", "[3.0.0,)"))),
        ["root-unavailable-excluded"] = () => Search(RootWithUnavailableNewest().Build(), TestRequirements.Roots(("A", "*"))),
        ["root-unknown-below"] = () => Search(RootWithUnknownOldest().Build(), TestRequirements.Roots(("A", "*"))),
        ["root-metadata-missing"] = () => Search(RootWithMissingMetadata().Build(), TestRequirements.Roots(("A", "*"))),
        ["root-unavailable"] = () => Search(RootWithUnavailableVersion().Build(), TestRequirements.Roots(("A", "*"))),
        ["groups-unknown"] = () => Search(UnknownGroupsAboveNatural().Build(), TestRequirements.Roots(("A", "*")).Constraints(("D", "[5.0.0,)"))),
        ["assets-unknown"] = () => Search(RootWithUnknownAssets().Build(), TestRequirements.Roots(("A", "*"))),
        ["index-not-collected-transitive"] = () => Search(TransitiveIndexNotCollected().Build(), TestRequirements.Roots(("A", "*"))),
        ["natural-limit-no-solution"] = () => Search(
            NaturalResolutionScenarios.T14DivergentCycle().Build(),
            TestRequirements.Roots(("PackageX", "*")),
            new SearchOptions(naturalResolution: new NaturalResolutionOptions(maxIterations: 1))),
        ["natural-limit-with-pin"] = () => Search(
            SearchFixtureScenarios.NaturalLimitWithPin().Build(),
            TestRequirements.Roots(("A", "*")).Constraints(("C", "[5.0.0,)")),
            new SearchOptions(naturalResolution: new NaturalResolutionOptions(maxIterations: 2))),
        ["limit-state-without-solution"] = () => Search(
            SearchFixtureScenarios.T17().Build(),
            TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(OptimizationStrategy.Latest),
            new SearchOptions(maxStates: 1)),
        ["limit-state-with-solution"] = () => Search(
            SearchFixtureScenarios.T17().Build(),
            TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")),
            new SearchOptions(maxStates: 2)),
        ["incomplete-two-failures"] = () => Search(IncompleteWithTwoFailingVersions().Build(), TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.0.0,)"))),
        ["limit-state-incomplete"] = () => Search(IncompleteWithTwoFailingVersions().Build(), TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.0.0,)")), new SearchOptions(maxStates: 1)),
        ["self-loop-unknown-root-version"] = () => Search(SelfLoopBehindUnknownRootVersion().Build(), TestRequirements.Roots(("A", "*"))),
    };

    /// <summary>Элемент неполноты в терминах ТЗ §12: ID, версия, feed, статус и причина доступа, причина метаданных.</summary>
    private sealed record Gap(
        IncompletenessKind Kind,
        string Package,
        string Version,
        string? Source,
        AvailabilityStatus? Status,
        AvailabilityReason? Availability,
        int? Attempts,
        int? HttpStatus,
        MetadataUnavailableReason? MetadataReason)
    {
        public static Gap Of(IncompletenessItem item) =>
            new(
                item.Kind,
                item.Diagnostic.Package!.Value,
                item.Diagnostic.Version?.Version.ToString() ?? string.Empty,
                item.Diagnostic.Source?.Name,
                item.Diagnostic.Availability?.Status,
                item.Diagnostic.Availability?.Reason,
                item.Diagnostic.Availability?.Attempts,
                item.Diagnostic.Availability?.HttpStatus,
                item.Diagnostic.MetadataReason);
    }

    /// <summary>Ожидаемый статус каждого случая файла — по правилам ТЗ §12.</summary>
    public static TheoryData<string, SearchStatus> StatusCases() =>
        new()
        {
            { "t06-pin", SearchStatus.Optimal },
            { "t19-R", SearchStatus.Feasible },
            { "t19-T", SearchStatus.Feasible },
            { "t19-N", SearchStatus.IncompleteMetadata },
            { "t19-M", SearchStatus.IncompleteMetadata },
            { "root-index-incomplete", SearchStatus.IncompleteMetadata },
            { "t19-X", SearchStatus.Unsatisfiable },
            { "root-absent", SearchStatus.Unsatisfiable },
            { "t01-no-version-in-range", SearchStatus.Unsatisfiable },
            { "source-conflict", SearchStatus.Unsatisfiable },
            { "proven-empty-dominates", SearchStatus.Unsatisfiable },
            { "t10", SearchStatus.Unsatisfiable },
            { "t08-no-alternative", SearchStatus.Unsatisfiable },
            { "t07-conflict", SearchStatus.Unsatisfiable },
            { "self-loop", SearchStatus.Unsatisfiable },
            { "odd-ring-3", SearchStatus.Unsatisfiable },
            { "pin-U1", SearchStatus.IncompleteMetadata },
            { "pin-U2", SearchStatus.Feasible },
            { "pin-U3", SearchStatus.IncompleteMetadata },
            { "pin-S1", SearchStatus.Feasible },
            { "pin-S2", SearchStatus.IncompleteMetadata },
            { "pin-S1-exact", SearchStatus.IncompleteMetadata },
            { "pin-S3", SearchStatus.Feasible },
            { "pin-S5", SearchStatus.Optimal },
            { "pin-S7", SearchStatus.Optimal },
            { "pin-S8", SearchStatus.Feasible },
            { "pin-S9", SearchStatus.Unsatisfiable },
            { "pin-F1", SearchStatus.IncompleteMetadata },
            { "unavailable-source", SearchStatus.Feasible },
            { "escape-available", SearchStatus.Optimal },
            { "escape-unknown", SearchStatus.IncompleteMetadata },
            { "escape-unavailable", SearchStatus.Unsatisfiable },
            { "divergent-cycle", SearchStatus.Optimal },
            { "prerelease-excluded", SearchStatus.Unsatisfiable },
            { "tfm-incompatible", SearchStatus.Unsatisfiable },
            { "root-unavailable-excluded", SearchStatus.Optimal },
            { "root-unknown-below", SearchStatus.Optimal },
            { "root-metadata-missing", SearchStatus.IncompleteMetadata },
            { "root-unavailable", SearchStatus.Unsatisfiable },
            { "groups-unknown", SearchStatus.IncompleteMetadata },
            { "assets-unknown", SearchStatus.Optimal },
            { "index-not-collected-transitive", SearchStatus.IncompleteMetadata },
            { "natural-limit-no-solution", SearchStatus.SearchLimitReached },
            { "natural-limit-with-pin", SearchStatus.Feasible },
            { "limit-state-without-solution", SearchStatus.SearchLimitReached },
            { "limit-state-with-solution", SearchStatus.Feasible },
            { "incomplete-two-failures", SearchStatus.IncompleteMetadata },
        { "limit-state-incomplete", SearchStatus.SearchLimitReached },
        { "self-loop-unknown-root-version", SearchStatus.IncompleteMetadata },
        };

    [Theory]
    [MemberData(nameof(StatusCases))]
    public void T19_StatusIsTheOneTheSpecRequires(string name, SearchStatus expected)
    {
        Assert.Equal(expected, Run(name).Status);
    }

    // ---- Optimal: неполноты нет ----

    [Fact]
    public void T19_Optimal_WhenNoRelevantIncompleteness()
    {
        var result = Run("t06-pin");

        Assert.Equal((SearchStatus.Optimal, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Empty(result.Incompleteness);
        Assert.Empty(result.Conflicts);
    }

    // ---- Feasible: решение найдено, неполнота могла бы сделать его свежее или дешевле ----

    [Fact]
    public void T19_Feasible_UnknownRootVersionCouldBeFresher()
    {
        var result = Run("t19-R");

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal("R 1.0.0 root 0", Catalog(result));
        Assert.Equal(
            [new Gap(IncompletenessKind.AvailabilityUnknown, "R", "2.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.TemporaryFailure, 3, 429, null)],
            Gaps(result));
    }

    [Fact]
    public void T19_Feasible_UnknownTransitiveBelowSelected()
    {
        var result = Run("t19-T");

        Assert.Equal(SearchStatus.Feasible, result.Status);
        Assert.Equal("T 1.0.0 root 0", Catalog(result));
        Assert.Equal([new Gap(IncompletenessKind.AvailabilityUnknown, "U", "1.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 0, null, null)], Gaps(result));
    }

    [Fact]
    public void T34_T38_TransitiveUnknownTemporaryFailure()
    {
        // T34: временный сбой сохраняется после всех попыток (Unknown/TemporaryFailure, HTTP 429) и не даёт ложного
        // Unsatisfiable/Optimal; T38: доступность транзитивной версии не проверена — версия не используется как
        // подтверждённая и корректно диагностируется.
        var incomplete = Run("t19-N");
        var feasible = Run("t19-T");

        Assert.Equal((SearchStatus.IncompleteMetadata, SearchStatus.Feasible), (incomplete.Status, feasible.Status));
        Assert.Equal([("T", "1.0.0"), ("U", "2.0.0")], Assignments(feasible.Resolution!));
    }

    [Fact]
    public void T19_Feasible_UnknownPinVersionBelowFoundPin()
    {
        // Найден pin C 2.11.0, а непроверенная 2.10.0 дала бы меньшую версию pin-а: решение не оптимально.
        var result = Run("pin-S1");

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal("S1 1.0.0 root 0 | S1C 2.11.0 pin", Catalog(result));
        Assert.Equal(
            [new Gap(IncompletenessKind.AvailabilityUnknown, "S1C", "2.10.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.TemporaryFailure, 3, 429, null)],
            Gaps(result));
        Assert.True(result.Statistics.StatesEvaluated <= 4, $"Оценок состояний: {result.Statistics.StatesEvaluated}");
    }

    [Fact]
    public void T19_Feasible_MissingMetadataPinVersion()
    {
        var result = Run("pin-S3");

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal("S3 1.0.0 root 0 | S3C 2.11.0 pin", Catalog(result));
        Assert.Equal([new Gap(IncompletenessKind.VersionMetadataMissing, "S3C", "2.10.0", NuGetOrg, null, null, null, null, MetadataUnavailableReason.NotCollected)], Gaps(result));
    }

    [Fact]
    public void T19_Feasible_OnePinAlternativeIsUnverified()
    {
        // Решение найдено двумя pins; один pin на непроверенной версии был бы дешевле — оптимальность не доказана.
        var result = Run("pin-U2");

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal("U2 1.0.0 root 0 | U2Y 2.0.0 pin | U2Z 2.0.0 pin", Catalog(result));
        Assert.Equal([new Gap(IncompletenessKind.AvailabilityUnknown, "U2B", "2.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 0, null, null)], Gaps(result));
        Assert.True(result.Statistics.StatesEvaluated <= 16, $"Оценок состояний: {result.Statistics.StatesEvaluated}");
    }

    // ---- IncompleteMetadata: решения нет, и неполнота могла бы его дать ----

    [Fact]
    public void T19_IncompleteMetadata_NoConfirmedTransitiveVersion()
    {
        var result = Run("t19-N");

        Assert.Equal((SearchStatus.IncompleteMetadata, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Empty(result.Catalog);
        Assert.Null(result.Graph);
        Assert.Equal([new Gap(IncompletenessKind.AvailabilityUnknown, "V", "1.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.TemporaryFailure, 3, 429, null)], Gaps(result));
        Assert.NotEmpty(result.Conflicts);
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(Unproven, conflict.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void T19_IncompleteMetadata_MissingVersionMetadata()
    {
        var result = Run("t19-M");

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Equal([new Gap(IncompletenessKind.VersionMetadataMissing, "K", "1.0.0", NuGetOrg, null, null, null, null, MetadataUnavailableReason.NotCollected)], Gaps(result));
    }

    [Theory]
    [InlineData("root-index-incomplete", IncompletenessKind.IndexNotCollected, "A", "")]
    [InlineData("root-metadata-missing", IncompletenessKind.VersionMetadataMissing, "A", "1.0.0")]
    public void T19_IncompleteMetadata_RootDomainIsNotComplete(string name, IncompletenessKind kind, string package, string version)
    {
        var result = Run(name);

        Assert.Equal((SearchStatus.IncompleteMetadata, 0), (result.Status, result.Statistics.StatesEvaluated));
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((kind, package, version), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version?.Version.ToString() ?? string.Empty));
        Assert.Equal(MetadataUnavailableReason.NotCollected, gap.Diagnostic.MetadataReason);
    }

    [Theory]
    [InlineData("pin-U1", "B1", "2.0.0", IncompletenessKind.AvailabilityUnknown, AvailabilityReason.TemporaryFailure, 1, null)]
    [InlineData("pin-U3", "U3B", "2.0.0", IncompletenessKind.VersionMetadataMissing, null, null, null)]
    [InlineData("pin-S2", "S2C", "2.10.0", IncompletenessKind.AvailabilityUnknown, AvailabilityReason.TemporaryFailure, 3, 429)]
    [InlineData("pin-S1-exact", "S1C", "2.10.0", IncompletenessKind.AvailabilityUnknown, AvailabilityReason.TemporaryFailure, 3, 429)]
    public void T19_IncompleteMetadata_UnverifiedVersionIsTheOnlyAdmissiblePin(
        string name,
        string package,
        string version,
        IncompletenessKind kind,
        AvailabilityReason? availability,
        int? attempts,
        int? httpStatus)
    {
        // Версия выше естественно выбранной — законный кандидат в pin: подтверждённая, она дала бы решение.
        var result = Run(name);

        Assert.Equal((SearchStatus.IncompleteMetadata, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Empty(result.Catalog);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((kind, package, version), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));
        Assert.Equal(NuGetOrg, gap.Diagnostic.Source?.Name);
        Assert.Equal((availability, attempts, httpStatus), (gap.Diagnostic.Availability?.Reason, gap.Diagnostic.Availability?.Attempts, gap.Diagnostic.Availability?.HttpStatus));
    }

    [Fact]
    public void T19_IncompleteMetadata_UnknownDependencyGroupsAboveNaturalIsPinCandidate()
    {
        // Зависимости версии B 2.0.0 неизвестны: pin на неё мог бы убрать ребро, из-за которого нарушено ограничение.
        var result = Run("groups-unknown");

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Equal([new Gap(IncompletenessKind.DependencyGroupsUnknown, "B", "2.0.0", NuGetOrg, null, null, null, null, MetadataUnavailableReason.NotCollected)], Gaps(result));
    }

    [Fact]
    public void T19_IncompleteMetadata_TransitiveIndexNotCollected()
    {
        var result = Run("index-not-collected-transitive");

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.IndexNotCollected, "Zzz", NuGetOrg, MetadataUnavailableReason.NotCollected), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Source?.Name, gap.Diagnostic.MetadataReason));
        Assert.True(gap.IsCollectable);
    }

    [Fact]
    public void T19_IncompleteMetadata_BlockingFromRootDomain_RendersConflictsUnproven()
    {
        // Неполнота пришла из домена root (F1A 2.0.0 не проверена), а конфликтующие состояния полны: итог
        // «Разрешение невозможно» был бы ложью.
        var result = Run("pin-F1");

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Equal([new Gap(IncompletenessKind.AvailabilityUnknown, "F1A", "2.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 0, null, null)], Gaps(result));
        Assert.NotEmpty(result.Conflicts);
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(Unproven, conflict.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Conflicts, static conflict => conflict.Message.Contains("Разрешение невозможно", StringComparison.Ordinal));
    }

    // ---- Unsatisfiable: доказанный факт при полной информации ----

    [Fact]
    public void T19_Unsatisfiable_AllVersionsConfirmedUnavailable()
    {
        var result = Run("t19-X");

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Empty(result.Incompleteness);
        Assert.Contains(result.Conflicts, static conflict => conflict.Message.Contains("все версии (1) подтверждённо недоступны", StringComparison.Ordinal));
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(Proven, conflict.Message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("root-absent", "Пакета A нет ни в одном разрешённом источнике")]
    [InlineData("t01-no-version-in-range", "В диапазоне [3.0.0, ) нет подходящей версии")]
    public void T19_Unsatisfiable_RootDomainIsProvenEmpty(string name, string verdict)
    {
        var result = Run(name);

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Equal(0, result.Statistics.StatesEvaluated);
        Assert.Empty(result.Incompleteness);
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(DiagnosticCode.NoCandidateInRange, conflict.Diagnostic!.Code);
        Assert.Contains(verdict, conflict.Message, StringComparison.Ordinal);
        Assert.EndsWith(Proven, conflict.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("prerelease-excluded", DiagnosticCode.PrereleaseExcluded)]
    [InlineData("tfm-incompatible", DiagnosticCode.FrameworkIncompatible)]
    [InlineData("root-unavailable", DiagnosticCode.VersionUnavailable)]
    public void T19_Unsatisfiable_RootExcludedByPolicyOrFacts(string name, DiagnosticCode code)
    {
        var result = Run(name);

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Empty(result.Incompleteness);
        Assert.Contains(result.Conflicts, conflict => conflict.Diagnostic?.Code == code);
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(Proven, conflict.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void T19_Unsatisfiable_SourceConflictWithoutPriority()
    {
        var result = Run("source-conflict");

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.Empty(result.Incompleteness);
        var conflict = Assert.Single(result.Conflicts, conflict => conflict.Diagnostic?.Code == DiagnosticCode.SourceConflict);
        Assert.EndsWith(Proven, conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T19_Unsatisfiable_ProvenEmptyRootDominatesIncompleteRoot()
    {
        // Несуществование решения доказано для A и не зависит от непроверенной версии B.
        var result = Run("proven-empty-dominates");

        Assert.Equal((SearchStatus.Unsatisfiable, 0, 0), (result.Status, result.Incompleteness.Count, result.Statistics.StatesEvaluated));
    }

    [Fact]
    public void T19_Unsatisfiable_UnknownVersionBehindFrozenParent()
    {
        // Неизвестная S9Q 1.0.0 не проходит ребро единственного родителя [5.0.0,): pin-ом стать не может.
        var result = Run("pin-S9");

        Assert.Equal((SearchStatus.Unsatisfiable, 0), (result.Status, result.Incompleteness.Count));
    }

    [Theory]
    [InlineData("t10")]
    [InlineData("t08-no-alternative")]
    [InlineData("t07-conflict")]
    [InlineData("odd-ring-3")]
    [InlineData("escape-unavailable")]
    [InlineData("self-loop")]
    public void T19_Status_Unsatisfiable_ConflictsAreProven(string name)
    {
        var result = Run(name);

        Assert.Equal(SearchStatus.Unsatisfiable, result.Status);
        Assert.NotEmpty(result.Conflicts);
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(Proven, conflict.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Conflicts, static conflict => conflict.Message.Contains("не подтверждено", StringComparison.Ordinal));
    }

    [Fact]
    public void T19_Status_Unsatisfiable_CycleConflictIsReported()
    {
        // Петля зависимости: restore отклоняет её при любом числе pins — доказанный отказ с названным циклом и итогом
        // «Разрешение невозможно», как у конфликта диапазонов.
        var result = Run("self-loop");

        Assert.Equal((SearchStatus.Unsatisfiable, 0), (result.Status, result.Incompleteness.Count));
        var conflict = Assert.Single(result.Conflicts, static conflict => conflict.Kind == ViolationKind.DependencyCycleDetected);
        Assert.Contains("NU1108", conflict.Message, StringComparison.Ordinal);
        Assert.EndsWith(Proven, conflict.Message, StringComparison.Ordinal);
        Assert.Equal(DiagnosticCode.DependencyCycle, conflict.Diagnostic!.Code);
    }

    [Fact]
    public void T19_IncompleteMetadata_CycleConflictIsRenderedUnproven()
    {
        // Непроверенная A 2.0.0 без зависимостей дала бы граф без петли: конфликт петли в A 1.0.0 не доказан.
        var result = Run("self-loop-unknown-root-version");

        Assert.Equal(SearchStatus.IncompleteMetadata, result.Status);
        Assert.Equal([new Gap(IncompletenessKind.AvailabilityUnknown, "A", "2.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 0, null, null)], Gaps(result));
        Assert.NotEmpty(result.Conflicts);
        Assert.All(result.Conflicts, static conflict => Assert.EndsWith(Unproven, conflict.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Conflicts, static conflict => conflict.Message.Contains("Разрешение невозможно", StringComparison.Ordinal));
    }

    // ---- Optimal: неподтверждённые данные не могли бы улучшить найденное ----

    [Fact]
    public void T19_Optimal_ConfirmedUnavailablePinVersionIsIrrelevant()
    {
        var result = Run("pin-S5");

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Equal("S5 1.0.0 root 0 | S5C 2.11.0 pin", Catalog(result));
        Assert.Empty(result.Incompleteness);
        Assert.Contains(result.Exclusions, static exclusion => exclusion.Code == DiagnosticCode.VersionUnavailable && exclusion.Package!.Value == "S5C" && exclusion.Version!.Version.ToString() == "2.10.0");
    }

    [Fact]
    public void T19_Optimal_UnreachedPackageUnknownVersionDoesNotBlock()
    {
        // SQ не достигается ни в одном состоянии: pin на недостижимый пакет — не цель, а в граф он попал бы лишь через
        // продолжение с новым pin-ом (S7P 2.0.0), где его неполнота и записывается. Здесь этого не нужно — неполнота
        // недостижимого пакета не блокирует доказательство (ТЗ §9.5: блокирует только то, что могло повлиять).
        var result = Run("pin-S7");

        Assert.Equal((SearchStatus.Optimal, "S7 1.0.0 root 0"), (result.Status, Catalog(result)));
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T19_Optimal_UnreachedPackageUnknownVersionDoesNotBlockEvenWhenTheSolutionHasPins()
    {
        // То же при решении с одним pin (Y 2.0.0 снимает конфликт по W): неполнота недостижимого SQ 1.0.0 записывается
        // с нулевой оценкой числа pins, лишь если пакет достигнут; для недостижимого она не записывается вовсе — иначе
        // «равное число pins» сделало бы доказанный оптимум Feasible.
        var result = Search(UnreachedBehindUnpinnedVersion().Build(), TestRequirements.Roots(("R", "*")));

        Assert.Equal((SearchStatus.Optimal, "R 1.0.0 root 0 | Y 2.0.0 pin"), (result.Status, Catalog(result)));
        Assert.Empty(result.Incompleteness);
    }

    [Theory]
    [InlineData("root-unavailable-excluded", "1.0.0")]
    [InlineData("root-unknown-below", "2.0.0")]
    public void T19_Optimal_RootVersionThatCannotImproveTheSolutionIsIrrelevant(string name, string version)
    {
        // Подтверждённо недоступная версия исключена навсегда; неподтверждённая версия ниже выбранной не может сделать
        // решение свежее — ни то, ни другое не мешает доказать оптимальность.
        var result = Run(name);

        Assert.Equal((SearchStatus.Optimal, $"A {version} root 0"), (result.Status, Catalog(result)));
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T19_Optimal_UnverifiedCompatibilityDoesNotBlockProof()
    {
        // ТЗ §9.1 допускает пометить совместимость непроверенной до финального restore: такой корень выбирается.
        var result = Run("assets-unknown");

        Assert.Equal((SearchStatus.Optimal, "A 1.0.0 root 0"), (result.Status, Catalog(result)));
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void T19_Feasible_UnknownNaturalBelowSelected()
    {
        var result = Run("pin-S8");

        Assert.Equal((SearchStatus.Feasible, "S8 1.0.0 root 0"), (result.Status, Catalog(result)));
        Assert.Equal([new Gap(IncompletenessKind.AvailabilityUnknown, "SQ", "1.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 0, null, null)], Gaps(result));
    }

    [Fact]
    public void T19_Feasible_BlockingIncompletenessKeepsItsSmallestBoundAcrossStates()
    {
        // Два roots: A (4.0.0…1.0.0) и B (2.0.0, 1.0.0). Элемент неполноты P 2.0.0 (не проверена) впервые встречается в
        // комбинации (A 1.0.0, B 2.0.0) с суммой рангов 3, затем — в (A 4.0.0, B 1.0.0) с суммой 1; решение найдено в
        // (A 3.0.0, B 1.0.0) — один pin, сумма рангов 2. Оценка элемента — наименьшая по всем посещённым состояниям
        // (1 pin, сумма 1): она лучше решения, и оптимум не доказан (ТЗ §9.5, §12). Оценка первого состояния (сумма 3)
        // была бы хуже решения и отброшена — статус оказался бы ложным Optimal.
        var result = Search(BoundRecordedInTwoCombinations(pAvailable: false).Build(), TestRequirements.Roots(("A", "*"), ("B", "*")));

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.Exhausted), (result.Status, result.StopReason));
        Assert.Equal("A 3.0.0 root 1 | B 1.0.0 root 1 | Q 2.0.0 pin", Catalog(result));
        Assert.Equal([new Gap(IncompletenessKind.AvailabilityUnknown, "P", "2.0.0", NuGetOrg, AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 0, null, null)], Gaps(result));
    }

    [Fact]
    public void T19_Feasible_BlockingIncompletenessCouldReallyGiveAFresherSolution()
    {
        // Контроль: с доступной P 2.0.0 оптимум — A 4.0.0 и один pin P 2.0.0 (сумма рангов 1 против 2). Неполнота,
        // записанная с наименьшей оценкой, действительно могла изменить результат.
        var result = Search(BoundRecordedInTwoCombinations(pAvailable: true).Build(), TestRequirements.Roots(("A", "*"), ("B", "*")));

        Assert.Equal((SearchStatus.Optimal, "A 4.0.0 root 0 | B 1.0.0 root 1 | P 2.0.0 pin"), (result.Status, Catalog(result)));
    }

    [Fact]
    public void T19_Optimal_UnverifiedPinCandidateViolatingItsUserConstraintIsIrrelevant()
    {
        // A → C [2.0.0,); C: 2.0.0, 2.10.0 (не проверена), 2.11.0; constraints C [2.11.0,). Pin возможен только на
        // 2.11.0: 2.10.0 нарушает ограничение пакета и pin-ом стать не может, а естественный выбор её не берёт —
        // её непроверенность не могла изменить ни допустимость, ни оптимальность (ТЗ §6.3, §9.5).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p
                .Version("2.0.0")
                .Version("2.10.0", v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429))
                .Version("2.11.0"))
            .Build();

        var result = Search(snapshot, TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.11.0,)")));

        Assert.Equal((SearchStatus.Optimal, "A 1.0.0 root 0 | C 2.11.0 pin"), (result.Status, Catalog(result)));
        Assert.Empty(result.Incompleteness);
    }

    [Theory]
    [InlineData(OptimizationStrategy.Minimal, SearchStatus.Feasible)]
    [InlineData(OptimizationStrategy.Latest, SearchStatus.Optimal)]
    public void T19_IncompleteRootVersion_StrategyDecidesWhetherItCouldChangeTheSolution(OptimizationStrategy strategy, SearchStatus expected)
    {
        // Непроверенная A 1.0.0 обошлась бы без pin-а (A 1.0.0 → C ≥ 2.0.0), но она старше. Для minimal она дешевле
        // найденного (0 pins против 1) и блокирует Optimal; для latest она хуже (сумма рангов 1 против 0) и результат
        // оптимальный — неполнота не могла бы на него повлиять (ТЗ §9.5).
        var result = Search(UnverifiedOlderRootWithoutPin().Build(), TestRequirements.Roots(("A", "*")).Constraints(("C", "[2.0.0,)")).Optimization(strategy));

        Assert.Equal(expected, result.Status);
        Assert.Equal("A 2.0.0 root 0 | C 2.0.0 pin", Catalog(result));
        Assert.Equal(expected == SearchStatus.Feasible ? 1 : 0, result.Incompleteness.Count);
    }

    // ---- Feasible при недоступном источнике: элемент неполноты собираем ----

    [Fact]
    public void T19_IsCollectable_FailedAttemptIsDistinguishable()
    {
        // 403 на service index — данные источника неполны (нет ложного «пакетов нет»); причина неудачной попытки
        // отличается от «ещё не собирали» — контракт для оркестратора.
        var result = Run("unavailable-source");

        Assert.Equal((SearchStatus.Feasible, "A 1.0.0 root 0"), (result.Status, Catalog(result)));
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal(IncompletenessKind.SourceUnavailable, gap.Kind);
        Assert.Contains("Источник nuget.org недоступен (SourceAccessDenied)", gap.Diagnostic.Message, StringComparison.Ordinal);
        Assert.True(gap.IsCollectable);
        Assert.True(gap.Diagnostic.MetadataReason?.IsFailedAttempt() == true);
    }

    // ---- Отображение исходов задачи 2 ----

    [Fact]
    public void T19_Outcome_Mapping_NoFixedPointIsRepaired()
    {
        // NoFixedPoint естественного разрешения — не «решения нет»: pin разрывает расходящийся цикл.
        var result = Run("divergent-cycle");

        Assert.Equal(SearchStatus.Optimal, result.Status);
        Assert.Single(result.Catalog.OfType<CatalogEntry.Pin>());
    }

    [Theory]
    [InlineData("escape-available", SearchStatus.Optimal)]
    [InlineData("escape-unknown", SearchStatus.IncompleteMetadata)]
    [InlineData("escape-unavailable", SearchStatus.Unsatisfiable)]
    public void T19_Outcome_Mapping_InconclusiveBlocksProofs(string name, SearchStatus expected)
    {
        // Судьба одной версии решает, есть ли естественный граф; Inconclusive задачи 2 — не доказательство отсутствия.
        Assert.Equal(expected, Run(name).Status);
    }

    [Fact]
    public void T19_Outcome_Mapping_NaturalResolutionLimitIsNotAbsence()
    {
        var result = Run("natural-limit-no-solution");

        Assert.Equal((SearchStatus.SearchLimitReached, SearchStopReason.NaturalResolutionLimit), (result.Status, result.StopReason));
        Assert.Empty(result.Catalog);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void T19_Outcome_Mapping_NaturalResolutionLimitContinuesAndKeepsSolution()
    {
        // Предел в одном состоянии не останавливает поиск: pin, с которым разрешение сходится, даёт решение.
        var result = Run("natural-limit-with-pin");

        Assert.Equal((SearchStatus.Feasible, SearchStopReason.NaturalResolutionLimit), (result.Status, result.StopReason));
        Assert.Equal("A 1.0.0 root 0 | B 2.0.0 pin", Catalog(result));
        Assert.Equal(DiagnosticSeverity.Warning, Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCode.SearchLimitReached).Severity);
    }

    [Fact]
    public void T19_Limit_ConflictsAreEmptyWhenStoppedByLimit()
    {
        // Для не исследованного пространства не доказано ни «невозможно», ни «не подтверждено из-за неполноты».
        var result = Run("limit-state-incomplete");

        Assert.Equal((SearchStatus.SearchLimitReached, SearchStopReason.StateLimit, 1), (result.Status, result.StopReason, result.Statistics.StatesEvaluated));
        Assert.Empty(result.Conflicts);
        Assert.NotEmpty(result.Incompleteness);
    }

    // ---- Ни ложного Unsatisfiable, ни ложного Optimal на неполных данных ----

    public static TheoryData<string> IncompleteCases() =>
        new()
        {
            { "t19-R" },
            { "t19-T" },
            { "t19-N" },
            { "t19-M" },
            { "root-index-incomplete" },
            { "root-metadata-missing" },
            { "pin-U1" },
            { "pin-U2" },
            { "pin-U3" },
            { "pin-S1" },
            { "pin-S2" },
            { "pin-S1-exact" },
            { "pin-S3" },
            { "pin-S8" },
            { "pin-F1" },
            { "unavailable-source" },
            { "escape-unknown" },
            { "groups-unknown" },
            { "index-not-collected-transitive" },
            { "incomplete-two-failures" },
            { "self-loop-unknown-root-version" },
        };

    [Theory]
    [MemberData(nameof(IncompleteCases))]
    public void T19_NoFalseUnsatisfiableOrOptimal(string name)
    {
        var result = Run(name);

        Assert.NotEqual(SearchStatus.Unsatisfiable, result.Status);
        Assert.NotEqual(SearchStatus.Optimal, result.Status);
        Assert.NotEmpty(result.Incompleteness);
    }

    // ---- Инварианты результата по всем случаям файла ----

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var row in StatusCases())
        {
            data.Add((string)row[0]);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void T19_Status_SearchNeverAssigns_InvalidInputCollectionFailedValidationFailed(string name)
    {
        var status = Run(name).Status;

        Assert.NotEqual(SearchStatus.InvalidInput, status);
        Assert.NotEqual(SearchStatus.CollectionFailed, status);
        Assert.NotEqual(SearchStatus.ValidationFailed, status);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void T19_NuGetValidation_IsAlwaysNotRun(string name) =>
        Assert.Equal(NuGetValidationStatus.NotRun, Run(name).NuGetValidation);

    [Theory]
    [MemberData(nameof(StatusCases))]
    public void T19_Status_HasSolutionEquivalentToCatalogAndGraph(string name, SearchStatus expected)
    {
        var result = Run(name);

        Assert.Equal(expected.HasSolution(), result.HasSolution);
        Assert.Equal(result.HasSolution, result.Catalog.Count > 0);
        Assert.Equal(result.HasSolution, result.Graph is not null);
        Assert.Equal(result.Graph is not null, result.Resolution is not null);
    }

    [Theory]
    [MemberData(nameof(StatusCases))]
    public void T19_Status_ProvenStatusesRequireExhaustedSearchWithoutIncompleteness(string name, SearchStatus expected)
    {
        var result = Run(name);

        Assert.Equal(expected.RequiresCompleteData(), result.Status.RequiresCompleteData());
        if (result.Status.RequiresCompleteData())
        {
            Assert.Equal(SearchStopReason.Exhausted, result.StopReason);
            Assert.Empty(result.Incompleteness);
        }
    }

    [Theory]
    [MemberData(nameof(StatusCases))]
    public void T19_Status_WithoutSolutionHasEmptyCatalog(string name, SearchStatus expected)
    {
        var result = Run(name);

        if (expected is SearchStatus.IncompleteMetadata or SearchStatus.SearchLimitReached or SearchStatus.Unsatisfiable)
        {
            Assert.Empty(result.Catalog);
            Assert.Null(result.Graph);
            Assert.Null(result.Score);
        }
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void T19_Catalog_IsSortedByUniqueIds(string name)
    {
        var result = Run(name);

        for (var i = 1; i < result.Catalog.Count; i++)
        {
            Assert.True(Comparer<PackageId>.Default.Compare(result.Catalog[i - 1].Id, result.Catalog[i].Id) < 0, $"Записи каталога не упорядочены по ID: {Catalog(result)}");
        }
    }

    // ---- Диагностика: конфликты, причина остановки, объяснения pins, неполнота и диагностика лучшего решения ----

    [Theory]
    [InlineData("t10")]
    [InlineData("pin-S1")]
    [InlineData("t06-pin")]
    public void T19_Diagnostics_ContainOnlyResultLevelMessages(string name)
    {
        var result = Run(name);
        var allowed = result.Conflicts.Select(static conflict => conflict.Diagnostic)
            .Concat(result.Catalog.OfType<CatalogEntry.Pin>().Select(static pin => (Diagnostic?)pin.Justification.Diagnostic))
            .Concat(result.Incompleteness.Select(static gap => (Diagnostic?)gap.Diagnostic))
            .Concat(result.Resolution?.Diagnostics ?? [])
            .OfType<Diagnostic>()
            .ToHashSet();

        Assert.All(result.Diagnostics, diagnostic =>
        {
            if (diagnostic.Code != DiagnosticCode.SearchLimitReached)
            {
                Assert.Contains(diagnostic, allowed);
            }
        });
        Assert.All(result.Conflicts.Select(static conflict => conflict.Diagnostic!), diagnostic => Assert.Contains(result.Diagnostics, actual => SameAddress(actual, diagnostic)));
        Assert.All(result.Catalog.OfType<CatalogEntry.Pin>(), pin => Assert.Contains(pin.Justification.Diagnostic, result.Diagnostics));
        Assert.All(result.Incompleteness, gap => Assert.Contains(result.Diagnostics, actual => SameAddress(actual, gap.Diagnostic)));
    }

    [Fact]
    public void T19_Diagnostics_UnsatisfiableCarriesOnlyConflictMessages()
    {
        var result = Run("t10");

        Assert.Equal(result.Conflicts.Count, result.Diagnostics.Count);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void T19_Diagnostics_AreUniqueAndOrderedBySeverity(string name)
    {
        var result = Run(name);

        for (var i = 1; i < result.Diagnostics.Count; i++)
        {
            Assert.True(result.Diagnostics[i - 1].Severity >= result.Diagnostics[i].Severity, $"Порядок серьёзности нарушен: {result.Diagnostics[i - 1]} → {result.Diagnostics[i]}");
            Assert.DoesNotContain(result.Diagnostics.Skip(i), diagnostic => diagnostic.Equals(result.Diagnostics[i - 1]));
        }
    }

    [Fact]
    public void T18_SameResolverInstanceKeepsNoStateBetweenCalls()
    {
        // Один экземпляр на несколько вызовов: результат каждого вызова тот же, что у свежего экземпляра.
        var snapshot = SearchFixtureScenarios.T17().Build();
        var searcher = new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed);
        var minimal = TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Build();
        var latest = TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(OptimizationStrategy.Latest).Build();

        var reusedMinimal = searcher.Search(minimal);
        var reusedLatest = searcher.Search(latest);
        var reusedAgain = searcher.Search(minimal);

        Assert.Equal(SearchStatus.Optimal, reusedMinimal.Status);
        Assert.NotEqual(reusedMinimal.Catalog, reusedLatest.Catalog);
        Assert.Equal(new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed).Search(minimal), reusedAgain);
        Assert.Equal(new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed).Search(latest), reusedLatest);
    }

    // ---- Элементы неполноты несут диапазоны ----

    [Fact]
    public void T19_Incompleteness_ItemsCarryRanges_PinCandidateCarriesUserAndFixedEdges()
    {
        var item = Assert.Single(Run("pin-S1").Incompleteness);

        Assert.Contains(item.Diagnostic.Constraints, constraint => constraint.TargetId.Value == "S1C" && constraint.Range.ToString() == "[2.10.0, )" && constraint.Source is ConstraintSource.FromRequirements { Section: RequirementsSection.Constraints });
        var edge = Assert.Single(item.Diagnostic.Constraints, constraint => constraint.Source is ConstraintSource.FromDependency);
        var parent = ((ConstraintSource.FromDependency)edge.Source).Parent;
        Assert.Equal(("S1C", "[2.0.0, )", "S1", "1.0.0"), (edge.TargetId.Value, edge.Range.ToString(), parent.Id.Value, parent.Version.ToString()));
    }

    [Fact]
    public void T19_Incompleteness_ItemsCarryRanges_PinCandidateCarriesOnlyItsOwnEdges()
    {
        // Диапазоны пакета B1 — только ребро U1 1.0.0; ограничение на C1 к элемента B1 не относится.
        var item = Assert.Single(Run("pin-U1").Incompleteness);

        Assert.Equal("B1", item.Diagnostic.Package!.Value);
        var constraint = Assert.Single(item.Diagnostic.Constraints);
        Assert.Equal(("B1", "[1.0.0, )", "U1", "1.0.0"), (constraint.TargetId.Value, constraint.Range.ToString(), ((ConstraintSource.FromDependency)constraint.Source).Parent.Id.Value, ((ConstraintSource.FromDependency)constraint.Source).Parent.Version.ToString()));
    }

    [Fact]
    public void T19_Incompleteness_ItemsCarryRanges_RootItemCarriesOwnRanges()
    {
        var item = Assert.Single(Run("t19-R").Incompleteness);

        Assert.Equal([RequirementsSection.Packages], item.Diagnostic.Constraints.Select(static constraint => ((ConstraintSource.FromRequirements)constraint.Source).Section));
        Assert.All(item.Diagnostic.Constraints, constraint => Assert.Equal("R", constraint.TargetId.Value));
    }

    // ---- Аргументы и опции ----

    [Fact]
    public void T19_Arguments_AreValidatedLikeNaturalResolver()
    {
        var snapshot = SearchFixtureScenarios.T06().Build();
        var searcher = new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed);

        Assert.Throws<ArgumentNullException>(() => new SearchResolver(null!, Net8, PrereleasePolicy.Disallowed));
        Assert.Throws<ArgumentNullException>(() => searcher.Search(null!));
        Assert.Throws<ArgumentException>(() => searcher.Search(TestRequirements.Roots(("A", "*")).Build(targetFramework: "net6.0")));
        Assert.Throws<ArgumentException>(() => searcher.Search(TestRequirements.Roots(("A", "*")).Build(prerelease: PrereleasePolicy.Allowed)));
    }

    [Fact]
    public void T19_Options_AreValidatedInConstructor()
    {
        Assert.Equal(SearchOptions.DefaultMaxStates, new SearchOptions().MaxStates);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SearchOptions(maxStates: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SearchOptions(timeLimit: TimeSpan.Zero, elapsed: () => TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new SearchOptions(timeLimit: TimeSpan.FromSeconds(1)));
    }

    // ---- Помощники ----

    private static SearchResult Run(string name) => Runs[name]();

    private static SearchResult Search(InMemorySnapshot snapshot, TestRequirementsBuilder requirements, SearchOptions? options = null) =>
        new SearchResolver(snapshot, Net8, PrereleasePolicy.Disallowed, options).Search(requirements.Build());

    private static SearchResult PinCandidates(TestRequirementsBuilder requirements, SearchOptions? options = null) =>
        Search(SearchFixtureScenarios.T19PinCandidates().Build(), requirements, options);

    private static string Catalog(SearchResult result) =>
        string.Join(" | ", result.Catalog.Select(static entry => entry switch
        {
            CatalogEntry.Root root => $"{root.Id} {root.Version} root {root.Rank}",
            CatalogEntry.Pin pin => $"{pin.Id} {pin.Version} pin",
            _ => throw new InvalidOperationException($"Неизвестный вид записи каталога: {entry.Kind}."),
        }));

    private static Gap[] Gaps(SearchResult result) =>
        [.. result.Incompleteness.Select(Gap.Of)];

    // Та же диагностика по адресу факта (код, пакет, версия, feed, текст): элемент неполноты повторяет её с диапазонами.
    private static bool SameAddress(Diagnostic left, Diagnostic right) =>
        left.Code == right.Code
        && Equals(left.Package, right.Package)
        && Equals(left.Version?.Version, right.Version?.Version)
        && Equals(left.Source, right.Source)
        && string.Equals(left.Message, right.Message, StringComparison.Ordinal);

    private static SnapshotBuilder PrereleaseOnlyRoot() =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("2.5.0-rc"));

    private static SnapshotBuilder RootWithUnavailableNewest() =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0").Version("2.0.0", v => v.Unavailable(403)));

    private static SnapshotBuilder RootWithUnknownOldest() =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0"));

    private static SnapshotBuilder RootWithMissingMetadata() =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0", v => v.Missing()));

    private static SnapshotBuilder RootWithUnavailableVersion() =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0", v => v.Unavailable(404)));

    private static SnapshotBuilder RootWithUnknownAssets() =>
        new SnapshotBuilder("net8.0").Package("A", p => p.Version("1.0.0", v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected)));

    // A 1.0.0 → B [1.0.0,) и D [1.0.0,); B 1.0.0 → D [1.0.0,2.0.0); B 2.0.0 — зависимости неизвестны; constraints D [5.0.0,).
    private static SnapshotBuilder UnknownGroupsAboveNatural() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("D", "[1.0.0,)")))
            .Package("B", p => p
                .Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)"))
                .Version("2.0.0", v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected)))
            .Package("D", p => p.Version("1.0.0"));

    // A: 1.0.0 → C [1.0.0,), 2.0.0 → C [5.0.0,), 3.0.0 — непроверенная; C: 1.0.0; constraints C [2.0.0,): обе
    // подтверждённые версии A ведут к доказанному конфликту, а непроверенная могла бы дать решение.
    private static SnapshotBuilder IncompleteWithTwoFailingVersions() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)"))
                .Version("2.0.0", v => v.DependsOn("C", "[5.0.0,)"))
                .Version("3.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
            .Package("C", p => p.Version("1.0.0"));

    // A: 1.0.0 → B [1.0.0,), 2.0.0 — непроверенная, без зависимостей; B 1.0.0 → B [1.0.0,) — петля.
    private static SnapshotBuilder SelfLoopBehindUnknownRootVersion() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)"))
                .Version("2.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")));

    // A: 1.0.0 → C [2.0.0,) — непроверенная, 2.0.0 → C [1.0.0,) — доступная; C: 1.0.0, 2.0.0; constraints C [2.0.0,).
    private static SnapshotBuilder UnverifiedOlderRootWithoutPin() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p
                .Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)").AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("2.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Versions("1.0.0", "2.0.0"));

    // R 1.0.0 → S7P [1.0.0,) и Y [1.0.0,); S7P 1.0.0 без зависимостей, 2.0.0 → SQ [1.0.0,), 3.0.0; SQ 1.0.0 не проверена,
    // 2.0.0; Y 1.0.0 → W [5.0.0,), Y 2.0.0 без зависимостей; W 1.0.0. SQ не достигается ни в одном состоянии поиска.
    private static SnapshotBuilder UnreachedBehindUnpinnedVersion() =>
        new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("S7P", "[1.0.0,)").DependsOn("Y", "[1.0.0,)")))
            .Package("S7P", p => p.Version("1.0.0").Version("2.0.0", v => v.DependsOn("SQ", "[1.0.0,)")).Version("3.0.0"))
            .Package("SQ", p => p.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0"))
            .Package("Y", p => p.Version("1.0.0", v => v.DependsOn("W", "[5.0.0,)")).Version("2.0.0"))
            .Package("W", p => p.Version("1.0.0"));

    // Roots A (4.0.0, 3.0.0, 2.0.0, 1.0.0) и B (2.0.0, 1.0.0). Комбинации с Z [5.0.0,) решений не имеют (у Z только
    // 1.0.0): A 2.0.0, A 1.0.0 и B 2.0.0 зависят от Z. P достигается при B 1.0.0, а при A 1.0.0 — ещё и напрямую.
    // A 4.0.0 → W2 → U [2.0.0,), а P 1.0.0 → U [1.0.0]: без pin P 2.0.0 → U [2.0.0,) конфликт. A 3.0.0 — ромб Q/W → V,
    // который лечит pin Q 2.0.0. При <paramref name="pAvailable"/> версия P 2.0.0 подтверждена.
    private static SnapshotBuilder BoundRecordedInTwoCombinations(bool pAvailable) =>
        new SnapshotBuilder("net8.0")
            .Package("A", p =>
            {
                p.Version("4.0.0", v => v.DependsOn("W2", "[1.0.0,)"))
                    .Version("3.0.0", v => v.DependsOn("Q", "[1.0.0,)").DependsOn("W", "[1.0.0,)"))
                    .Version("2.0.0", v => v.DependsOn("Z", "[5.0.0,)"))
                    .Version("1.0.0", v => v.DependsOn("Z", "[5.0.0,)").DependsOn("P", "[1.0.0,)"));
            })
            .Package("B", p =>
            {
                p.Version("2.0.0", v => v.DependsOn("Z", "[5.0.0,)"))
                    .Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)"));
            })
            .Package("Z", p => p.Version("1.0.0"))
            .Package("P", p =>
            {
                p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0]"))
                    .Version("2.0.0", v => v.DependsOn("U", "[2.0.0,)"));
                if (!pAvailable)
                {
                    p.Version("2.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked));
                }
            })
            .Package("Q", p => p.Version("1.0.0", v => v.DependsOn("V", "[1.0.0,2.0.0)")).Version("2.0.0", v => v.DependsOn("V", "[2.0.0,)")))
            .Package("W", p => p.Version("1.0.0", v => v.DependsOn("V", "[2.0.0,)")))
            .Package("V", p => p.Versions("1.0.0", "2.0.0"))
            .Package("W2", p => p.Version("1.0.0", v => v.DependsOn("U", "[2.0.0,)")))
            .Package("U", p => p.Versions("1.0.0", "2.0.0"));

    // A 1.0.0 → Zzz [1.0.0,); индекс Zzz не собран.
    private static SnapshotBuilder TransitiveIndexNotCollected() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("Zzz", "[1.0.0,)")))
            .Package("Zzz", p => p.IndexNotCollected(NuGetOrg));
}
