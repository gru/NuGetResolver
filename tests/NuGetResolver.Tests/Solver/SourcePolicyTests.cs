using System.Text.Json.Nodes;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Политика выбора источника для одной версии в нескольких feeds (задача 2, п. 2; ТЗ §4.3, §9.4 п. 5, §13 T22, T36):
/// явный приоритет — первый по порядку feed с пригодной записью; без приоритета — одинаковые метаданные обязательны,
/// иначе конфликт; доступность не переносится с feed на feed, метаданные разных feeds не смешиваются.
/// </summary>
/// <remarks>
/// Сценарий — фикстура <c>source-policy.json</c> (план D1): источники internal и nuget.org; PackageA 1.0.0 — разные
/// метаданные; PackageB 1.0.0 — подтверждённо недоступна в internal, доступна в nuget.org; PackageC 1.0.0 — доступность
/// в internal неизвестна; PackageD 1.0.0 — одинаковые метаданные; PackageE 1.0.0 — одна группа, записанная как
/// «net8.0» и «.NETCoreApp,Version=v8.0». Вариация без приоритета — те же данные, прочитанные из текста фикстуры
/// (<see cref="RepositoryFixtures.LoadText"/>), в двух порядках объявления источников.
/// </remarks>
public sealed class SourcePolicyTests
{
    private const string Internal = ResolverFixtureScenarios.Internal;

    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    private static readonly PackageId A = PackageId.Create("PackageA");

    private static readonly PackageId B = PackageId.Create("PackageB");

    private static readonly PackageId C = PackageId.Create("PackageC");

    private static readonly PackageId D = PackageId.Create("PackageD");

    private static readonly PackageId E = PackageId.Create("PackageE");

    // ---- Явный приоритет: запись приоритетного feed; записи более низких приоритетов не применяются ----

