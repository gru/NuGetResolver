using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Диагностика конфликта (задача 2, п. 7; ТЗ §12 «Пример диагностики конфликта»): участвующие диапазоны с источником
/// каждого, вывод об отсутствии пересечения (или иная доказанная причина), для какого root и TFM. Математически
/// минимальное конфликтное ядро не обещается.
/// </summary>
/// <remarks>
/// Пример в ТЗ помечен как условный: проверяется его структура — по строке на каждое участвующее ограничение
/// «ID диапазон — источник», где источник — <c>requirements.json (packages|constraints)</c> либо
/// «зависимость Parent версия (feed)»; строка вывода; затронутые roots; итог для целевого TFM. Диапазоны печатаются
/// канонической записью <see cref="PackageVersionRange.ToString"/> (план L).
/// </remarks>
public sealed class ConflictDiagnosticsTests
{
    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    private const string DivergentFixture = "t14-divergent-cycle.json";

    // ---- Пример §12: два диапазона зависимостей без пересечения ----

    [Fact]
    public void Spec_example_conflict_leaves_the_package_unresolved_and_the_roots_in_place()
    {
        var result = ResolveSpecExample();

        // C не разрешён — узла нет; оба root остаются в графе закреплёнными своими версиями.
        Assert.Equal([("PackageB", "4.0.0"), ("PackageD", "1.0.0")], Assignments(result));
        Assert.Equal([("4.0.0", FixedVersionKind.Root)], Fixations(result, "PackageB"));
        Assert.Equal([("1.0.0", FixedVersionKind.Root)], Fixations(result, "PackageD"));
        Assert.Equal([], Fixations(result, "PackageC"));
    }

