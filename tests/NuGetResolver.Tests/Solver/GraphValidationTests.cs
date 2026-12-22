using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Проверка графа по жёстким ограничениям (задача 2, п. 6; ТЗ §6.1 п. 1–7): каждое правило нарушается напрямую —
/// на явно заданном недопустимом графе (правила 1–5) и через естественное разрешение там, где дефект вне графа
/// (непредставимая фиксированная версия). Нарушение обнаруживается и называет источник.
/// </summary>
/// <remarks>
/// <para>«Модель намеренно строгая: если обычный NuGet допускает восстановление с конфликтом версий, это не означает,
/// что такой граф допустим» (ТЗ §6.1) — поэтому конфликт входящих диапазонов не «разрешается» молча: никакого
/// Direct Dependency Wins, нарушение остаётся на месте (правило 7).</para>
/// <para>Циклы: стандартный restore принимает цикл только при не менее чем двух прямых ссылках или центрально
/// закреплённых версиях среди членов и отклоняет остальные NU1108; петлю — никогда. Каждый простой цикл оценивается
/// сам по себе: петля или вложенный цикл без двух закреплённых членов нарушает допустимость и внутри «принятой»
/// компоненты. Это решение автора, сверенное с пробами restore (план, D14), и оставляет поиску задачи 3 законное
/// средство — pin второго члена цикла.</para>
/// </remarks>
public sealed class GraphValidationTests
{
    private const string NuGetOrg = FixtureDefaults.NuGetOrg;

    // ---- Правило 1: одна выбранная версия каждого достижимого ID; у каждого ребра, root и pin есть узел имен с заданной версией ----