    [Fact]
    public void ExplicitPriority_applies_the_higher_priority_feed()
    {
        var set = Resolver(Load(ResolverFixtureScenarios.SourcePolicyFixture)).GetCandidates(A, [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", Internal)], Eligible(set));
        Assert.Null(set.Exhaustion);
        Assert.Empty(set.Exclusions);
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void ExplicitPriority_dependency_range_comes_from_the_higher_priority_feed_only()
    {
        // internal: A → X ≥ 1.0.0; nuget.org: A → X ≥ 2.0.0. Применён internal: X = 1.0.0, ребро — со ссылкой на internal.
        var result = Resolve(
            Load(ResolverFixtureScenarios.SourcePolicyFixture),
            TestRequirements.Roots(("PackageA", "*")).Build(),
            Fixed.Roots(("PackageA", "1.0.0")));

        Assert.Equal([("PackageA", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Equal([("X", "[1.0.0, )", "PackageA", "1.0.0", Internal)], Edges(result, "X"));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void ExplicitPriority_does_not_report_the_lower_priority_feed()
    {
        // Запись nuget.org подтверждённо недоступна, но restore по порядку NuGet.Config взял бы internal — не сообщается.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0"))
                .From(NuGetOrg, b => b.Version("1.0.0", static v => v.Unavailable())))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", Internal)], Eligible(set));
        Assert.Empty(set.Exclusions);
        Assert.Empty(set.Incompleteness);
    }

    [Fact]
    public void ExplicitPriority_unknown_availability_below_the_selected_feed_is_not_reported()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0"))
                .From(NuGetOrg, b => b.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", Internal)], Eligible(set));
        Assert.True(set.IsComplete);
    }

    // ---- Доступность не переносится с feed на feed: другой разрешённый источник допустим для той же версии ----

    [Fact]
    public void Unavailable_in_first_feed_and_Available_in_second_selects_the_second_without_carried_status()
    {
        var set = Resolver(Load(ResolverFixtureScenarios.SourcePolicyFixture)).GetCandidates(B, [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", NuGetOrg)], Eligible(set));
        Assert.Null(set.Exhaustion);
        Assert.Empty(set.Incompleteness);
    }

    [Fact]
    public void Unavailable_in_first_feed_is_a_confirmed_exclusion_of_that_feed_only()
    {
        var set = Resolver(Load(ResolverFixtureScenarios.SourcePolicyFixture)).GetCandidates(B, [Range("*")], RangeUsage.Root);

        var exclusion = Assert.Single(set.Exclusions);
        Assert.Equal((DiagnosticCode.VersionUnavailable, Internal, AvailabilityStatus.Unavailable), (exclusion.Code, exclusion.Source!.Name, exclusion.Availability!.Status));
    }

    [Fact]
    public void T36_version_unavailable_in_one_feed_and_available_in_another_is_taken_from_the_available_one()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.Unavailable()))
                .From(NuGetOrg, b => b.Version("1.0.0")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var node = Assert.Single(result.Graph!.Packages, static package => package.Id.Value == "P");
        Assert.Equal((NuGetOrg, AvailabilityStatus.Available), (node.Identity.Source.Name, node.Availability.Status));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Unavailable_in_every_allowed_feed_leaves_no_eligible_version()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.Unavailable()))
                .From(NuGetOrg, b => b.Version("1.0.0", static v => v.Unavailable(404))))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal(CandidateExhaustionKind.VersionUnavailable, set.Exhaustion!.Kind);
        Assert.Equal(2, set.Exclusions.Count);
    }

    // ---- Unknown в приоритетном feed: следующий источник допустим, а Unknown остаётся неполнотой ----

    [Fact]
    public void Unknown_in_priority_feed_falls_back_to_the_second_and_reports_incompleteness()
    {
        var set = Resolver(Load(ResolverFixtureScenarios.SourcePolicyFixture)).GetCandidates(C, [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", NuGetOrg)], Eligible(set));
        Assert.Null(set.Exhaustion);
        Assert.False(set.IsComplete);
    }

    [Fact]
    public void Unknown_in_priority_feed_is_addressed_to_that_feed()
    {
        var set = Resolver(Load(ResolverFixtureScenarios.SourcePolicyFixture)).GetCandidates(C, [Range("*")], RangeUsage.Root);

        var gap = Assert.Single(set.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, Internal, "1.0.0"), (gap.Kind, gap.Diagnostic.Source!.Name, gap.Diagnostic.Version!.Version.ToString()));
        Assert.True(gap.BlocksProof);
    }

    [Fact]
    public void Unknown_in_priority_feed_is_incompleteness_even_with_equal_metadata()
    {
        // Restore по порядку NuGet.Config взял бы internal, окажись версия доступной, — равенство метаданных ничего не меняет.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
                .From(NuGetOrg, b => b.Version("1.0.0")))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", NuGetOrg)], Eligible(set));
        Assert.Equal([IncompletenessKind.AvailabilityUnknown], set.Incompleteness.Select(static item => item.Kind).ToArray());
    }

    [Fact]
    public void Missing_metadata_in_priority_feed_falls_through_to_the_next_and_is_incompleteness()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.Missing(MetadataUnavailableReason.NotCollected)))
                .From(NuGetOrg, b => b.Version("1.0.0")))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", NuGetOrg)], Eligible(set));
        var gap = Assert.Single(set.Incompleteness);
        Assert.Equal((IncompletenessKind.VersionMetadataMissing, Internal), (gap.Kind, gap.Diagnostic.Source!.Name));
    }

    [Fact]
    public void Unavailable_in_first_and_missing_in_second_is_incomplete_not_a_proven_absence()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.Unavailable()))
                .From(NuGetOrg, b => b.Version("1.0.0", static v => v.Missing(MetadataUnavailableReason.NotCollected))))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal(CandidateExhaustionKind.IncompleteMetadata, set.Exhaustion!.Kind);
        Assert.Equal(DiagnosticCode.MetadataMissing, set.Exhaustion.Diagnostic.Code);
        Assert.False(set.IsComplete);
    }

    // ---- Без приоритета (Unordered): одинаковые метаданные — источник по имени; разные — конфликт ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unordered_with_equal_metadata_selects_by_name_without_conflict_independent_of_declaration_order(bool internalFirst)
    {
        var set = Resolver(SourcePolicy(SourcePriorityPolicy.Unordered, internalFirst)).GetCandidates(D, [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", Internal)], Eligible(set));
        Assert.Null(set.Exhaustion);
        Assert.Empty(set.Exclusions);
        Assert.True(set.IsComplete);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unordered_with_different_metadata_reports_SourceConflict(bool internalFirst)
    {
        var set = Resolver(SourcePolicy(SourcePriorityPolicy.Unordered, internalFirst)).GetCandidates(A, [Range("*")], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal(CandidateExhaustionKind.SourceConflict, set.Exhaustion!.Kind);
        Assert.Equal(DiagnosticCode.SourceConflict, set.Exhaustion.Diagnostic.Code);
    }

    [Fact]
    public void Unordered_source_conflict_names_both_feeds_and_is_a_proven_not_unconfirmed_empty_domain()
    {
        var set = Resolver(SourcePolicy(SourcePriorityPolicy.Unordered)).GetCandidates(A, [Range("*")], RangeUsage.Root);

        var exclusion = Assert.Single(set.Exclusions);
        Assert.Equal(DiagnosticCode.SourceConflict, exclusion.Code);
        Assert.Contains(Internal, exclusion.Message, StringComparison.Ordinal);
        Assert.Contains(NuGetOrg, exclusion.Message, StringComparison.Ordinal);
        Assert.Empty(set.Incompleteness);
        Assert.True(set.IsComplete);
        Assert.EndsWith("Разрешение невозможно для net8.0.", set.Exhaustion!.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unordered_same_group_spelled_differently_in_two_feeds_is_not_a_conflict(bool internalFirst)
    {
        // «net8.0» и «.NETCoreApp,Version=v8.0» — одна платформа; исходное имя TFM группы не считается.
        var set = Resolver(SourcePolicy(SourcePriorityPolicy.Unordered, internalFirst)).GetCandidates(E, [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", Internal)], Eligible(set));
        Assert.Empty(set.Exclusions);
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void Unordered_different_assets_are_a_conflict_like_different_groups()
    {
        var snapshot = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered)
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.Lib("net8.0")))
                .From(NuGetOrg, b => b.Version("1.0.0", static v => v.Lib("net6.0"))))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal((CandidateExhaustionKind.SourceConflict, 0), (set.Exhaustion!.Kind, set.Eligible.Count));
    }

    [Fact]
    public void Unordered_unavailable_record_with_equal_metadata_does_not_block_the_available_one()
    {
        // Подтверждённо недоступная запись одного feed не мешает взять ту же версию из другого feed с теми же метаданными.
        var snapshot = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered)
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.Unavailable()))
                .From(NuGetOrg, b => b.Version("1.0.0")))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", NuGetOrg)], Eligible(set));
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void Unordered_unknown_record_with_equal_metadata_is_not_reported()
    {
        var snapshot = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered)
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
                .From(NuGetOrg, b => b.Version("1.0.0")))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", NuGetOrg)], Eligible(set));
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void Unordered_unknown_record_with_other_metadata_is_incompleteness()
    {
        // Неизвестная запись с другими метаданными могла бы изменить граф — неполнота.
        var snapshot = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered)
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked).DependsOn("Z", "[2.0.0,)")))
                .From(NuGetOrg, b => b.Version("1.0.0")))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", NuGetOrg)], Eligible(set));
        Assert.Equal([IncompletenessKind.AvailabilityUnknown], set.Incompleteness.Select(static item => item.Kind).ToArray());
    }

    [Fact]
    public void Non_blocking_SourceConflict_is_a_warning_in_a_converged_result()
    {
        // R → A ≥ 1.0.0; A 1.0.0 в двух feeds с разными метаданными, A 2.0.0 — одинаковая: выбирается 2.0.0,
        // конфликт версии 1.0.0 не блокирует результат и остаётся предупреждением.
        var snapshot = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered)
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p
                .From(Internal, b => b.Version("1.0.0", static v => v.DependsOn("X", "[1.0.0,)")).Version("2.0.0"))
                .From(NuGetOrg, b => b.Version("1.0.0", static v => v.DependsOn("X", "[2.0.0,)")).Version("2.0.0")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
        var conflict = Assert.Single(result.Exclusions, static exclusion => exclusion.Code == DiagnosticCode.SourceConflict);
        Assert.Equal((DiagnosticSeverity.Warning, "1.0.0"), (conflict.Severity, conflict.Version!.Version.ToString()));
    }

    // ---- Конфликт источников на фиксированной версии (root, pin): нарушение, а не предупреждение ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unordered_source_conflict_on_a_root_is_a_violation_independent_of_declaration_order(bool internalFirst)
    {
        // PackageA 1.0.0 — root. Без политики приоритета источник версии не выбирается, а от него зависят рёбра графа
        // (internal → X ≥ 1.0.0, nuget.org → X ≥ 2.0.0): узел не строится, конфликт — ошибка. Раньше граф строился по
        // первому попавшемуся источнику, то есть зависел от порядка объявления, и нарушение не выставлялось вовсе.
        var result = Resolve(SourcePolicy(SourcePriorityPolicy.Unordered, internalFirst), TestRequirements.Roots(("PackageA", "*")).Build(), Fixed.Roots(("PackageA", "1.0.0")));

        Assert.Empty(Ids(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.FixedVersionUnresolved, "PackageA"), (violation.Kind, violation.Package!.Value));
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.SourceConflict), (violation.Diagnostic!.Severity, violation.Diagnostic.Code));
        Assert.Contains(Internal, violation.Message, StringComparison.Ordinal);
        Assert.Contains(NuGetOrg, violation.Message, StringComparison.Ordinal);
        Assert.EndsWith("Разрешение невозможно для net8.0.", violation.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unordered_source_conflict_on_a_pin_is_a_violation_independent_of_declaration_order(bool internalFirst)
    {
        var snapshot = ResolverFixtureScenarios.SourcePolicy(SourcePriorityPolicy.Unordered, internalFirst)
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("PackageA", "1.0.0")));

        Assert.Equal(["R"], Ids(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.FixedVersionUnresolved, "PackageA", DiagnosticCode.SourceConflict), (violation.Kind, violation.Package!.Value, violation.Diagnostic!.Code));
    }

    [Fact]
    public void Unordered_source_conflict_on_a_root_is_proven_regardless_of_other_packages_incompleteness()
    {
        // Конфликт источников фиксированной версии — факт о самой версии: итог остаётся «Разрешение невозможно» и при
        // блокирующей неполноте других пакетов, а конфликт другого пакета — неподтверждённым.
        var snapshot = ResolverFixtureScenarios.SourcePolicy(SourcePriorityPolicy.Unordered)
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("U", "[1.0.0,)")))
            .Package("U", p => p
                .From(Internal, static b => b.Versions())
                .From(NuGetOrg, b => b.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0")))
            .Build();

        var result = Resolve(
            snapshot,
            TestRequirements.Roots(("PackageA", "*"), ("R", "*")).Constraints(("U", "(,2.0.0)")).Build(),
            Fixed.Roots(("PackageA", "1.0.0"), ("R", "1.0.0")));

        var conflict = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.FixedVersionUnresolved);
        Assert.Equal((DiagnosticCode.SourceConflict, "PackageA"), (conflict.Diagnostic!.Code, conflict.Package!.Value));
        Assert.EndsWith("Разрешение невозможно для net8.0.", conflict.Diagnostic.Message, StringComparison.Ordinal);
        var constraint = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.ConstraintViolated);
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", constraint.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Equal("U", Assert.Single(result.Incompleteness).Diagnostic.Package!.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unordered_same_group_of_an_unknown_platform_spelled_differently_in_two_feeds_is_a_conflict(bool internalFirst)
    {
        // Исключение из «исходное имя TFM группы игнорируется»: обе платформы NuGet.Frameworks не знает, и без
        // сравнения имён две разные группы («someunknownplatform1» и «someunknownplatform2») считались бы одной.
        SnapshotBuilder builder = new SnapshotBuilder("net8.0", SourcePriorityPolicy.Unordered);
        if (internalFirst)
        {
            builder.Source(Internal).Source(NuGetOrg);
        }
        else
        {
            builder.Source(NuGetOrg).Source(Internal);
        }

        var set = Resolver(builder
            .Package("P", p => p
                .From(Internal, b => b.Version("1.0.0", v => v.Group("someunknownplatform1").DependsOn("Z", "[1.0.0,)")))
                .From(NuGetOrg, b => b.Version("1.0.0", v => v.Group("someunknownplatform2").DependsOn("Z", "[1.0.0,)"))))
            .Package("Z", p => p.Version("1.0.0"))
            .Build()).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal((CandidateExhaustionKind.SourceConflict, DiagnosticCode.SourceConflict), (set.Exhaustion!.Kind, set.Exhaustion.Diagnostic.Code));
    }

    // ---- Та же фикстура, прочитанная из текста без приоритета: порядок объявления источников не важен ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fixture_text_under_Unordered_matches_the_builder_in_both_declaration_orders(bool internalFirst)
    {
        // Те же данные, прочитанные LoadText-ом из текста фикстуры, равны билдеру: меняется только политика и порядок источников.
        var fromText = RepositoryFixtures.LoadText(UnorderedText(internalFirst), ResolverFixtureScenarios.SourcePolicyFixture);
        var fromBuilder = ResolverFixtureScenarios.SourcePolicy(SourcePriorityPolicy.Unordered, internalFirst).BuildRepository();

        Assert.Equal(fromBuilder, fromText);
    }

    [Fact]
    public void Fixture_text_under_ExplicitPriority_reads_back_as_the_file()
    {
        var repository = RepositoryFixtures.Load(ResolverFixtureScenarios.SourcePolicyFixture);

        Assert.Equal(SourcePriorityPolicy.ExplicitPriority, repository.SourcePriority);
        Assert.Equal([Internal, NuGetOrg], repository.Snapshot.Sources.Select(static source => source.Name).ToArray());
    }

    // ---- Source mapping ограничивает feeds, которые спрашиваются ----

    [Fact]
    public void Source_mapping_limits_the_feeds_that_are_asked()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(Internal)
            .Source(NuGetOrg)
            .Package("P", p => p.From(Internal, static b => b.Versions("1.0.0")).AllowedSources(Internal))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("P"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", Internal)], Eligible(set));
        Assert.DoesNotContain(snapshot.Calls.Calls, static call => call.Method == SnapshotCallKind.GetVersionIndex && call.Source!.Name == NuGetOrg);
    }

    // ---- Помощники ----

    private static InMemorySnapshot Load(string fileName) => RepositoryFixtures.Load(fileName).Snapshot;

    private static InMemorySnapshot SourcePolicy(SourcePriorityPolicy priority, bool internalFirst = true) =>
        ResolverFixtureScenarios.SourcePolicy(priority, internalFirst).Build();

    /// <summary>Текст фикстуры с политикой без приоритета и — по флагу — источниками в обратном порядке объявления.</summary>
    private static string UnorderedText(bool internalFirst)
    {
        var root = JsonNode.Parse(File.ReadAllText(RepositoryFixtures.PathOf(ResolverFixtureScenarios.SourcePolicyFixture)))!;
        root["sourcePriority"] = "Unordered";
        if (!internalFirst)
        {
            var sources = (JsonArray)root["sources"]!;
            var first = sources[0]!.DeepClone();
            sources[0] = sources[1]!.DeepClone();
            sources[1] = first;
        }

        return root.ToJsonString();
    }

    private static (string Version, string Source)[] Eligible(CandidateSet set) =>
        [.. set.Eligible.Select(static identity => (identity.Version.ToString(), identity.Source.Name))];
}
