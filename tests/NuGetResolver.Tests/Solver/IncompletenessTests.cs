using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Неполнота метаданных (задача 2; ТЗ §9.1, §9.4 п. 6–8, §9.5 последний абзац, §12 <c>IncompleteMetadata</c>): каждый вид
/// неполноты различим по коду диагностики, нормализованной причине и адресу (пакет, версия, feed) — чтобы оркестратор
/// мог собрать перечень недостающего и никогда не принял неизвестное за отсутствие.
/// </summary>
/// <remarks>
/// <see cref="DiagnosticCode"/> не расширяется: вид неполноты выражается существующим кодом и полем
/// <see cref="Diagnostic.MetadataReason"/> (план D20). При <c>Converged</c> сообщается только то, что могло бы изменить
/// результат: версии в активном диапазоне не выше выбранной (план M); в циклической системе, где выбор дошёл до точного
/// поиска, — ещё и непроверенные версии, которые выбор мог бы взять. Пустой домен при неполных источниках пакета —
/// не доказанный конфликт, а неполнота.
/// </remarks>
public sealed class IncompletenessTests
{
    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    private const string Internal = "internal";

    private static readonly PackageId C = PackageId.Create("C");

    // ---- Уровень источника: индекс не собран, неполон, источник недоступен ----

    [Fact]
    public void Index_not_collected_is_IndexNotCollected_addressed_to_the_package_and_the_source()
    {
        // Блока пакета в feed нет вовсе: это «не спрашивали», а не «пакета нет» (пустой полный индекс — как раз «пакета нет»).
        var result = ResolveRoot(Repository(package: static p => { }).Build());

        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.IndexNotCollected, DiagnosticCode.MetadataMissing, MetadataUnavailableReason.NotCollected), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.MetadataReason));
        Assert.Equal(("C", NuGetOrg, (string?)null), (gap.Diagnostic.Package!.Value, gap.Diagnostic.Source!.Name, gap.Diagnostic.Version?.Version.ToString()));
    }

    [Fact]
    public void Index_not_collected_is_not_mistaken_for_a_proven_absence()
    {
        var result = ResolveRoot(Repository(package: static p => { }).Build());

        var violation = Assert.Single(result.Violations);
        Assert.Equal(DiagnosticCode.MetadataMissing, violation.Diagnostic!.Code);
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("индекс версий не собран", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Incomplete_index_is_VersionListIncomplete_with_the_reason_and_detail_of_the_index()
    {
        // Перечисленные версии пригодны; неполнота списка — предупреждение с причиной и деталями.
        var result = ResolveRoot(Repository(package: static p => p.IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure, "registration 503").Version("1.0.0")).Build());

        Assert.Equal([("C", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.VersionListIncomplete, DiagnosticCode.VersionListIncomplete, MetadataUnavailableReason.TemporaryFailure, "registration 503"), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.MetadataReason, gap.Diagnostic.Detail));
        Assert.Equal(("C", NuGetOrg), (gap.Diagnostic.Package!.Value, gap.Diagnostic.Source!.Name));
    }

    [Theory]
    [InlineData(MetadataUnavailableReason.TemporaryFailure)]
    [InlineData(MetadataUnavailableReason.SourceError)]
    [InlineData(MetadataUnavailableReason.NotCollected)]
    public void Incomplete_index_carries_whichever_reason_the_index_has(MetadataUnavailableReason reason)
    {
        var result = ResolveRoot(Repository(package: p => p.IndexIncomplete(NuGetOrg, reason).Version("1.0.0")).Build());

        Assert.Equal(reason, Assert.Single(result.Incompleteness).Diagnostic.MetadataReason);
    }

    [Fact]
    public void Unavailable_source_is_SourceUnavailable_with_its_reason_and_detail()
    {
        // 403 на service index: данные источника неполны, но не «пакетов нет» (ТЗ §9.5, T30).
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal, state: SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"))
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.From(Internal, b => b.Versions()))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.SourceUnavailable, DiagnosticCode.VersionListIncomplete, MetadataUnavailableReason.SourceAccessDenied, "service index"), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.MetadataReason, gap.Diagnostic.Detail));
        Assert.Equal(("C", Internal), (gap.Diagnostic.Package!.Value, gap.Diagnostic.Source!.Name));
    }

    [Fact]
    public void Unavailable_source_still_lets_its_collected_data_be_used()
    {
        // Данные недоступного источника всё равно читаются: перечисленная версия пригодна.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal, state: SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index"))
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.From(Internal, b => b.Version("1.0.0")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("C", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Equal(IncompletenessKind.SourceUnavailable, Assert.Single(result.Incompleteness).Kind);
    }

    // ---- Уровень версии: записи нет, группы неизвестны ----

    [Fact]
    public void Missing_version_record_is_VersionMetadataMissing_with_its_reason()
    {
        var result = ResolveRoot(Repository(package: static p => p.Version("1.0.0", static v => v.Missing(MetadataUnavailableReason.NotCollected))).Build());

        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.VersionMetadataMissing, DiagnosticCode.MetadataMissing, MetadataUnavailableReason.NotCollected, "1.0.0"), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.MetadataReason, gap.Diagnostic.Version!.Version.ToString()));
        Assert.Equal(NuGetOrg, gap.Diagnostic.Source!.Name);
    }

    [Theory]
    [InlineData(MetadataUnavailableReason.Corrupted, null)]
    [InlineData(MetadataUnavailableReason.Expired, null)]
    [InlineData(MetadataUnavailableReason.SourceAccessDenied, "registration")]
    public void Missing_version_record_carries_its_reason_and_detail(MetadataUnavailableReason reason, string? detail)
    {
        var result = ResolveRoot(Repository(package: p => p.Version("1.0.0", v => v.Missing(reason, detail))).Build());

        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((reason, detail), (gap.Diagnostic.MetadataReason, gap.Diagnostic.Detail));
        Assert.Equal(DiagnosticSeverity.Warning, gap.Diagnostic.Severity);
    }

    [Fact]
    public void Unknown_dependency_groups_are_DependencyGroupsUnknown_with_the_reason_of_the_version()
    {
        var result = ResolveRoot(Repository(package: static p => p.Version("1.0.0", static v => v.GroupsUnknown(MetadataUnavailableReason.SourceAccessDenied, "registration"))).Build());

        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.DependencyGroupsUnknown, DiagnosticCode.MetadataMissing, MetadataUnavailableReason.SourceAccessDenied, "registration"), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.MetadataReason, gap.Diagnostic.Detail));
        Assert.Equal(("C", "1.0.0", NuGetOrg), (gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString(), gap.Diagnostic.Version!.Source.Name));
    }

    // ---- Уровень доступности: Unknown не выбирается и не является доказательством отсутствия ----

    [Fact]
    public void Unknown_availability_below_the_chosen_version_is_reported_and_the_next_is_chosen()
    {
        var result = ResolveRoot(Repository(package: static p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.Expired)).Version("2.0.0")).Build());

        Assert.Equal([("C", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, DiagnosticCode.AvailabilityUnknown, "1.0.0"), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.Version!.Version.ToString()));
        Assert.Equal(AvailabilityReason.Expired, gap.Diagnostic.Availability!.Reason);
    }

    [Fact]
    public void Unknown_availability_record_is_carried_over_verbatim()
    {
        var snapshot = Repository(package: static p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.Expired, attempts: 2, httpStatus: null).CheckedAt(new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero)))).Build();

        var gap = Assert.Single(Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0"))).Incompleteness);

        Assert.Equal(snapshot.GetAvailability(new SourcedPackageIdentity(snapshot.Sources[0], C, Version("1.0.0"))), gap.Diagnostic.Availability);
    }

    [Theory]
    [InlineData(AvailabilityReason.Expired)]
    [InlineData(AvailabilityReason.AccessContextMismatch)]
    [InlineData(AvailabilityReason.TemporaryFailure)]
    [InlineData(AvailabilityReason.AuthenticationFailed)]
    [InlineData(AvailabilityReason.NotChecked)]
    public void Unknown_availability_is_never_selected_and_blocks_with_its_own_reason(AvailabilityReason reason)
    {
        var result = ResolveRoot(Repository(package: p => p.Version("1.0.0", v => v.AvailabilityUnknown(reason))).Build());

        Assert.Equal([("R", "1.0.0")], Assignments(result));
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, reason), (gap.Kind, gap.Diagnostic.Availability!.Reason));
        Assert.True(gap.BlocksProof);
        var violation = Assert.Single(result.Violations);
        Assert.Equal(DiagnosticCode.AvailabilityUnknown, violation.Diagnostic!.Code);
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_availability_above_the_chosen_version_is_not_reported_when_converged()
    {
        // Версии выше выбранной результат не меняют — при Converged о них не сообщается.
        var result = ResolveRoot(Repository(package: static p => p.Version("1.0.0").Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))).Build());

        Assert.Equal([("C", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Incompleteness);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Unavailable_version_above_the_chosen_version_is_not_reported_when_converged_either()
    {
        var result = ResolveRoot(Repository(package: static p => p.Version("1.0.0").Version("2.0.0", static v => v.Unavailable())).Build());

        Assert.Equal([("C", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Exclusions);
    }

    // ---- Assets неизвестны: версия выбираема, совместимость не подтверждена, доказательство не блокируется ----

    [Fact]
    public void Unknown_assets_are_selectable_and_flagged_unverified_without_blocking_proof()
    {
        var result = ResolveRoot(Repository(package: static p => p.Version("1.0.0", static v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))).Build());

        Assert.Equal([("C", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.CompatibilityUnverified, DiagnosticCode.CompatibilityUnverified, MetadataUnavailableReason.NotCollected, "1.0.0"), (gap.Kind, gap.Diagnostic.Code, gap.Diagnostic.MetadataReason, gap.Diagnostic.Version!.Version.ToString()));
        Assert.False(gap.IsCollectable);
        Assert.False(gap.BlocksProof);
        Assert.Equal(DiagnosticSeverity.Warning, gap.Diagnostic.Severity);
    }

    // ---- Неполные источники и пустой домен: причина не доказана, пока источники не собраны (ТЗ §9.5, §12) ----

    [Theory]
    [InlineData("SourceUnavailable", IncompletenessKind.SourceUnavailable, MetadataUnavailableReason.SourceAccessDenied)]
    [InlineData("IndexNotCollected", IncompletenessKind.IndexNotCollected, MetadataUnavailableReason.NotCollected)]
    [InlineData("IndexIncomplete", IncompletenessKind.VersionListIncomplete, MetadataUnavailableReason.TemporaryFailure)]
    public void No_version_in_range_with_an_incomplete_source_is_unconfirmed_not_a_proven_conflict(string gap, IncompletenessKind kind, MetadataUnavailableReason reason)
    {
        // R → C [2.0.0,); в собранном nuget.org только C 1.0.0; приоритетный internal неполон: в его несобранных данных
        // может быть C 2.0.0 и выше. «В источниках нет версий в диапазоне» — не доказанный конфликт.
        var result = Resolve(IncompleteSourceRepository(gap).Build(), TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyTargetMissing, "C", gap == "IndexNotCollected" ? DiagnosticCode.MetadataMissing : DiagnosticCode.VersionListIncomplete), (violation.Kind, violation.Package!.Value, violation.Diagnostic!.Code));
        Assert.Contains("В диапазоне [2.0.0, ) нет подходящей версии: в собранных источниках нет версий в этом диапазоне", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Разрешение невозможно", violation.Diagnostic.Message, StringComparison.Ordinal);
        var item = Assert.Single(result.Incompleteness);
        Assert.Equal((kind, "C", Internal, reason), (item.Kind, item.Diagnostic.Package!.Value, item.Diagnostic.Source!.Name, item.Diagnostic.MetadataReason));
        Assert.True(item.BlocksProof);
    }

    [Fact]
    public void No_version_in_range_with_complete_sources_is_a_proven_conflict()
    {
        // Контроль: оба индекса полны и версии в диапазоне нет ни в одном — конфликт доказан.
        var result = Resolve(IncompleteSourceRepository(gap: null).Build(), TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Contains("Разрешение невозможно для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void All_versions_unavailable_with_an_uncollected_source_is_unconfirmed_not_a_proven_conflict()
    {
        // R → C [1.0.0,); в nuget.org только C 1.0.0 и она подтверждённо недоступна; internal не собран — там могут быть другие версии.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source(Internal)
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0", static v => v.Unavailable(403)))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyTargetMissing, DiagnosticCode.MetadataMissing), (violation.Kind, violation.Diagnostic!.Code));
        Assert.Contains("все версии (1) подтверждённо недоступны", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(IncompletenessKind.IndexNotCollected, Assert.Single(result.Incompleteness).Kind);
    }

    [Theory]
    [InlineData("NotCollected", true, MetadataUnavailableReason.NotCollected, IncompletenessKind.IndexNotCollected, DiagnosticCode.MetadataMissing)]
    [InlineData("NotCollected", false, MetadataUnavailableReason.NotCollected, IncompletenessKind.IndexNotCollected, DiagnosticCode.MetadataMissing)]
    [InlineData("Incomplete", true, MetadataUnavailableReason.TemporaryFailure, IncompletenessKind.VersionListIncomplete, DiagnosticCode.VersionListIncomplete)]
    [InlineData("Unavailable", true, MetadataUnavailableReason.SourceAccessDenied, IncompletenessKind.SourceUnavailable, DiagnosticCode.VersionListIncomplete)]
    public void Fixed_version_unavailable_in_the_collected_source_with_an_incomplete_source_reports_the_gap(string gap, bool onRoot, MetadataUnavailableReason reason, IncompletenessKind kind, DiagnosticCode code)
    {
        // Версия A 9.9.9 root/pin есть в собранном nuget.org и подтверждённо недоступна там (403); источник internal
        // неполон — в нём та же версия может быть доступна (ТЗ §9.4 п. 5). Недоступность «во всех разрешённых источниках»
        // не доказана: пробел источника адресуется циклу «собрать недостающее» так же, как для обычного пакета, — иначе
        // результат с нарушением и пустой Incompleteness неотличим от доказанного отказа.
        var builder = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source(Internal, state: gap == "Unavailable" ? SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index") : null)
            .Package("A", p =>
            {
                p.Version("9.9.9", static v => v.Unavailable(403));
                if (gap == "Incomplete")
                {
                    p.IndexIncomplete(Internal, MetadataUnavailableReason.TemporaryFailure);
                }
            });
        if (!onRoot)
        {
            builder.Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[9.9.9, 10.0.0)")));
        }

        var result = onRoot
            ? Resolve(builder.Build(), TestRequirements.Roots(("A", "*")).Build(), Fixed.Roots(("A", "9.9.9")))
            : Resolve(builder.Build(), TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("A", "9.9.9")));

        Assert.IsType<ResolutionOutcome.Converged>(result.Outcome);
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.VersionUnavailable, "A"), (violation.Kind, violation.Package!.Value));

        var item = Assert.Single(result.Incompleteness);
        Assert.Equal((kind, code, "A", Internal, reason), (item.Kind, item.Diagnostic.Code, item.Diagnostic.Package!.Value, item.Diagnostic.Source!.Name, item.Diagnostic.MetadataReason));
        Assert.Null(item.Diagnostic.Version);
        Assert.True(item.BlocksProof);
        Assert.True(item.IsCollectable);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Equals(item.Diagnostic));
    }

    [Fact]
    public void Fixed_version_unavailable_in_every_complete_source_stays_a_proven_violation_without_incompleteness()
    {
        // Контроль: internal полон, и в нём версии нет — недоступность во всех разрешённых источниках доказана.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source(Internal)
            .Package("A", p =>
            {
                p.Version("9.9.9", static v => v.Unavailable(403));
                p.From(Internal, static b => b.Versions());
            })
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("A", "*")).Build(), Fixed.Roots(("A", "9.9.9")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal(ViolationKind.VersionUnavailable, violation.Kind);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void Fixed_version_confirmed_in_one_source_does_not_report_gaps_of_other_sources()
    {
        // В nuget.org версия подтверждённо недоступна, в собранном internal — доступна, третий источник не собран:
        // фиксированная версия подтверждена, и пробелы прочих источников на неё не влияют.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source(Internal)
            .Source("third")
            .Package("A", p =>
            {
                p.Version("9.9.9", static v => v.Unavailable(403));
                p.From(Internal, static b => b.Version("9.9.9"));
            })
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("A", "*")).Build(), Fixed.Roots(("A", "9.9.9")));

        Assert.Empty(result.Violations);
        Assert.Empty(result.Incompleteness);
        Assert.Equal(Internal, Assert.Single(result.Graph!.Packages).Identity.Source.Name);
    }

    [Fact]
    public void Fixed_version_unavailable_in_the_collected_source_with_an_uncollected_source_makes_an_exhausted_search_inconclusive()
    {
        // Root X 1.0.0 в собранном nuget.org подтверждённо недоступна, internal для X не собран; под ним — расходящийся
        // цикл без неподвижной точки при полных данных A и B. Пока не доказано, что X 1.0.0 недоступна во всех источниках
        // (в internal у неё могли быть другие метаданные), отсутствие естественного графа не доказано: Inconclusive,
        // а не NoFixedPoint.
        var result = Resolve(UnavailableRootOverDivergentCycle().Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        var item = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.IndexNotCollected, "X", Internal), (item.Kind, item.Diagnostic.Package!.Value, item.Diagnostic.Source!.Name));
        Assert.True(item.BlocksProof);
    }

    [Fact]
    public void Fixed_version_unavailable_in_every_complete_source_keeps_an_exhausted_search_proven()
    {
        // Контроль: internal полон и пуст для X, A и B — недоступность X доказана, цикл исчерпан полностью.
        var result = Resolve(UnavailableRootOverDivergentCycle(collectedInternal: true).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void Exhaustion_of_GetCandidates_agrees_with_resolution_about_incomplete_sources()
    {
        // Тот же факт в домене кандидатов: IsComplete = false, и текст причины не утверждает невозможность.
        var set = Resolver(IncompleteSourceRepository("IndexNotCollected").Build()).GetCandidates(C, [Range("[2.0.0,)")], RangeUsage.Dependency);

        Assert.Empty(set.Eligible);
        Assert.False(set.IsComplete);
        Assert.Equal(CandidateExhaustionKind.IncompleteMetadata, set.Exhaustion!.Kind);
        Assert.Contains("нет подходящей версии", set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
    }

    // ---- Что не попадает в неполноту ----

    [Fact]
    public void Unreached_constraint_only_id_never_enters_incompleteness()
    {
        // Пакет X не достигнут: его несобранные данные — не неполнота результата, и его никто не спрашивает (ТЗ §9.1 п. 5).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0"))
            .Package("X", p => p.Version("1.0.0", static v => v.Missing(MetadataUnavailableReason.NotCollected)).IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Constraints(("X", "[1.0.0,)")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Empty(result.Incompleteness);
        Assert.False(snapshot.Calls.WasRequested(Id("X")));
    }

    [Fact]
    public void Versions_outside_the_active_range_do_not_enter_incompleteness()
    {
        // R → C [2.0.0,): непроверенная 1.0.0 вне диапазона — не неполнота этого результата.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("C", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void Complete_data_leaves_incompleteness_empty()
    {
        var result = ResolveRoot(Repository(package: static p => p.Version("1.0.0")).Build());

        Assert.Equal([("C", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Incompleteness);
        Assert.Empty(result.Diagnostics);
    }

    // ---- Признаки вида неполноты: первые шесть собираются повторно и блокируют доказательство ----

    [Theory]
    [InlineData(IncompletenessKind.IndexNotCollected)]
    [InlineData(IncompletenessKind.VersionListIncomplete)]
    [InlineData(IncompletenessKind.SourceUnavailable)]
    [InlineData(IncompletenessKind.VersionMetadataMissing)]
    [InlineData(IncompletenessKind.DependencyGroupsUnknown)]
    [InlineData(IncompletenessKind.AvailabilityUnknown)]
    public void Data_gaps_are_collectable_and_block_the_proof(IncompletenessKind kind)
    {
        var item = new IncompletenessItem(kind, new Diagnostic(DiagnosticSeverity.Warning, DiagnosticCode.MetadataMissing, "текст"));

        Assert.True(item.IsCollectable);
        Assert.True(item.BlocksProof);
    }

    [Fact]
    public void Unverified_compatibility_is_neither_collectable_nor_blocking()
    {
        // V3-метаданные assets не отдают: повторным сбором не устраняется; ТЗ §9.1 допускает пометить до restore.
        var item = new IncompletenessItem(IncompletenessKind.CompatibilityUnverified, new Diagnostic(DiagnosticSeverity.Warning, DiagnosticCode.CompatibilityUnverified, "текст"));

        Assert.False(item.IsCollectable);
        Assert.False(item.BlocksProof);
    }

    // ---- Помощники ----

    /// <summary>
    /// R 1.0.0 → C [2.0.0,); в nuget.org только C 1.0.0. При <paramref name="gap"/> ≠ null источник internal неполон
    /// соответствующим образом и C в нём не описана; иначе internal полон и C в нём нет.
    /// </summary>
    private static SnapshotBuilder IncompleteSourceRepository(string? gap) =>
        new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source(Internal, state: gap == "SourceUnavailable" ? SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index") : null)
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p =>
            {
                p.Version("1.0.0");
                switch (gap)
                {
                    case null:
                        p.From(Internal, static b => b.Versions());
                        break;
                    case "IndexIncomplete":
                        p.From(Internal, b => b.Incomplete(MetadataUnavailableReason.TemporaryFailure));
                        break;
                }
            });

    /// <summary>R 1.0.0 → C ≥ 1.0.0; блок C в nuget.org задаёт тест.</summary>
    private static SnapshotBuilder Repository(Action<PackageBuilder> package) =>
        new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", package);

    /// <summary>
    /// X 1.0.0 → A ≥ 1.0.0 в nuget.org, причём X 1.0.0 подтверждённо недоступна; под ним — расходящийся цикл
    /// A ↔ B: A 1.0.0 → B ≥ 1.0.0; A 2.0.0 → B ≥ 2.0.0; B 1.0.0 → A ≥ 2.0.0; B 2.0.0 без зависимостей. Данные A и B
    /// полны: internal для них собран и пуст. При <paramref name="collectedInternal"/> internal полон и пуст также для X,
    /// иначе для X он не собран.
    /// </summary>
    private static SnapshotBuilder UnavailableRootOverDivergentCycle(bool collectedInternal = false) =>
        new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source(Internal)
            .Package("X", p =>
            {
                p.Version("1.0.0", static v => v.Unavailable(403).DependsOn("A", "[1.0.0,)"));
                if (collectedInternal)
                {
                    p.From(Internal, static b => b.Versions());
                }
            })
            .Package("A", p =>
            {
                p.Version("1.0.0", static v => v.DependsOn("B", "[1.0.0,)"));
                p.Version("2.0.0", static v => v.DependsOn("B", "[2.0.0,)"));
                p.From(Internal, static b => b.Versions());
            })
            .Package("B", p =>
            {
                p.Version("1.0.0", static v => v.DependsOn("A", "[2.0.0,)"));
                p.Version("2.0.0");
                p.From(Internal, static b => b.Versions());
            });

    /// <summary>Естественное разрешение репозитория «R → C» с единственным root R 1.0.0.</summary>
    private static ResolutionResult ResolveRoot(InMemorySnapshot snapshot) =>
        ResolutionTestHelpers.Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));
}