    [Fact]
    public void Rule1_two_nodes_with_one_id_are_a_duplicate_package_version()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "C", "1.0.0"), Node(snapshot, "D", "1.5.0"), Node(snapshot, "D", "1.5.0")]);

        var violation = Assert.Single(Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))).Violations);

        Assert.Equal((GraphRule.OneVersionPerReachablePackage, ViolationKind.DuplicatePackageVersion, "D"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Contains("1.5.0", violation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule1_same_id_in_different_case_and_version_is_still_a_duplicate()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var graph = new ResolutionGraph([.. DiamondGraph(snapshot).Packages, Node(snapshot, "d", "2.0.0")]);

        var violation = Assert.Single(Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))).Violations, static violation => violation.Kind == ViolationKind.DuplicatePackageVersion);

        Assert.Equal("D", violation.Package!.Value);
        Assert.Contains("1.5.0, 2.0.0", violation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule1_edge_without_a_target_node_is_a_missing_dependency_target_naming_its_parents()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "C", "1.0.0")]);

        var violation = Assert.Single(Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))).Violations);

        Assert.Equal((GraphRule.OneVersionPerReachablePackage, ViolationKind.DependencyTargetMissing, "D"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Equal(
            [
                new VersionConstraint(Id("D"), Range("[1.0.0,2.0.0)"), FromDependency(snapshot, "B", "1.0.0")),
                new VersionConstraint(Id("D"), Range("[1.5.0,)"), FromDependency(snapshot, "C", "1.0.0")),
            ],
            violation.Constraints);
        Assert.Contains("B, C", violation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule1_root_without_a_node_is_missing()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var graph = new ResolutionGraph([Node(snapshot, "B", "1.0.0")]);

        var validation = Validate(snapshot, graph, TestRequirements.Roots(("A", "*")).Constraints(("D", "[1.0.0,)")).Build(), Fixed.Roots(("A", "1.0.0")));

        var violation = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.RootMissing);
        Assert.Equal(("A", GraphRule.OneVersionPerReachablePackage), (violation.Package!.Value, violation.Rule));
    }

    [Fact]
    public void Rule1_root_node_with_another_version_is_a_fixed_version_mismatch()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "2.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "C", "1.0.0"), Node(snapshot, "D", "1.5.0")]);

        var violation = Assert.Single(Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))).Violations, static violation => violation.Kind == ViolationKind.FixedVersionMismatch);

        Assert.Equal("A", violation.Package!.Value);
        Assert.Contains("1.0.0", violation.Message, StringComparison.Ordinal);
        Assert.Contains("2.0.0", violation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule1_pin_node_with_another_version_is_a_fixed_version_mismatch()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
            .Package("P", p => p.Versions("1.0.0", "2.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "P", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("P", "2.0.0")));

        AssertSingleViolation(validation, GraphRule.OneVersionPerReachablePackage, ViolationKind.FixedVersionMismatch, "P");
    }

    [Fact]
    public void Rule1_fixed_version_absent_from_every_index_is_unresolved_as_NoCandidateInRange()
    {
        var result = Resolve(NaturalResolutionScenarios.Diamond().Build(), RequirementsOf(("A", "*")), Fixed.Roots(("A", "9.9.9")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((GraphRule.OneVersionPerReachablePackage, ViolationKind.FixedVersionUnresolved, "A"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.NoCandidateInRange), (violation.Diagnostic!.Severity, violation.Diagnostic.Code));
        Assert.Contains("Версии A 9.9.9 нет ни в одном разрешённом источнике", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule1_fixed_version_without_metadata_is_unresolved_as_MetadataMissing()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(a: static v => v.Missing()).Build();

        var result = Resolve(snapshot, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal(ViolationKind.FixedVersionUnresolved, violation.Kind);
        Assert.Equal((DiagnosticCode.MetadataMissing, MetadataUnavailableReason.NotCollected, "1.0.0"), (violation.Diagnostic!.Code, violation.Diagnostic.MetadataReason, violation.Diagnostic.Version!.Version.ToString()));
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule1_pin_version_absent_from_every_index_is_unresolved_too()
    {
        var snapshot = NaturalResolutionScenarios.T11().Build();

        var result = Resolve(snapshot, RequirementsOf(("PackageA", "*")), Fixed.Roots(("PackageA", "1.0.0")), Fixed.Pins(("PackageB", "9.9.9")));

        var violation = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.FixedVersionUnresolved);
        Assert.Equal("PackageB", violation.Package!.Value);
    }

    [Theory]
    [InlineData("NotCollected", true, MetadataUnavailableReason.NotCollected, IncompletenessKind.IndexNotCollected, DiagnosticCode.MetadataMissing)]
    [InlineData("NotCollected", false, MetadataUnavailableReason.NotCollected, IncompletenessKind.IndexNotCollected, DiagnosticCode.MetadataMissing)]
    [InlineData("Incomplete", true, MetadataUnavailableReason.TemporaryFailure, IncompletenessKind.VersionListIncomplete, DiagnosticCode.VersionListIncomplete)]
    [InlineData("Unavailable", false, MetadataUnavailableReason.SourceAccessDenied, IncompletenessKind.SourceUnavailable, DiagnosticCode.VersionListIncomplete)]
    public void Rule1_fixed_version_absent_from_every_collected_index_is_unconfirmed_while_a_source_is_incomplete(string gap, bool onRoot, MetadataUnavailableReason reason, IncompletenessKind kind, DiagnosticCode code)
    {
        // A 9.9.9 нет в собранном nuget.org (там только 1.0.0), но источник internal неполон: отсутствие версии не
        // доказано (ТЗ §9.5, §12) — MetadataMissing «не подтверждено», а не NoCandidateInRange «невозможно».
        var builder = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source("internal", state: gap == "Unavailable" ? SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index") : null)
            .Package("A", p =>
            {
                p.Version("1.0.0");
                if (gap == "Incomplete")
                {
                    p.IndexIncomplete("internal", MetadataUnavailableReason.TemporaryFailure);
                }
            });
        if (!onRoot)
        {
            builder.Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")));
        }

        var result = onRoot
            ? Resolve(builder.Build(), RequirementsOf(("A", "*")), Fixed.Roots(("A", "9.9.9")))
            : Resolve(builder.Build(), RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("A", "9.9.9")));

        var violation = Assert.Single(result.Violations, static violation => violation.Kind == ViolationKind.FixedVersionUnresolved);
        Assert.Equal(("A", DiagnosticCode.MetadataMissing, reason, "internal"), (violation.Package!.Value, violation.Diagnostic!.Code, violation.Diagnostic.MetadataReason, violation.Diagnostic.Source!.Name));
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Разрешение невозможно", violation.Diagnostic.Message, StringComparison.Ordinal);

        // Текст и неполнота согласованы: то, что мешает доказать отсутствие версии, адресовано циклу «собрать
        // недостающее» — элемент Incompleteness с видом, причиной, feed, блокирующий доказательство и собираемый.
        // Иначе результат с нарушениями и пустой Incompleteness неотличим от доказанного отказа.
        var item = Assert.Single(result.Incompleteness);
        Assert.Equal((kind, code, "A", "internal", reason), (item.Kind, item.Diagnostic.Code, item.Diagnostic.Package!.Value, item.Diagnostic.Source!.Name, item.Diagnostic.MetadataReason));
        Assert.Null(item.Diagnostic.Version);
        Assert.True(item.BlocksProof);
        Assert.True(item.IsCollectable);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Equals(item.Diagnostic));
    }

    [Fact]
    public void Rule1_unlisted_pin_version_gap_is_listed_in_incompleteness_next_to_other_gaps()
    {
        // Pin A 9.9.9 (internal не собран) и ещё один пакет с неполнотой (C 1.0.0 в приоритетном nuget.org не проверена,
        // берётся из internal): в Incompleteness оба адреса.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source("internal")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0"))
            .Package("C", p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).From("internal", static b => b.Version("1.0.0")))
            .Build();

        var result = Resolve(snapshot, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("A", "9.9.9")));

        Assert.Equal(
            [("A", IncompletenessKind.IndexNotCollected), ("C", IncompletenessKind.AvailabilityUnknown)],
            [.. result.Incompleteness.Select(static item => (item.Diagnostic.Package!.Value, item.Kind)).OrderBy(static item => item.Item1, StringComparer.Ordinal)]);
    }

    [Fact]
    public void Validate_rejects_incomplete_root_versions()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var resolver = Resolver(snapshot);
        var requirements = RequirementsOf(("A", "*"), ("B", "*"));
        var graph = DiamondGraph(snapshot);

        Assert.Throws<ArgumentNullException>(() => resolver.Validate(null!, requirements, Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0"))));
        Assert.Throws<ArgumentNullException>(() => resolver.Validate(graph, null!, Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0"))));
        Assert.Throws<ArgumentNullException>(() => resolver.Validate(graph, requirements, null!));
        Assert.Throws<ArgumentException>(() => resolver.Validate(graph, requirements, Fixed.Roots(("A", "1.0.0"))));
        Assert.Throws<ArgumentException>(() => resolver.Validate(graph, requirements, Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0"), ("C", "1.0.0"))));
    }

    [Fact]
    public void Validate_honours_the_cancellation_token_before_touching_the_snapshot()
    {
        // Ctrl-C должен прерывать и проверку явно заданного графа, как Resolve и GetCandidates.
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var graph = DiamondGraph(snapshot);
        snapshot.Calls.Reset();

        Assert.Throws<OperationCanceledException>(() =>
            Resolver(snapshot).Validate(graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")), null, cancellation.Token));
        Assert.Equal(0, snapshot.Calls.Count);
    }

    [Fact]
    public void Validate_rejects_a_pin_on_a_root_and_requirements_of_another_framework_or_policy()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var resolver = Resolver(snapshot);
        var graph = DiamondGraph(snapshot);

        Assert.Throws<ArgumentException>(() => resolver.Validate(graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("a", "1.0.0"))));
        Assert.Throws<ArgumentException>(() => resolver.Validate(graph, TestRequirements.Roots(("A", "*")).Build(targetFramework: "net6.0"), Fixed.Roots(("A", "1.0.0"))));
        Assert.Throws<ArgumentException>(() => resolver.Validate(graph, TestRequirements.Roots(("A", "*")).Build(prerelease: PrereleasePolicy.Allowed), Fixed.Roots(("A", "1.0.0"))));
    }

    // ---- Правило 2: диапазоны всех roots; prerelease при запрещающей политике не выбирается никогда ----

    [Fact]
    public void Rule2_root_version_outside_the_root_range_is_a_root_range_violation_naming_the_range()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("R", p => p.Versions("1.0.0", "2.0.0")).Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "R", "1.0.0")]), RequirementsOf(("R", "[2.0.0,)")), Fixed.Roots(("R", "1.0.0")));

        var violation = AssertSingleViolation(validation, GraphRule.RootRangesSatisfied, ViolationKind.RootRangeViolated, "R");
        var constraint = Assert.Single(violation.Constraints);
        Assert.Equal(("R", "[2.0.0, )", RequirementsSection.Packages), (constraint.TargetId.Value, constraint.Range.ToString(), ((ConstraintSource.FromRequirements)constraint.Source).Section));
        Assert.Equal(DiagnosticCode.NoCandidateInRange, violation.Diagnostic!.Code);
    }

    [Theory]
    [InlineData("(2.0.0,)", "2.0.0")]
    [InlineData("(,2.0.0)", "2.0.0")]
    [InlineData("[1.0.0,2.0.0)", "2.0.0")]
    [InlineData("[1.0.0]", "2.0.0")]
    public void Rule2_every_range_boundary_applies_to_the_root_version(string range, string version)
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("R", p => p.Versions("1.0.0", "2.0.0")).Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "R", version)]), RequirementsOf(("R", range)), Fixed.Roots(("R", version)));

        Assert.Contains(validation.Violations, static violation => violation.Kind == ViolationKind.RootRangeViolated);
    }

    [Fact]
    public void Rule2_prerelease_version_under_the_disallowing_policy_is_not_allowed()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("R", p => p.Versions("1.0.0", "2.0.0-beta")).Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "R", "2.0.0-beta")]), RequirementsOf(("R", "[1.0.0,)")), Fixed.Roots(("R", "2.0.0-beta")));

        var violation = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.PrereleaseNotAllowed);
        Assert.Equal((GraphRule.RootRangesSatisfied, DiagnosticCode.PrereleaseNotAllowed), (violation.Rule, violation.Diagnostic!.Code));
        Assert.Equal("R", violation.Package!.Value);
    }

    [Fact]
    public void Rule2_prerelease_policy_applies_to_every_node_not_only_to_roots()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[2.0.0-beta,)")))
            .Package("P", p => p.Version("2.0.0-beta"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "P", "2.0.0-beta")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.PrereleaseNotAllowed);
        Assert.Equal("P", violation.Package!.Value);
    }

    [Fact]
    public void Rule2_prerelease_versions_are_allowed_by_the_allowing_policy()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[2.0.0-beta,)")))
            .Package("P", p => p.Version("2.0.0-beta"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "P", "2.0.0-beta")]);

        var requirements = TestRequirements.Roots(("R", "*")).Build(prerelease: PrereleasePolicy.Allowed);

        var validation = Validate(snapshot, graph, requirements, Fixed.Roots(("R", "1.0.0")), policy: PrereleasePolicy.Allowed);

        Assert.True(validation.IsValid);
    }

    // ---- Правило 3: все активные условные ограничения удовлетворены ----

    [Fact]
    public void Rule3_violated_constraint_is_a_ConstraintViolated_naming_the_requirements_section()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var requirements = TestRequirements.Roots(("A", "*")).Constraints(("D", "[2.0.0,)")).Build();

        var validation = Validate(snapshot, DiamondGraph(snapshot), requirements, Fixed.Roots(("A", "1.0.0")));

        // Правило 7 независимо фиксирует, что диапазон constraints не пересекается с ребром B: здесь — только правило 3.
        var violation = Assert.Single(validation.Violations, static violation => violation.Rule == GraphRule.ActiveConstraintsSatisfied);
        Assert.Equal((ViolationKind.ConstraintViolated, "D"), (violation.Kind, violation.Package!.Value));
        Assert.Equal(("D", "[2.0.0, )", RequirementsSection.Constraints), (violation.Constraints[0].TargetId.Value, violation.Constraints[0].Range.ToString(), ((ConstraintSource.FromRequirements)violation.Constraints[0].Source).Section));
        Assert.Equal(2, violation.Constraints.Count(static constraint => constraint.Source is ConstraintSource.FromDependency));
        Assert.Contains("Разрешение невозможно для net8.0.", violation.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Contains("Затронутые roots: A.", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule3_natural_version_is_checked_against_the_constraint_and_not_moved()
    {
        // ТЗ §6.3: C естественно разрешился в 2.0.0, требуется C ≥ 2.10.0 — нарушение с источником
        // requirements.json (constraints); версия C не сдвинута. Полный T06 («дополнительный pin C = 2.10.0») —
        // задача поиска pins (задача 3), поэтому ID сценария в имени теста не заявляется.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("C", "[2.0.0,2.5.0)")))
            .Package("C", p => p.Versions("2.0.0", "2.10.0"))
            .Build();
        var requirements = TestRequirements.Roots(("B", "*")).Constraints(("C", "[2.10.0,)")).Build();

        var result = Resolve(snapshot, requirements, Fixed.Roots(("B", "1.0.0")));

        Assert.Equal([("B", "1.0.0"), ("C", "2.0.0")], Assignments(result));
        var violation = Assert.Single(result.Violations, static violation => violation.Rule == GraphRule.ActiveConstraintsSatisfied);
        Assert.Equal(ViolationKind.ConstraintViolated, violation.Kind);
        Assert.Equal(
            new VersionConstraint(Id("C"), Range("[2.10.0,)"), new ConstraintSource.FromRequirements(RequirementsSection.Constraints)),
            violation.Constraints[0]);
    }

    [Fact]
    public void Rule3_violated_constraint_range_of_a_root_names_the_constraints_section()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("B", p => p.Versions("1.0.0", "2.0.0")).Build();

        var validation = Validate(
            snapshot,
            new ResolutionGraph([Node(snapshot, "B", "2.0.0")]),
            TestRequirements.Roots(("B", "*")).WithConstraint("B", "[1.0.0,2.0.0)").Build(),
            Fixed.Roots(("B", "2.0.0")));

        var violation = AssertSingleViolation(validation, GraphRule.ActiveConstraintsSatisfied, ViolationKind.ConstraintViolated, "B");
        Assert.Equal(RequirementsSection.Constraints, Assert.IsType<ConstraintSource.FromRequirements>(Assert.Single(violation.Constraints).Source).Section);
    }

    [Fact]
    public void Rule3_constraint_for_an_absent_package_is_not_violated()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("R", p => p.Version("1.0.0")).Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "R", "1.0.0")]), TestRequirements.Roots(("R", "*")).Constraints(("Absent", "[2.0.0,)")).Build(), Fixed.Roots(("R", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule3_satisfied_constraint_is_not_a_violation()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();

        var validation = Validate(snapshot, DiamondGraph(snapshot), TestRequirements.Roots(("A", "*")).Constraints(("D", "[1.5.0,2.0.0)")).Build(), Fixed.Roots(("A", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    // ---- Правило 4: все применимые диапазоны зависимостей выбранных версий; ни одно ребро не игнорируется ----

    [Fact]
    public void Rule4_edge_range_violated_by_the_chosen_version_names_the_parent_version_and_feed()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        // B допускает D 1.0.0, C требует [1.5.0,): ребро C → D не выполнено.
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "C", "1.0.0"), Node(snapshot, "D", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        var violated = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyRangeViolated);
        Assert.Equal((GraphRule.DependencyRangesSatisfied, "D"), (violated.Rule, violated.Package!.Value));
        var edge = Assert.Single(violated.Constraints);
        var parent = Assert.IsType<ConstraintSource.FromDependency>(edge.Source);
        Assert.Equal(("D", "[1.5.0, )", "C", "1.0.0", NuGetOrg), (edge.TargetId.Value, edge.Range.ToString(), parent.Parent.Id.Value, parent.Parent.Version.ToString(), parent.Parent.Source.Name));
        Assert.Equal(DiagnosticCode.NoIntersectingVersions, violated.Diagnostic!.Code);
    }

    [Fact]
    public void Rule4_incoming_edge_of_a_root_is_checked_too()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[2.0.0,)")))
            .Package("B", p => p.Versions("1.0.0", "2.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A", "*"), ("B", "*")), Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0")));

        AssertSingleViolation(validation, GraphRule.DependencyRangesSatisfied, ViolationKind.DependencyRangeViolated, "B");
    }

    [Fact]
    public void Rule4_incoming_edge_of_a_pin_is_checked_too()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[2.0.0,)")))
            .Package("P", p => p.Versions("1.0.0", "2.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "P", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("P", "1.0.0")));

        AssertSingleViolation(validation, GraphRule.DependencyRangesSatisfied, ViolationKind.DependencyRangeViolated, "P");
    }

    [Fact]
    public void Rule4_conflict_message_lists_the_affected_roots_in_id_order_whatever_the_declaration_order()
    {
        // Тот же детерминизм, что у сообщения Resolve: оба root ведут к Z, объявлены в обратном порядке — в строке
        // «Затронутые roots» порядок по ID.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A1", p => p.Version("1.0.0", v => v.DependsOn("Z", "[1.0.0,2.0.0)")))
            .Package("A2", p => p.Version("1.0.0", v => v.DependsOn("Z", "[3.0.0,)")))
            .Package("Z", p => p.Versions("1.5.0", "3.0.0"))
            .Build();
        // Z 1.5.0 входит в диапазон A1 и нарушает диапазон A2 — одно нарушение правила 4, затрагивающее оба root.
        var graph = new ResolutionGraph([Node(snapshot, "A1", "1.0.0"), Node(snapshot, "A2", "1.0.0"), Node(snapshot, "Z", "1.5.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A2", "*"), ("A1", "*")), Fixed.Roots(("A2", "1.0.0"), ("A1", "1.0.0")));

        var violated = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyRangeViolated);
        Assert.Contains("Затронутые roots: A1, A2.", violated.Diagnostic!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule4_every_violated_edge_is_reported_not_only_the_first()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[2.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("D", "[3.0.0,)")))
            .Package("D", p => p.Versions("1.0.0", "2.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "D", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A", "*"), ("B", "*")), Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0")));

        Assert.Equal(
            ["A", "B"],
            validation.Violations.Where(static violation => violation.Kind == ViolationKind.DependencyRangeViolated).SelectMany(static violation => violation.Constraints).Select(static constraint => ((ConstraintSource.FromDependency)constraint.Source).Parent.Id.Value).ToArray());
    }

    [Fact]
    public void Rule4_prerelease_fixed_version_under_stable_parent_range_is_not_a_violation()
    {
        // Закреплённая версия задаёт сам пользователь; ребро в неё проверяется как в restore — по принадлежности диапазону.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
            .Package("P", p => p.Versions("1.0.0", "2.0.0-beta"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "P", "2.0.0-beta")]);

        var requirements = TestRequirements.Roots(("R", "*")).Build(prerelease: PrereleasePolicy.Allowed);

        var validation = Validate(snapshot, graph, requirements, Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("P", "2.0.0-beta")), PrereleasePolicy.Allowed);

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule4_prerelease_fixed_version_under_the_disallowing_policy_breaks_rule_2_not_rule_4()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
            .Package("P", p => p.Versions("1.0.0", "2.0.0-beta"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "P", "2.0.0-beta")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("P", "2.0.0-beta")));

        Assert.Equal(ViolationKind.PrereleaseNotAllowed, Assert.Single(validation.Violations).Kind);
    }

    [Fact]
    public void Rule4_natural_prerelease_version_needs_a_prerelease_bound_even_under_the_allowing_policy()
    {
        // Родительский диапазон [1.0.0,) prerelease не запрашивает: restore такую версию зависимости не рассмотрит.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
            .Package("P", p => p.Versions("1.0.0", "2.0.0-beta"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "P", "2.0.0-beta")]);

        var requirements = TestRequirements.Roots(("R", "*")).Build(prerelease: PrereleasePolicy.Allowed);

        var validation = Validate(snapshot, graph, requirements, Fixed.Roots(("R", "1.0.0")), policy: PrereleasePolicy.Allowed);

        var violated = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyRangeViolated);
        Assert.Equal(DiagnosticCode.PrereleaseNotAllowed, violated.Diagnostic!.Code);
    }

    [Fact]
    public void Rule4_self_dependency_unsatisfied_on_a_fixed_root()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("S", p => p.Version("1.0.0", v => v.DependsOn("S", "[2.0.0,)"))).Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "S", "1.0.0")]), RequirementsOf(("S", "*")), Fixed.Roots(("S", "1.0.0")));

        var violated = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyRangeViolated);
        Assert.Equal(
            new VersionConstraint(Id("S"), Range("[2.0.0,)"), FromDependency(snapshot, "S", "1.0.0")),
            Assert.Single(violated.Constraints));
    }

    // ---- Правило 5: каждая версия доступна для скачивания из разрешённого источника и совместима с TFM ----

    [Fact]
    public void Rule5_version_confirmed_unavailable_is_VersionUnavailable_with_the_record()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(d15: static v => v.Unavailable()).Build();

        var validation = Validate(snapshot, DiamondGraph(snapshot), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        var violation = Assert.Single(validation.Violations, static violation => violation.Rule == GraphRule.DownloadableAndCompatible);
        Assert.Equal(ViolationKind.VersionUnavailable, violation.Kind);
        Assert.Equal(DiagnosticCode.VersionUnavailable, violation.Diagnostic!.Code);
        Assert.Equal(AvailabilityStatus.Unavailable, violation.Diagnostic.Availability!.Status);
        Assert.Equal("D", violation.Package!.Value);
    }

    [Fact]
    public void Rule5_availability_not_confirmed_is_DownloadNotConfirmed()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(d15: static v => v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure)).Build();

        var validation = Validate(snapshot, DiamondGraph(snapshot), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        var violation = Assert.Single(validation.Violations, static violation => violation.Rule == GraphRule.DownloadableAndCompatible);
        Assert.Equal((ViolationKind.DownloadNotConfirmed, DiagnosticCode.AvailabilityUnknown), (violation.Kind, violation.Diagnostic!.Code));
        Assert.Equal(AvailabilityReason.TemporaryFailure, violation.Diagnostic.Availability!.Reason);
    }

    [Fact]
    public void Rule5_availability_of_another_feed_is_a_mismatch()
    {
        // Валидатор не доверяет записи узла: перечитывает доступность для feed метаданных узла и сверяет.
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var node = Node(snapshot, "D", "1.5.0");
        var stale = new ResolvedPackage(node.Metadata, DownloadAvailability.Available(3, 200, FixtureDefaults.CheckedAt, snapshot.AccessContext));
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "C", "1.0.0"), stale]);

        var violation = Assert.Single(Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))).Violations, static violation => violation.Rule == GraphRule.DownloadableAndCompatible);

        Assert.Equal(ViolationKind.AvailabilityMismatch, violation.Kind);
    }

    [Fact]
    public void Rule5_availability_confirmed_in_another_feed_is_not_carried_over()
    {
        // Доступность подтверждена в mirror, а метаданные узла — из nuget.org: для nuget.org версия не проверена.
        var snapshot = new SnapshotBuilder("net8.0")
            .Source(NuGetOrg)
            .Source("mirror")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("P", "[1.0.0,)")))
            .Package("P", p => p
                .From(NuGetOrg, b => b.Version("1.0.0", v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)))
                .From("mirror", b => b.Version("1.0.0")))
            .Build();
        var fromNuGet = Node(snapshot, "P", "1.0.0");
        var withMirrorRecord = new ResolvedPackage(fromNuGet.Metadata, snapshot.GetAvailability(new SourcedPackageIdentity(snapshot.Sources[1], Id("P"), Version("1.0.0"))));
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), withMirrorRecord]);

        var violation = Assert.Single(Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0"))).Violations, static violation => violation.Rule == GraphRule.DownloadableAndCompatible);

        Assert.Equal(ViolationKind.AvailabilityMismatch, violation.Kind);
    }

    [Fact]
    public void Rule5_assets_incompatible_with_the_target_framework()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(d15: static v => v.Lib("net472")).Build();

        var violation = Assert.Single(Validate(snapshot, DiamondGraph(snapshot), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))).Violations, static violation => violation.Rule == GraphRule.DownloadableAndCompatible);

        Assert.Equal((ViolationKind.FrameworkIncompatible, DiagnosticCode.FrameworkIncompatible), (violation.Kind, violation.Diagnostic!.Code));
        Assert.Contains("net472", violation.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lib", "", ViolationKind.FrameworkIncompatible, DiagnosticCode.FrameworkIncompatible)]
    [InlineData("Unknown", "", ViolationKind.DownloadNotConfirmed, DiagnosticCode.AvailabilityUnknown)]
    [InlineData("Unavailable", "", ViolationKind.VersionUnavailable, DiagnosticCode.VersionUnavailable)]
    [InlineData("GroupsUnknown", "Corrupted", ViolationKind.DependencyGroupUnverified, DiagnosticCode.MetadataMissing)]
    public void Rule5_root_fixed_on_an_unusable_version_keeps_the_node_and_reports_rule_5(string defect, string detail, ViolationKind kind, DiagnosticCode code)
    {
        // Версия root задана извне: узел строится из найденных метаданных, а непригодность версии — нарушение правила 5.
        var snapshot = NaturalResolutionScenarios.Diamond(a: v =>
        {
            switch (defect)
            {
                case "Lib": v.Lib("net472"); break;
                case "Unknown": v.AvailabilityUnknown(AvailabilityReason.TemporaryFailure); break;
                case "Unavailable": v.Unavailable(); break;
                default: v.GroupsUnknown(MetadataUnavailableReason.Corrupted, detail); break;
            }
        }).Build();

        var result = Resolve(snapshot, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        var violation = Assert.Single(result.Violations, static violation => violation.Rule == GraphRule.DownloadableAndCompatible);
        Assert.Equal((kind, "A", code), (violation.Kind, violation.Package!.Value, violation.Diagnostic!.Code));
        Assert.Contains(result.Graph!.Packages, static package => package.Id.Value == "A");
    }

    [Fact]
    public void Rule5_node_metadata_that_differs_from_the_snapshot_is_a_mismatch()
    {
        // Валидатор не доверяет метаданным узла так же, как записи доступности: рёбра выводятся из них, и «забыть»
        // ребро подменой узла нельзя. X 1.0.0 в snapshot зависит от A ≥ 1.0.0; узел X заявляет, что зависимостей нет.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0"))
            .Build();
        var honest = Node(snapshot, "X", "1.0.0");
        var requirements = RequirementsOf(("X", "*"));
        var roots = Fixed.Roots(("X", "1.0.0"));

        var forgotten = new ResolvedPackage(WithMetadata(honest, DependencyGroupSet.NoDependencies(), honest.Metadata.Assets), honest.Availability);
        var validation = Validate(snapshot, new ResolutionGraph([forgotten]), requirements, roots);

        var violation = AssertSingleViolation(validation, GraphRule.DownloadableAndCompatible, ViolationKind.MetadataMismatch, "X");
        Assert.Contains("dependency groups, assets", violation.Message, StringComparison.Ordinal);
        Assert.Contains(NuGetOrg, violation.Message, StringComparison.Ordinal);

        // Расхождение только по assets — тоже несовпадение метаданных.
        var otherAssets = new ResolvedPackage(WithMetadata(honest, honest.Metadata.DependencyGroups, PackageAssets.FromFolders([new PackageAssetFolder(PackageAssetFolder.Lib, [TargetFrameworks.ParseFromFeed("net472")])])), honest.Availability);
        Assert.Contains(
            Validate(snapshot, new ResolutionGraph([otherAssets]), requirements, roots).Violations,
            static violation => violation.Kind == ViolationKind.MetadataMismatch);

        // Контроль: узлы с метаданными snapshot расхождения не дают (здесь нарушение иное — у ребра X → A нет цели).
        var honestValidation = Validate(snapshot, new ResolutionGraph([honest]), requirements, roots);
        Assert.DoesNotContain(honestValidation.Violations, static violation => violation.Kind == ViolationKind.MetadataMismatch);
    }

    [Fact]
    public void Rule5_meta_package_without_lib_assets_is_compatible()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(d15: static v => v.NoAssets()).Build();

        var validation = Validate(snapshot, DiamondGraph(snapshot), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule5_dependency_groups_unknown()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(d15: static v => v.GroupsUnknown(MetadataUnavailableReason.SourceAccessDenied, "registration")).Build();

        var violation = Assert.Single(Validate(snapshot, DiamondGraph(snapshot), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))).Violations, static violation => violation.Rule == GraphRule.DownloadableAndCompatible);

        Assert.Equal((ViolationKind.DependencyGroupUnverified, DiagnosticCode.MetadataMissing, MetadataUnavailableReason.SourceAccessDenied), (violation.Kind, violation.Diagnostic!.Code, violation.Diagnostic.MetadataReason));
        Assert.Equal("registration", violation.Diagnostic.Detail);
    }

    [Fact]
    public void Rule5_unknown_groups_do_not_hide_the_edges_that_are_known()
    {
        // Группы D 1.0.0 неизвестны — нарушение есть; рёбра B → D и C → D всё равно проверяются, и версия D
        // сверяется с минимумом (2.0.0 — единственная с известными группами).
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)")))
            .Package("C", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.5.0,)")))
            .Package("D", p => p.Version("1.0.0", static v => v.GroupsUnknown(MetadataUnavailableReason.NotCollected)).Version("2.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "C", "1.0.0"), Node(snapshot, "D", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        Assert.Equal(
            [ViolationKind.DependencyRangeViolated, ViolationKind.DependencyGroupUnverified, ViolationKind.NonMinimalNaturalVersion],
            validation.Violations.Select(static violation => violation.Kind).ToArray());
    }

    // ---- Правило 6: только достижимые зависимости; pin сам по себе не создаёт новую корневую зависимость ----

    [Fact]
    public void Rule6_node_nobody_reaches_is_unreachable()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(more: static builder => builder.Package("E", p => p.Version("1.0.0"))).Build();
        var graph = new ResolutionGraph([.. DiamondGraph(snapshot).Packages, Node(snapshot, "E", "1.0.0")]);

        AssertSingleViolation(Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0"))), GraphRule.OnlyReachableDependencies, ViolationKind.PackageUnreachable, "E");
    }

    [Fact]
    public void Rule6_pin_that_creates_a_root_dependency()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(more: static builder => builder.Package("P", p => p.Version("1.0.0"))).Build();
        var graph = new ResolutionGraph([.. DiamondGraph(snapshot).Packages, Node(snapshot, "P", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("P", "1.0.0")));

        var violation = Assert.Single(validation.Violations);
        Assert.Equal((GraphRule.OnlyReachableDependencies, ViolationKind.PackageUnreachable, "P"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Contains("pin создаёт новую корневую зависимость", violation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule6_node_reachable_only_through_an_unreachable_node_is_unreachable_too()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0"))
            .Package("E", p => p.Version("1.0.0", v => v.DependsOn("F", "[1.0.0,)")))
            .Package("F", p => p.Version("1.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "E", "1.0.0"), Node(snapshot, "F", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal(
            ["E", "F"],
            validation.Violations.Select(static violation => violation.Package!.Value).ToArray());
        Assert.All(validation.Violations, static violation => Assert.Equal((GraphRule.OnlyReachableDependencies, ViolationKind.PackageUnreachable), (violation.Rule, violation.Kind)));
    }

    [Fact]
    public void Rule6_unreachable_pin_without_a_node_is_not_a_graph_defect()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(more: static builder => builder.Package("P", p => p.Version("1.0.0"))).Build();

        var validation = Validate(snapshot, DiamondGraph(snapshot), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("P", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule6_cycle_away_from_the_roots_is_unreachable_even_when_it_is_valid_by_itself()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0"))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")));

        Assert.Equal(
            [ViolationKind.PackageUnreachable, ViolationKind.PackageUnreachable, ViolationKind.DependencyCycleDetected],
            validation.Violations.Select(static violation => violation.Kind).ToArray());
    }

    // ---- Правило 7: никакого обхода конфликта (Direct Dependency Wins), неминимальных версий и циклов, которые restore отклонит ----

    [Fact]
    public void Rule7_incoming_ranges_conflict_is_not_resolved_silently()
    {
        // C с родителями B 4.0.0 (C [2.0.0,2.5.0)) и D 1.0.0 (C ≥ 3.0.0), узел C = 2.0.0: обе ветви названы.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("B", p => p.Version("4.0.0", v => v.DependsOn("C", "[2.0.0,2.5.0)")))
            .Package("D", p => p.Version("1.0.0", v => v.DependsOn("C", "[3.0.0,)")))
            .Package("C", p => p.Versions("2.0.0", "3.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "B", "4.0.0"), Node(snapshot, "D", "1.0.0"), Node(snapshot, "C", "2.0.0")]);
        var requirements = RequirementsOf(("B", "[4.0.0]"), ("D", "*"));
        var roots = Fixed.Roots(("B", "4.0.0"), ("D", "1.0.0"));

        var validation = Validate(snapshot, graph, requirements, roots);

        var range = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyRangeViolated);
        var violatedEdge = (ConstraintSource.FromDependency)Assert.Single(range.Constraints).Source;
        Assert.Equal(("D", "1.0.0"), (violatedEdge.Parent.Id.Value, violatedEdge.Parent.Version.ToString()));
        var conflict = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.IncomingRangesConflict);
        Assert.Equal(
            [
                new VersionConstraint(Id("C"), Range("[2.0.0,2.5.0)"), FromDependency(snapshot, "B", "4.0.0")),
                new VersionConstraint(Id("C"), Range("[3.0.0,)"), FromDependency(snapshot, "D", "1.0.0")),
            ],
            conflict.Constraints);
        Assert.Equal(GraphRule.NoSilentConflictBypass, conflict.Rule);
    }

    [Fact]
    public void Rule7_incoming_ranges_that_do_not_intersect_conflict_even_without_a_node()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("D", "[2.0.0,)")))
            .Package("D", p => p.Versions("1.5.0", "2.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A", "*"), ("B", "*")), Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0")));

        var conflict = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.IncomingRangesConflict);
        Assert.Equal(2, conflict.Constraints.Count);
        Assert.Equal(DiagnosticCode.NoIntersectingVersions, conflict.Diagnostic!.Code);
    }

    [Fact]
    public void Rule7_user_range_conflicting_with_an_edge_is_not_resolved_by_the_user_range_either()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,2.0.0)")))
            .Package("D", p => p.Versions("1.0.0", "2.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0")]);

        var validation = Validate(snapshot, graph, TestRequirements.Roots(("A", "*")).Constraints(("D", "[2.0.0,)")).Build(), Fixed.Roots(("A", "1.0.0")));

        var conflict = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.IncomingRangesConflict);
        Assert.Equal(
            [RequirementsSection.Constraints, null],
            conflict.Constraints.Select(static constraint => (constraint.Source as ConstraintSource.FromRequirements)?.Section).ToArray());
    }

    [Fact]
    public void Rule7_natural_version_above_the_minimum_of_the_incoming_ranges()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,)")))
            .Package("D", p => p.Versions("1.0.0", "1.5.0", "2.0.0"))
            .Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "D", "2.0.0")]), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        var violation = AssertSingleViolation(validation, GraphRule.NoSilentConflictBypass, ViolationKind.NonMinimalNaturalVersion, "D");
        Assert.Contains("1.0.0", violation.Message, StringComparison.Ordinal);
        Assert.Contains("2.0.0", violation.Message, StringComparison.Ordinal);
        Assert.Null(violation.Diagnostic);
    }

    [Fact]
    public void Rule7_natural_version_without_any_eligible_version_in_range()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[5.0.0,)")))
            .Package("D", p => p.Versions("1.0.0"))
            .Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "D", "1.0.0")]), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        Assert.Contains(validation.Violations, static violation => violation.Kind == ViolationKind.NonMinimalNaturalVersion);
        Assert.Contains(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyRangeViolated);
    }

    [Fact]
    public void Rule7_minimum_skips_unavailable_versions()
    {
        // 1.0.0 подтверждённо недоступна: естественный минимум — 1.5.0, и граф с 1.0.0 недопустим дважды.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,)")))
            .Package("D", p => p.Version("1.0.0", static v => v.Unavailable()).Version("1.5.0"))
            .Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "D", "1.0.0")]), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        Assert.Equal(
            [ViolationKind.VersionUnavailable, ViolationKind.NonMinimalNaturalVersion],
            validation.Violations.Select(static violation => violation.Kind).ToArray());
        Assert.Contains("1.5.0", Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.NonMinimalNaturalVersion).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule7_the_same_version_fixed_by_a_pin_is_not_a_bypass()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("D", "[1.0.0,)")))
            .Package("D", p => p.Versions("1.0.0", "1.5.0", "2.0.0"))
            .Build();

        var validation = Validate(snapshot, new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "D", "2.0.0")]), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("D", "2.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule7_cycle_with_zero_fixed_members_is_a_violation()
    {
        var snapshot = CycleSnapshot();

        var validation = Validate(snapshot, CycleGraph(snapshot), RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")));

        AssertSingleViolation(validation, GraphRule.NoSilentConflictBypass, ViolationKind.DependencyCycleDetected, "A");
    }

    [Fact]
    public void Rule7_cycle_with_a_single_fixed_member_is_a_violation()
    {
        var snapshot = CycleSnapshot();

        var validation = Validate(snapshot, CycleGraph(snapshot), RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("A", "1.0.0")));

        AssertSingleViolation(validation, GraphRule.NoSilentConflictBypass, ViolationKind.DependencyCycleDetected, "A");
    }

    [Fact]
    public void Rule7_rejected_cycle_violation_names_the_cycle_its_ranges_and_NU1108()
    {
        var snapshot = CycleSnapshot();

        var validation = Validate(snapshot, CycleGraph(snapshot), RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(validation.Violations);
        Assert.Equal(DiagnosticCode.DependencyCycle, violation.Diagnostic!.Code);
        Assert.Contains("A → B → A", violation.Message, StringComparison.Ordinal);
        Assert.Contains("NU1108", violation.Message, StringComparison.Ordinal);
        Assert.Equal(
            [
                new VersionConstraint(Id("B"), Range("[1.0.0,)"), FromDependency(snapshot, "A", "1.0.0")),
                new VersionConstraint(Id("A"), Range("[1.0.0,)"), FromDependency(snapshot, "B", "1.0.0")),
            ],
            violation.Constraints);
    }

    [Fact]
    public void Rule7_three_cycle_with_one_fixed_member_is_a_violation()
    {
        var snapshot = ThreeCycleSnapshot();
        var graph = new ResolutionGraph([Node(snapshot, "T1", "1.0.0"), Node(snapshot, "T2", "1.0.0"), Node(snapshot, "T3", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("T1", "*")), Fixed.Roots(("T1", "1.0.0")));

        AssertSingleViolation(validation, GraphRule.NoSilentConflictBypass, ViolationKind.DependencyCycleDetected, "T1");
    }

    [Fact]
    public void Rule7_three_cycle_with_root_and_pin_is_valid()
    {
        var snapshot = ThreeCycleSnapshot();
        var graph = new ResolutionGraph([Node(snapshot, "T1", "1.0.0"), Node(snapshot, "T2", "1.0.0"), Node(snapshot, "T3", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("T1", "*")), Fixed.Roots(("T1", "1.0.0")), Fixed.Pins(("T2", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule7_cycle_with_two_roots_is_valid()
    {
        var snapshot = TwoRootCycleSnapshot();

        var validation = Validate(snapshot, TwoRootCycleGraph(snapshot), RequirementsOf(("A", "*"), ("B", "*")), Fixed.Roots(("A", "1.0.0"), ("B", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule7_cycle_with_root_and_pin_is_valid()
    {
        var snapshot = TwoRootCycleSnapshot();

        var validation = Validate(snapshot, TwoRootCycleGraph(snapshot), RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")), Fixed.Pins(("B", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule7_cycle_under_a_transitive_package_with_two_pins_is_valid()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("A", "1.0.0"), ("B", "1.0.0")));

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Rule7_cycle_member_fixed_on_a_version_the_cycle_does_not_reach_is_still_rejected()
    {
        // Pin на C не достигается циклом: среди членов цикла по-прежнему один закреплённый — restore отклонит.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0"))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "R", "1.0.0"), Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("R", "*")), Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("C", "1.0.0")));

        Assert.Contains(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyCycleDetected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rule7_self_loop_is_always_a_violation(bool onRoot)
    {
        // Восстановление выдаёт NU1108 и на удовлетворённой самозависимости; закрепление члена петли её не легализует.
        var snapshot = new SnapshotBuilder("net8.0").Package("S", p => p.Version("1.0.0", v => v.DependsOn("S", "[1.0.0,)"))).Build();
        var graph = new ResolutionGraph([Node(snapshot, "S", "1.0.0")]);
        var requirements = onRoot ? RequirementsOf(("S", "*")) : RequirementsOf(("R", "*"));

        var validation = onRoot
            ? Validate(snapshot, graph, requirements, Fixed.Roots(("S", "1.0.0")))
            : Validate(snapshot, graph, requirements, Fixed.Roots(("R", "1.0.0")), Fixed.Pins(("S", "1.0.0")));

        var violation = Assert.Single(validation.Violations, static violation => violation.Kind == ViolationKind.DependencyCycleDetected);
        Assert.Equal("S", violation.Package!.Value);
        Assert.Contains("петля", violation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule7_self_loop_inside_a_component_with_two_roots_is_a_violation_on_its_own()
    {
        // A → B → A — два roots, принятый цикл; в той же компоненте Z → Z: restore отклоняет граф (NU1108 на петле),
        // и валидатор не должен объявлять компоненту допустимой по первому найденному пути.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("Rv.A", p => p.Version("1.0.0", v => v.DependsOn("Rv.B", "[1.0.0,)")))
            .Package("Rv.B", p => p.Version("1.0.0", v => v.DependsOn("Rv.A", "[1.0.0,)").DependsOn("Rv.Z", "[1.0.0,)")))
            .Package("Rv.Z", p => p.Version("1.0.0", v => v.DependsOn("Rv.A", "[1.0.0,)").DependsOn("Rv.Z", "[1.0.0,)")))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "Rv.A", "1.0.0"), Node(snapshot, "Rv.B", "1.0.0"), Node(snapshot, "Rv.Z", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("Rv.A", "*"), ("Rv.B", "*")), Fixed.Roots(("Rv.A", "1.0.0"), ("Rv.B", "1.0.0")));

        Assert.False(validation.IsValid);
        var violation = Assert.Single(validation.Violations);
        Assert.Equal((GraphRule.NoSilentConflictBypass, ViolationKind.DependencyCycleDetected, "Rv.Z"), (violation.Rule, violation.Kind, violation.Package!.Value));
        Assert.Contains("петля", violation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rule7_sub_cycle_with_one_fixed_member_inside_an_accepted_component_is_a_violation()
    {
        // Root X + pin P1: путь X → P1 → P0 → X выглядит принятым (два закреплённых), но простой цикл X → P0 → X
        // содержит один закреплённый член — restore отклоняет граф.
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)").DependsOn("P1", "[1.0.0,)")))
            .Package("P0", p => p.Version("1.0.0", v => v.DependsOn("X", "[1.0.0,)")))
            .Package("P1", p => p.Version("1.0.0", v => v.DependsOn("P0", "[1.0.0,)").DependsOn("X", "[1.0.0,)")))
            .Build();
        var graph = new ResolutionGraph([Node(snapshot, "X", "1.0.0"), Node(snapshot, "P0", "1.0.0"), Node(snapshot, "P1", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("X", "*")), Fixed.Roots(("X", "1.0.0")), Fixed.Pins(("P1", "1.0.0")));

        Assert.False(validation.IsValid);
        var violation = Assert.Single(validation.Violations);
        Assert.Equal(ViolationKind.DependencyCycleDetected, violation.Kind);
        Assert.Contains("X → P0 → X", violation.Message, StringComparison.Ordinal);
        // Рёбра цикла — в порядке вывода: по ID родителя (P0 → X, затем X → P0).
        Assert.Equal(
            [
                new VersionConstraint(Id("X"), Range("[1.0.0,)"), FromDependency(snapshot, "P0", "1.0.0")),
                new VersionConstraint(Id("P0"), Range("[1.0.0,)"), FromDependency(snapshot, "X", "1.0.0")),
            ],
            violation.Constraints);
    }

    // ---- Граф, построенный разрешением, допустим; нарушения упорядочены ----

    [Fact]
    public void Graph_built_by_the_resolver_is_valid()
    {
        var snapshot = NaturalResolutionScenarios.Diamond().Build();
        var requirements = RequirementsOf(("A", "*"));
        var roots = Fixed.Roots(("A", "1.0.0"));
        var result = Resolver(snapshot).Resolve(requirements, roots);

        var validation = Validate(snapshot, result.Graph!, requirements, roots);

        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Graph_built_by_the_resolver_with_a_pin_is_valid()
    {
        // Pin D 1.8.0 выше естественного минимума 1.5.0, но входит в пересечение [1.5.0,2.0.0) обоих рёбер.
        var snapshot = NaturalResolutionScenarios.WideDiamond().Build();
        var requirements = RequirementsOf(("A", "*"));
        var roots = Fixed.Roots(("A", "1.0.0"));
        var pins = Fixed.Pins(("D", "1.8.0"));
        var result = Resolver(snapshot).Resolve(requirements, roots, pins);

        var validation = Validate(snapshot, result.Graph!, requirements, roots, pins);

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0"), ("C", "1.0.0"), ("D", "1.8.0")], Assignments(result));
        Assert.Empty(result.Violations);
        Assert.True(validation.IsValid);
    }

    [Fact]
    public void Violations_are_ordered_by_rule_then_kind_then_package()
    {
        var snapshot = NaturalResolutionScenarios.Diamond(more: static builder => builder.Package("E", p => p.Version("1.0.0"))).Build();
        var graph = new ResolutionGraph([Node(snapshot, "A", "1.0.0"), Node(snapshot, "E", "1.0.0")]);

        var validation = Validate(snapshot, graph, RequirementsOf(("A", "*")), Fixed.Roots(("A", "1.0.0")));

        Assert.NotEmpty(validation.Violations);
        Assert.Equal(
            [.. validation.Violations.OrderBy(static violation => violation.Rule).ThenBy(static violation => violation.Kind).ThenBy(static violation => violation.Package!.Value, StringComparer.Ordinal)],
            validation.Violations);
    }

    // ---- Помощники ----

    private static Requirements RequirementsOf(params (string Id, string Range)[] roots) => TestRequirements.Roots(roots).Build();

    private static ResolvedPackage Node(InMemorySnapshot snapshot, string id, string version)
    {
        var identity = new SourcedPackageIdentity(snapshot.Sources[0], PackageId.Create(id), PackageVersion.Parse(version));
        var metadata = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(identity)).Metadata;
        return new ResolvedPackage(metadata, snapshot.GetAvailability(identity));
    }

    // Та же версия и feed, но с другими dependency groups / assets — «подправленные» метаданные узла.
    private static PackageVersionMetadata WithMetadata(ResolvedPackage node, DependencyGroupSet groups, PackageAssets assets) =>
        new(node.Identity, groups, assets, node.Metadata.Listed, node.Metadata.ContentHash, node.Metadata.RetrievedAt);

    private static ConstraintSource FromDependency(InMemorySnapshot snapshot, string id, string version) =>
        new ConstraintSource.FromDependency(new SourcedPackageIdentity(snapshot.Sources[0], Id(id), Version(version)));

    private static ResolutionGraph DiamondGraph(InMemorySnapshot snapshot, string dVersion = "1.5.0") =>
        new([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0"), Node(snapshot, "C", "1.0.0"), Node(snapshot, "D", dVersion)]);

    private static GraphValidation Validate(
        InMemorySnapshot snapshot,
        ResolutionGraph graph,
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> roots,
        IReadOnlyDictionary<PackageId, PackageVersion>? pins = null,
        PrereleasePolicy policy = PrereleasePolicy.Disallowed) =>
        Resolver(snapshot, policy).Validate(graph, requirements, roots, pins);

    private static RuleViolation AssertSingleViolation(GraphValidation validation, GraphRule rule, ViolationKind kind, string package)
    {
        Assert.False(validation.IsValid);
        var violation = Assert.Single(validation.Violations);
        Assert.Equal((rule, kind, package), (violation.Rule, violation.Kind, violation.Package!.Value));
        return violation;
    }

    // R → A ≥ 1.0.0; A 1.0.0 → B ≥ 1.0.0; B 1.0.0 → A ≥ 1.0.0.
    private static InMemorySnapshot CycleSnapshot() =>
        new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Build();

    private static ResolutionGraph CycleGraph(InMemorySnapshot snapshot) =>
        new([Node(snapshot, "R", "1.0.0"), Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0")]);

    // T1 1.0.0 → T2 ≥ 1.0.0; T2 1.0.0 → T3 ≥ 1.0.0; T3 1.0.0 → T1 ≥ 1.0.0.
    private static InMemorySnapshot ThreeCycleSnapshot() =>
        new SnapshotBuilder("net8.0")
            .Package("T1", p => p.Version("1.0.0", v => v.DependsOn("T2", "[1.0.0,)")))
            .Package("T2", p => p.Version("1.0.0", v => v.DependsOn("T3", "[1.0.0,)")))
            .Package("T3", p => p.Version("1.0.0", v => v.DependsOn("T1", "[1.0.0,)")))
            .Build();

    // A 1.0.0 → B ≥ 1.0.0; B 1.0.0 → A ≥ 1.0.0.
    private static InMemorySnapshot TwoRootCycleSnapshot() =>
        new SnapshotBuilder("net8.0")
            .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)")))
            .Package("B", p => p.Version("1.0.0", v => v.DependsOn("A", "[1.0.0,)")))
            .Build();

    private static ResolutionGraph TwoRootCycleGraph(InMemorySnapshot snapshot) =>
        new([Node(snapshot, "A", "1.0.0"), Node(snapshot, "B", "1.0.0")]);
}