    [Fact]
    public void Spec_example_diagnostic_is_a_single_error_naming_the_package_and_the_framework()
    {
        var result = ResolveSpecExample();

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.NoIntersectingVersions, "PackageC", "net8.0"), (diagnostic.Severity, diagnostic.Code, diagnostic.Package!.Value, diagnostic.TargetFramework!.GetShortFolderName()));
    }

    [Fact]
    public void Spec_example_diagnostic_carries_every_range_with_its_source()
    {
        var result = ResolveSpecExample();
        var snapshot = result.Graph!.Packages.Select(package => package.Identity.Source).Distinct().Single();

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(
            [
                new VersionConstraint(Id("PackageC"), Range("[2.0.0,2.5.0)"), new ConstraintSource.FromDependency(new SourcedPackageIdentity(snapshot, Id("PackageB"), Version("4.0.0")))),
                new VersionConstraint(Id("PackageC"), Range("[3.0.0,)"), new ConstraintSource.FromDependency(new SourcedPackageIdentity(snapshot, Id("PackageD"), Version("1.0.0")))),
            ],
            diagnostic.Constraints);
    }

    [Fact]
    public void Spec_example_message_follows_the_section_12_structure()
    {
        var result = ResolveSpecExample();

        Assert.Equal(
            [
                "PackageC [2.0.0, 2.5.0) — зависимость PackageB 4.0.0 (nuget.org)",
                "PackageC [3.0.0, ) — зависимость PackageD 1.0.0 (nuget.org)",
                "Пересечение диапазонов пусто; PackageB зафиксирован как root на версии 4.0.0; PackageD зафиксирован как root на версии 1.0.0.",
                "Затронутые roots: PackageB, PackageD.",
                "Разрешение невозможно для net8.0.",
            ],
            Assert.Single(result.Diagnostics).Message.Split('\n'));
    }

    [Fact]
    public void Spec_example_violation_shares_the_diagnostic_of_the_result()
    {
        var result = ResolveSpecExample();

        var violation = Assert.Single(result.Violations);
        Assert.Equal((GraphRule.OneVersionPerReachablePackage, ViolationKind.DependencyTargetMissing, "PackageC"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Equals(violation.Diagnostic));
    }

    [Fact]
    public void Spec_example_diagnostic_names_the_run_target_framework_in_canonical_form()
    {
        // Итог называет целевой TFM запуска каноническим коротким именем.
        var snapshot = SpecExampleRepository("net6.0").Build();

        var result = Resolver(snapshot, targetFramework: "net6.0").Resolve(TestRequirements.Roots(("PackageB", "*"), ("PackageD", "*")).Build(targetFramework: "net6.0"), Fixed.Roots(("PackageB", "4.0.0"), ("PackageD", "1.0.0")));

        Assert.EndsWith("Разрешение невозможно для net6.0.", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    // ---- Форма T06, часть проверки (ТЗ §6.3): C естественно 2.0.0, требуется C ≥ 2.10.0 — нарушение с источником ----
    // Полный T06 («дополнительный pin C = 2.10.0») — задача поиска pins (задача 3); здесь закреплена только диагностика
    // нарушенного constraint для естественного графа, поэтому ID сценария в имени теста не заявляется.

    [Fact]
    public void Spec_6_3_Constraint_violation_keeps_the_natural_version_and_reports_the_violated_constraint()
    {
        var result = ResolveSpec63();

        Assert.Equal([("PackageB", "4.0.0"), ("PackageC", "2.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations, static violation => violation.Rule == GraphRule.ActiveConstraintsSatisfied);
        Assert.Equal((ViolationKind.ConstraintViolated, "PackageC"), (violation.Kind, violation.Package!.Value));
    }

    [Fact]
    public void Spec_6_3_Constraint_violation_diagnostic_lists_the_ranges_then_the_verdict_with_the_fixed_parent()
    {
        var result = ResolveSpec63();

        var diagnostic = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.ConstraintViolated).Diagnostic!;
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.NoCandidateInRange), (diagnostic.Severity, diagnostic.Code));
        Assert.Equal(
            [
                "PackageC [2.10.0, ) — requirements.json (constraints)",
                "PackageC [2.0.0, 2.5.0) — зависимость PackageB 4.0.0 (nuget.org)",
                "Версия PackageC 2.0.0 не удовлетворяет: PackageC [2.10.0, ) — requirements.json (constraints); PackageB зафиксирован как root на версии 4.0.0.",
                "Затронутые roots: PackageB.",
                "Разрешение невозможно для net8.0.",
            ],
            diagnostic.Message.Split('\n'));
    }

    [Fact]
    public void Spec_6_3_Constraint_violation_carries_the_user_range_and_the_edge_as_constraints()
    {
        var result = ResolveSpec63();

        var diagnostic = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.ConstraintViolated).Diagnostic!;
        Assert.Equal(
            [
                new VersionConstraint(Id("PackageC"), Range("[2.10.0,)"), new ConstraintSource.FromRequirements(RequirementsSection.Constraints)),
                new VersionConstraint(Id("PackageC"), Range("[2.0.0,2.5.0)"), new ConstraintSource.FromDependency(new SourcedPackageIdentity(diagnostic.Source!, Id("PackageB"), Version("4.0.0")))),
            ],
            diagnostic.Constraints);
    }

    // ---- Другие доказанные причины пустого домена: версий нет в диапазоне, все недоступны, пакета нет ----

    [Theory]
    [InlineData("[5.0.0,)", "PackageC: 2.0.0", "в источниках нет версий в этом диапазоне", DiagnosticCode.NoCandidateInRange)]
    [InlineData("[1.0.0,)", "PackageC: 1.0.0 Unavailable 404", "все версии (1) подтверждённо недоступны", DiagnosticCode.VersionUnavailable)]
    public void Exhausted_domain_diagnostic_names_the_range_the_reason_and_the_verdict(string range, string package, string reason, DiagnosticCode code)
    {
        var result = Resolve(
            Repository(range, package).Build(),
            TestRequirements.Roots(("PackageB", "*")).Build(),
            Fixed.Roots(("PackageB", "1.0.0")));

        var diagnostic = Assert.Single(result.Violations).Diagnostic!;
        Assert.Equal((DiagnosticSeverity.Error, code), (diagnostic.Severity, diagnostic.Code));
        Assert.Equal(
            [
                $"PackageC {Range(range)} — зависимость PackageB 1.0.0 (nuget.org)",
                $"В диапазоне {Range(range)} нет подходящей версии: {reason}; PackageB зафиксирован как root на версии 1.0.0.",
                "Затронутые roots: PackageB.",
                "Разрешение невозможно для net8.0.",
            ],
            diagnostic.Message.Split('\n'));
    }

    [Fact]
    public void Missing_package_diagnostic_says_it_is_in_no_allowed_source()
    {
        var result = Resolve(
            Repository("[1.0.0,)", "PackageC: ").Build(),
            TestRequirements.Roots(("PackageB", "*")).Build(),
            Fixed.Roots(("PackageB", "1.0.0")));

        var diagnostic = Assert.Single(result.Violations).Diagnostic!;
        Assert.Equal(DiagnosticCode.NoCandidateInRange, diagnostic.Code);
        Assert.Equal(
            [
                "PackageC [1.0.0, ) — зависимость PackageB 1.0.0 (nuget.org)",
                "Пакета PackageC нет ни в одном разрешённом источнике; PackageB зафиксирован как root на версии 1.0.0.",
                "Затронутые roots: PackageB.",
                "Разрешение невозможно для net8.0.",
            ],
            diagnostic.Message.Split('\n'));
    }

    // ---- Неполнота: «не подтверждено», а не «невозможно» (ТЗ §9.5, §12) ----

    [Theory]
    [InlineData("Unavailable 404", "Разрешение невозможно для net8.0.")]
    [InlineData("Unknown NotChecked", "Разрешение не подтверждено из-за неполноты метаданных для net8.0.")]
    [InlineData("Missing NotCollected", "Разрешение не подтверждено из-за неполноты метаданных для net8.0.")]
    public void Closing_line_separates_a_proven_conflict_from_blocking_incompleteness(string state, string closingLine)
    {
        var result = Resolve(
            Repository("[1.0.0,)", $"PackageC: 1.0.0 {state}").Build(),
            TestRequirements.Roots(("PackageB", "*")).Build(),
            Fixed.Roots(("PackageB", "1.0.0")));

        var diagnostic = Assert.Single(result.Violations).Diagnostic!;
        Assert.Equal(closingLine, diagnostic.Message.Split('\n')[^1]);
        Assert.NotEqual(closingLine.StartsWith("Разрешение невозможно", StringComparison.Ordinal), diagnostic.Code is DiagnosticCode.AvailabilityUnknown or DiagnosticCode.MetadataMissing);
    }

    [Fact]
    public void Blocking_incompleteness_is_an_error_and_blocks_the_proof()
    {
        var result = Resolve(
            Repository("[1.0.0,)", "PackageC: 1.0.0 Unknown NotChecked").Build(),
            TestRequirements.Roots(("PackageB", "*")).Build(),
            Fixed.Roots(("PackageB", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.AvailabilityUnknown), (violation.Diagnostic!.Severity, violation.Diagnostic.Code));
        var gap = Assert.Single(result.Incompleteness);
        Assert.True(gap.BlocksProof);
    }

    [Fact]
    public void NoFixedPoint_diagnostic_names_the_cycle_and_the_repeated_state()
    {
        var result = Resolve(
            Load(DivergentFixture),
            TestRequirements.Roots(("PackageX", "*")).Build(),
            Fixed.Roots(("PackageX", "1.0.0")));

        Assert.IsType<ResolutionOutcome.NoFixedPoint>(result.Outcome);
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(DiagnosticCode.DependencyCycle, diagnostic.Code);
        Assert.Contains("PackageA → PackageB → PackageA", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Повторяющиеся состояния:", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Затронутые roots: PackageX.", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Разрешение невозможно для net8.0.", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Inconclusive_cycle_diagnostic_is_not_confirmed_rather_than_impossible()
    {
        var result = Resolve(
            NaturalResolutionScenarios.EscapeCycle(static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Build(),
            TestRequirements.Roots(("X", "*")).Build(),
            Fixed.Roots(("X", "1.0.0")));

        Assert.IsType<ResolutionOutcome.Inconclusive>(result.Outcome);
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Разрешение невозможно", diagnostic.Message, StringComparison.Ordinal);
    }

    // ---- Источник каждого диапазона: feed родителя и вид фиксации ----

    [Fact]
    public void Dependency_range_names_the_feed_its_parent_version_was_taken_from()
    {
        // Явный приоритет: B берётся из internal, D — из nuget.org; конфликт C называет оба feed.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source("internal")
            .Source(NuGetOrg)
            .Package("PackageB", p => p.From("internal", b => b.Version("4.0.0", v => v.DependsOn("PackageC", "[2.0.0,2.5.0)"))))
            .Package("PackageD", p => p.From(NuGetOrg, b => b.Version("1.0.0", v => v.DependsOn("PackageC", "[3.0.0,)"))))
            .Package("PackageC", p => p.From(NuGetOrg, b => b.Versions("2.0.0", "3.0.0")))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("PackageB", "*"), ("PackageD", "*")).Build(), Fixed.Roots(("PackageB", "4.0.0"), ("PackageD", "1.0.0")));

        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(
            [
                "PackageC [2.0.0, 2.5.0) — зависимость PackageB 4.0.0 (internal)",
                "PackageC [3.0.0, ) — зависимость PackageD 1.0.0 (nuget.org)",
            ],
            diagnostic.Message.Split('\n').Take(2).ToArray());
    }

    [Fact]
    public void Pin_fixation_is_named_as_a_pin_next_to_the_root_fixation()
    {
        // R → C [2.0.0,2.5.0) и R → X ≥ 1.0.0; X 2.0.0 (pin) → C [3.0.0,): конфликт между ребром от root и ребром от pin.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,2.5.0)").DependsOn("X", "[1.0.0,)")))
            .Package("X", p => p.Versions("1.0.0", "2.0.0").Version("2.0.0", v => v.DependsOn("C", "[3.0.0,)")))
            .Package("C", p => p.Version("2.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("X", "2.0.0")));

        Assert.Equal(
            [
                "C [2.0.0, 2.5.0) — зависимость R 1.0.0 (nuget.org)",
                "C [3.0.0, ) — зависимость X 2.0.0 (nuget.org)",
                "Пересечение диапазонов пусто; R зафиксирован как root на версии 1.0.0; X зафиксирован как pin на версии 2.0.0.",
                "Затронутые roots: R.",
                "Разрешение невозможно для net8.0.",
            ],
            Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.DependencyTargetMissing).Diagnostic!.Message.Split('\n'));
    }

    [Fact]
    public void Transitive_conflict_lists_every_root_that_reaches_the_package()
    {
        // Два root ведут к общей зависимости с непересекающимися диапазонами: затронуты оба.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A1", p => p.Version("1.0.0", v => v.DependsOn("M", "[1.0.0,)").DependsOn("Z", "[1.0.0,2.0.0)")))
            .Package("A2", p => p.Version("1.0.0", v => v.DependsOn("M", "[1.0.0,)").DependsOn("Z", "[3.0.0,)")))
            .Package("M", p => p.Version("1.0.0", v => v.DependsOn("Z", "[1.5.0,4.0.0)")))
            .Package("Z", p => p.Versions("1.0.0", "2.0.0", "3.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("A2", "*"), ("A1", "*")).Build(), Fixed.Roots(("A2", "1.0.0"), ("A1", "1.0.0")));

        var diagnostic = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.DependencyTargetMissing).Diagnostic!;
        Assert.Equal(
            [
                "Z [1.0.0, 2.0.0) — зависимость A1 1.0.0 (nuget.org)",
                "Z [3.0.0, ) — зависимость A2 1.0.0 (nuget.org)",
                "Z [1.5.0, 4.0.0) — зависимость M 1.0.0 (nuget.org)",
                "Пересечение диапазонов пусто; A1 зафиксирован как root на версии 1.0.0; A2 зафиксирован как root на версии 1.0.0.",
                "Затронутые roots: A1, A2.",
                "Разрешение невозможно для net8.0.",
            ],
            diagnostic.Message.Split('\n'));
    }

    [Fact]
    public void Ranges_are_printed_in_canonical_notation()
    {
        // «1.0» в требованиях читается как «[1.0.0, )», «*» в nuspec — как «(, )», «[1.5.0-Beta,]» — как «[1.5.0-beta, )»
        // (минимум включительно без максимума), release-метки — в нижнем регистре.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0-Beta,)")))
            .Package("C", p => p.Version("2.0.0-Beta", v => v.DependsOn("Z", "*")))
            .Package("Z", p => p.Versions("1.0.0"))
            .Build();

        var result = Resolve(
            snapshot,
            TestRequirements.Roots(("R", "1.0")).Constraints(("Z", "[1.5.0-Beta,]")).Build(prerelease: PrereleasePolicy.Allowed),
            Fixed.Roots(("R", "1.0.0")),
            policy: PrereleasePolicy.Allowed);

        var violation = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.ConstraintViolated);
        Assert.Equal(
            [
                "Z [1.5.0-beta, ) — requirements.json (constraints)",
                "Z (, ) — зависимость C 2.0.0-beta (nuget.org)",
                "Версия Z 1.0.0 не удовлетворяет: Z [1.5.0-beta, ) — requirements.json (constraints).",
                "Затронутые roots: R.",
                "Разрешение невозможно для net8.0.",
            ],
            violation.Diagnostic!.Message.Split('\n'));
        Assert.Equal([("[1.0.0, )", RequirementsSection.Packages)], UserRanges(result, "R"));
    }

    // ---- Источники: транзитивный конфликт при неоднозначном выборе feed ----

    [Fact]
    public void Transitive_source_conflict_names_both_feeds()
    {
        var snapshot = SourceConflictRepository();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("R", "1.0.0")], Assignments(result));
        var conflict = Assert.Single(result.Exclusions, static exclusion => exclusion.Code == DiagnosticCode.SourceConflict);
        Assert.Contains("internal", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("nuget.org", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Transitive_source_conflict_is_a_proven_empty_domain_not_incompleteness()
    {
        var result = Resolve(SourceConflictRepository(), TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyTargetMissing, DiagnosticCode.SourceConflict), (violation.Kind, violation.Diagnostic!.Code));
        Assert.Contains("Разрешение невозможно для net8.0.", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    // ---- Порядок диагностик: серьёзность по убыванию, затем код, пакет, версия, feed, текст ----

    [Fact]
    public void Diagnostics_are_ordered_by_severity_descending_then_code()
    {
        // Error (ConstraintViolated) — впереди трёх Warning об исключениях версий, упорядоченных по коду.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.5.0,)")))
            .Package("B", p => p
                .Version("1.0.0")
                .Version("1.5.0", static v => v.Unavailable())
                .Version("2.0.0-beta")
                .Version("3.0.0", static v => v.Lib("net472"))
                .Version("4.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("R", "*")).Constraints(("B", "[9.0.0,)")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal(
            [(DiagnosticSeverity.Error, DiagnosticCode.NoCandidateInRange), (DiagnosticSeverity.Warning, DiagnosticCode.PrereleaseExcluded), (DiagnosticSeverity.Warning, DiagnosticCode.VersionUnavailable), (DiagnosticSeverity.Warning, DiagnosticCode.FrameworkIncompatible)],
            result.Diagnostics.Select(static diagnostic => (diagnostic.Severity, diagnostic.Code)).ToArray());
    }

    [Fact]
    public void Blocking_incompleteness_is_explained_once_as_a_conflict_and_once_as_the_addressed_fact()
    {
        var result = Resolve(
            Repository("[1.0.0,)", "PackageC: 1.0.0 Unknown NotChecked").Build(),
            TestRequirements.Roots(("PackageB", "*")).Build(),
            Fixed.Roots(("PackageB", "1.0.0")));

        Assert.Equal(
            [(DiagnosticSeverity.Error, DiagnosticCode.AvailabilityUnknown), (DiagnosticSeverity.Warning, DiagnosticCode.AvailabilityUnknown)],
            result.Diagnostics.Select(static diagnostic => (diagnostic.Severity, diagnostic.Code)).ToArray());
        var gap = Assert.Single(result.Incompleteness);
        Assert.Same(result.Diagnostics[1], gap.Diagnostic);
        Assert.Equal(AvailabilityReason.NotChecked, gap.Diagnostic.Availability!.Reason);
    }

    // ---- Непроверенная версия выше выбранной в циклической системе: конфликт не доказан (ТЗ §9.5, §12) ----

    [Fact]
    public void Unverified_higher_version_in_a_cyclic_system_makes_the_conflict_unconfirmed()
    {
        // Естественный выбор даёт A 1.0.0 и неразрешённый B (пересечение диапазонов пусто). Но A 2.0.0 без зависимостей
        // при доступности дала бы другую неподвижную точку — допустимый граф {A 2.0.0, B 2.0.0}; диапазон B 2.0.0 → A ≥ 2.0.0
        // не даёт нижней версии A перекрыть 2.0.0. Unknown — не доказательство отсутствия: итог «не подтверждено», а не «невозможно».
        var result = Resolve(CyclicConflictRepository(static v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure)).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.DependencyTargetMissing && violation.Package!.Value == "B");
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.NoIntersectingVersions), (violation.Diagnostic!.Severity, violation.Diagnostic.Code));
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", violation.Diagnostic.Message, StringComparison.Ordinal);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, "A", "2.0.0"), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));
        Assert.True(gap.BlocksProof);
    }

    [Fact]
    public void Available_higher_version_in_a_cyclic_system_resolves_the_conflict()
    {
        // Контроль к предыдущему: с доступной A 2.0.0 неподвижная точка {A 2.0.0, B 2.0.0} существует и допустима —
        // именно поэтому непроверенная версия не давала объявить конфликт доказанным.
        var result = Resolve(CyclicConflictRepository(static v => v.Available()).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("B", "2.0.0"), ("X", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Proven_unavailable_higher_version_in_a_cyclic_system_leaves_a_proven_conflict()
    {
        // Контроль: подтверждённо недоступная A 2.0.0 исключена — иных неподвижных точек нет, конфликт доказан.
        var result = Resolve(CyclicConflictRepository(static v => v.Unavailable()).Build(), TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.DependencyTargetMissing && violation.Package!.Value == "B");
        Assert.EndsWith("Разрешение невозможно для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    [Fact]
    public void Unverified_higher_version_in_an_acyclic_system_does_not_change_the_conflict()
    {
        // Без ребра B 2.0.0 → A версии выше выбранной результата не меняют: минимум пересечения всегда ниже —
        // «план M»: при Converged о них не сообщается, и конфликт остаётся доказанным.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("B", "[2.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,2.0.0)")).Version("2.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure)))
            .Package("B", p => p.Version("2.0.0"))
            .Build();

        var result = Resolve(snapshot, TestRequirements.Roots(("X", "*")).Build(), Fixed.Roots(("X", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("X", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.DependencyTargetMissing && violation.Package!.Value == "B");
        Assert.EndsWith("Разрешение невозможно для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    // ---- Блокирующая неполнота на пути сошедшейся фазы 1: конфликт не доказан и здесь (ТЗ §9.5, §12) ----

    [Fact]
    public void Unverified_version_below_the_chosen_one_makes_an_acyclic_conflict_unconfirmed()
    {
        // Фаза 1 сходится, потенциальный граф ацикличен: выбор берёт A 2.0.0 (1.0.0 не подтверждена), оно требует
        // C ≥ 2.0.0 — C неразрешён. Но с доступной A 1.0.0 граф был бы допустим ({A 1.0.0, C 1.0.0}): утверждать
        // «Разрешение невозможно» при Incompleteness с BlocksProof = true — ложное доказательство.
        var result = Resolve(AcyclicLowerUnverifiedRepository(static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Build(), TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyTargetMissing, "C"), (violation.Kind, violation.Package!.Value));
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.AvailabilityUnknown, "A", "1.0.0", true), (gap.Kind, gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString(), gap.BlocksProof));
    }

    [Fact]
    public void Available_lower_version_resolves_the_acyclic_conflict()
    {
        // Контроль: с доступной A 1.0.0 выбирается она, ребра A → C ≥ 2.0.0 нет — граф допустим.
        var result = Resolve(AcyclicLowerUnverifiedRepository(static v => v.Available()).Build(), TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("A", "1.0.0"), ("C", "1.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Proven_unavailable_lower_version_leaves_the_acyclic_conflict_proven()
    {
        // Контроль: подтверждённо недоступная A 1.0.0 исключена — иных графов нет, конфликт доказан.
        var result = Resolve(AcyclicLowerUnverifiedRepository(static v => v.Unavailable()).Build(), TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.EndsWith("Разрешение невозможно для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
        Assert.Equal("1.0.0", Assert.Single(result.Exclusions, static exclusion => exclusion.Package!.Value == "A").Version!.Version.ToString());
    }

    [Fact]
    public void Constraint_violation_with_an_incomplete_index_is_unconfirmed()
    {
        // R → C ≥ 1.0.0; в собранном индексе только C 2.0.0, constraint C [1.0.0,2.0.0) нарушен. Индекс неполон: в
        // несобранной части может быть C 1.0.0 — тогда нарушения нет. Фаза 1 принята сразу (без неразрешённых узлов и
        // отклоняемых циклов), но конфликт не доказан.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
                .Package("C", p => p.Version("2.0.0").IndexIncomplete(NuGetOrg, MetadataUnavailableReason.TemporaryFailure))
                .Build(),
            TestRequirements.Roots(("R", "*")).Constraints(("C", "[1.0.0,2.0.0)")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("C", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal(ViolationKind.ConstraintViolated, violation.Kind);
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal((IncompletenessKind.VersionListIncomplete, "C"), (gap.Kind, gap.Diagnostic.Package!.Value));

        // Контроль: полный индекс с C 1.0.0 — нарушения нет.
        var complete = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
                .Package("C", p => p.Versions("1.0.0", "2.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Constraints(("C", "[1.0.0,2.0.0)")).Build(),
            Fixed.Roots(("R", "1.0.0")));
        Assert.Empty(complete.Violations);
    }

    [Fact]
    public void Constraint_violation_caused_by_an_unverified_lower_version_is_unconfirmed()
    {
        // R → A ≥ 1.0.0; A 1.0.0 не подтверждена, поэтому выбрана A 2.0.0, нарушающая constraint A (,2.0.0). С доступной
        // 1.0.0 нарушения не было бы.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
                .Package("A", p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0"))
                .Build(),
            TestRequirements.Roots(("R", "*")).Constraints(("A", "(,2.0.0)")).Build(),
            Fixed.Roots(("R", "1.0.0")));

        Assert.Equal([("A", "2.0.0"), ("R", "1.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations);
        Assert.Equal(ViolationKind.ConstraintViolated, violation.Kind);
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Equal("1.0.0", Assert.Single(result.Incompleteness).Diagnostic.Version!.Version.ToString());
    }

    [Fact]
    public void Absence_of_a_fixed_version_is_proven_regardless_of_other_packages_incompleteness()
    {
        // Исключение из «блокирующая неполнота делает конфликты неподтверждёнными»: версии root/pin нет ни в одном
        // источнике при полных индексах — факт о самой версии, от метаданных других пакетов не зависящий. Конфликт
        // другого пакета при этом остаётся неподтверждённым: его могла бы снять непроверенная C 1.0.0.
        var result = Resolve(
            new SnapshotBuilder("net8.0")
                .Package("Q", p => p.Version("1.0.0"))
                .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
                .Package("C", p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0"))
                .Build(),
            TestRequirements.Roots(("Q", "*"), ("R", "*")).Constraints(("C", "(,2.0.0)")).Build(),
            Fixed.Roots(("Q", "9.0.0"), ("R", "1.0.0")));

        var absent = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.FixedVersionUnresolved);
        Assert.Equal(("Q", DiagnosticCode.NoCandidateInRange), (absent.Package!.Value, absent.Diagnostic!.Code));
        Assert.EndsWith("Разрешение невозможно для net8.0.", absent.Diagnostic.Message, StringComparison.Ordinal);
        var constraint = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.ConstraintViolated);
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", constraint.Diagnostic!.Message, StringComparison.Ordinal);
        var gap = Assert.Single(result.Incompleteness);
        Assert.Equal(("C", "1.0.0"), (gap.Diagnostic.Package!.Value, gap.Diagnostic.Version!.Version.ToString()));
    }

    // ---- Помощники ----

    /// <summary>B 4.0.0 → C [2.0.0,2.5.0); D 1.0.0 → C [3.0.0,); C: 2.0.0, 3.0.0 — пример §12.</summary>
    private static SnapshotBuilder SpecExampleRepository(string framework = "net8.0") =>
        new SnapshotBuilder(framework)
            .Package("PackageB", p => p.Version("4.0.0", v => v.DependsOn("PackageC", "[2.0.0,2.5.0)")))
            .Package("PackageD", p => p.Version("1.0.0", v => v.DependsOn("PackageC", "[3.0.0,)")))
            .Package("PackageC", p => p.Versions("2.0.0", "3.0.0"));

    private static ResolutionResult ResolveSpecExample() =>
        Resolve(
            SpecExampleRepository().Build(),
            TestRequirements.Roots(("PackageB", "*"), ("PackageD", "*")).Build(),
            Fixed.Roots(("PackageB", "4.0.0"), ("PackageD", "1.0.0")));

    /// <summary>
    /// X → A ≥ 1.0.0, B ≥ 2.0.0; A 1.0.0 → B [1.0.0,2.0.0); A 2.0.0 без зависимостей; B 2.0.0 → A ≥ 2.0.0. Естественный
    /// выбор: A 1.0.0, B неразрешён; вторая неподвижная точка {A 2.0.0, B 2.0.0} существует при доступной A 2.0.0.
    /// </summary>
    private static SnapshotBuilder CyclicConflictRepository(Action<VersionBuilder> a2) =>
        new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("B", "[2.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,2.0.0)")).Version("2.0.0", a2))
            .Package("B", p => p.Version("2.0.0", v => v.DependsOn("A", "[2.0.0,)")));

    /// <summary>
    /// R → A ≥ 1.0.0, C ≥ 1.0.0; A 1.0.0 (доступность задаёт тест), A 2.0.0 → C ≥ 2.0.0; C: 1.0.0. С доступной A 1.0.0
    /// естественный граф {A 1.0.0, C 1.0.0} допустим; без неё — A 2.0.0 и неразрешённый C.
    /// </summary>
    private static SnapshotBuilder AcyclicLowerUnverifiedRepository(Action<VersionBuilder> a1) =>
        new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", a1).Version("2.0.0", v => v.DependsOn("C", "[2.0.0,)")))
            .Package("C", p => p.Version("1.0.0"));

    private static ResolutionResult ResolveSpec63() =>
        Resolve(
            new SnapshotBuilder("net8.0")
                .Package("PackageB", p => p.Version("4.0.0", v => v.DependsOn("PackageC", "[2.0.0,2.5.0)")))
                .Package("PackageC", p => p.Versions("2.0.0", "2.10.0"))
                .Build(),
            TestRequirements.Roots(("PackageB", "*")).Constraints(("PackageC", "[2.10.0,)")).Build(),
            Fixed.Roots(("PackageB", "4.0.0")));

    /// <summary>B 1.0.0 → C <paramref name="range"/>; C — как задано строкой вида «PackageC: 1.0.0 Unavailable 404».</summary>
    private static SnapshotBuilder Repository(string range, string package)
    {
        var builder = new SnapshotBuilder("net8.0").Package("PackageB", p => p.Version("1.0.0", v => v.DependsOn("PackageC", range)));
        var descriptor = package.Split(": ", 2)[1].Trim();
        if (descriptor.Length == 0)
        {
            return builder.Package("PackageC", p => p.From(NuGetOrg, static block => block.Versions()));
        }

        var parts = descriptor.Split(' ');
        return builder.Package("PackageC", p => p.Version(parts[0], v =>
        {
            switch (parts.ElementAtOrDefault(1))
            {
                case "Unavailable":
                    v.Unavailable(parts.ElementAtOrDefault(2) == "404" ? 404 : 403);
                    break;
                case "Unknown":
                    v.AvailabilityUnknown(AvailabilityReason.NotChecked);
                    break;
                case "Missing":
                    v.Missing(MetadataUnavailableReason.NotCollected);
                    break;
            }
        }));
    }

    /// <summary>R 1.0.0 → PackageA ≥ 1.0.0 поверх фикстуры политики источников без приоритета: A 1.0.0 в двух feeds
    /// с разными метаданными.</summary>
    private static InMemorySnapshot SourceConflictRepository() =>
        ResolverFixtureScenarios.SourcePolicy(SourcePriorityPolicy.Unordered)
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("PackageA", "[1.0.0,)")))
            .Build();

    private static InMemorySnapshot Load(string fileName) => RepositoryFixtures.Load(fileName).Snapshot;

    private static ResolutionResult Resolve(
        InMemorySnapshot snapshot,
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> roots,
        IReadOnlyDictionary<PackageId, PackageVersion>? pins = null,
        PrereleasePolicy policy = PrereleasePolicy.Disallowed) =>
        ResolutionTestHelpers.Resolver(snapshot, policy).Resolve(requirements, roots, pins);
}
