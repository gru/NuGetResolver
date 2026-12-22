using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Сборка <see cref="SearchResult"/> из итога перебора (задача 3, шаги 7–9): статусы по правилам ТЗ §12, конфликты
/// и их перерисовка, обоснования pins, список недостающего и единый детерминированный список диагностик.
/// </summary>
/// <remarks>
/// <para><c>Optimal</c> ⇔ решение есть ∧ остановка <see cref="SearchStopReason.Exhausted"/> ∧ неполнота пуста;
/// <c>Feasible</c> ⇔ решение есть ∧ (остановка по пределу ∨ неполнота непуста); <c>Unsatisfiable</c> ⇔ решения нет ∧
/// исчерпано ∧ неполнота пуста; <c>IncompleteMetadata</c> ⇔ решения нет ∧ исчерпано ∧ неполнота непуста;
/// <c>SearchLimitReached</c> ⇔ решения нет ∧ остановка по пределу. <c>InvalidInput</c>, <c>CollectionFailed</c> и
/// <c>ValidationFailed</c> поиск не назначает никогда.</para>
/// <para>Конфликты собираются только когда решения нет и поиск исчерпан. <c>Unsatisfiable</c> — нарушения как их
/// построило естественное разрешение (итог «Разрешение невозможно»). <c>IncompleteMetadata</c> — итог «невозможно» был бы
/// ложью: блокирующая неполнота могла прийти из другого места, поэтому каждое попавшее в конфликты состояние
/// переразрешается с недоказанным итогом («Разрешение не подтверждено из-за неполноты метаданных»). При остановке по
/// пределу конфликты пусты: для не исследованного пространства не доказано ни «невозможно», ни «не подтверждено».</para>
/// </remarks>
internal sealed class SearchResultBuilder
{
    private readonly Requirements _requirements;
    private readonly NaturalResolver _resolver;
    private readonly SearchDomains _domains;
    private readonly SearchOptions _options;
    private readonly SearchObjective? _objective;
    private readonly SearchEngine? _engine;

    /// <summary>
    /// Создаёт сборщик. <paramref name="objective"/> и <paramref name="engine"/> обязательны для <see cref="Build"/>;
    /// досрочные выходы шага 0 обходятся без них.
    /// </summary>
    public SearchResultBuilder(
        Requirements requirements,
        NaturalResolver resolver,
        SearchDomains domains,
        SearchOptions options,
        SearchObjective? objective = null,
        SearchEngine? engine = null)
    {
        _requirements = requirements;
        _resolver = resolver;
        _domains = domains;
        _options = options;
        _objective = objective;
        _engine = engine;
    }

    /// <summary>
    /// Досрочный выход: пересечение собственных диапазонов root пусто — <see cref="SearchStatus.Unsatisfiable"/> без
    /// единого чтения snapshot и без оценок состояний; сообщение называет оба диапазона с источниками.
    /// </summary>
    public SearchResult EmptyIntersection(RootRequirement root)
    {
        var constraints = SolverText.OrderConstraints(
        [
            new VersionConstraint(root.Id, root.Range, new ConstraintSource.FromRequirements(RequirementsSection.Packages)),
            new VersionConstraint(root.Id, root.ConstraintRange!, new ConstraintSource.FromRequirements(RequirementsSection.Constraints)),
        ]);
        var message = SolverText.ConflictMessage(_resolver.TargetFramework, "Пересечение диапазонов пусто", constraints, [], [root.Id], proven: true);
        var diagnostic = new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.NoIntersectingVersions, message, constraints, root.Id, _resolver.TargetFramework);
        var violation = new RuleViolation(GraphRule.RootRangesSatisfied, ViolationKind.IncomingRangesConflict, constraints, root.Id, diagnostic, message);
        return Failure(SearchStatus.Unsatisfiable, [violation], []);
    }

    /// <summary>
    /// Досрочный выход: домен какого-либо root пуст. Есть доказанно пустой домен — <see cref="SearchStatus.Unsatisfiable"/>
    /// независимо от прочих roots; иначе <see cref="SearchStatus.IncompleteMetadata"/>. В обоих случаях конфликты —
    /// диагностики пустых доменов (Error); неполнота заполняется только у <see cref="SearchStatus.IncompleteMetadata"/>.
    /// StatesEvaluated = 0.
    /// </summary>
    /// <param name="proven">Хоть один пустой домен доказанно пуст (<see cref="CandidateSet.IsComplete"/>).</param>
    public SearchResult EmptyRootDomain(bool proven)
    {
        var conflicts = new List<RuleViolation>();
        var incompleteness = new List<IncompletenessItem>();
        foreach (var root in _domains.Roots)
        {
            var constraints = SolverText.OrderConstraints(_requirements.GetUserConstraints(root.Requirement.Id));
            if (!proven)
            {
                incompleteness.AddRange(root.Candidates.Incompleteness
                    .Where(static item => item.BlocksProof)
                    .Select(item => new IncompletenessItem(item.Kind, WithConstraints(item.Diagnostic, constraints, DiagnosticSeverity.Warning))));
            }

            if (root.Candidates.Eligible.Count > 0)
            {
                continue;
            }

            // Для IncompleteMetadata итог каждого конфликта — «не подтверждено из-за неполноты», даже если сам домен
            // доказанно пуст: неполнота, блокирующая доказательство, пришла из другого места.
            var info = proven ? root.Selection.Exhaustion! : root.Selection.Exhaustion!.AsUnproven();
            var fact = info.ToFact(_resolver.TargetFramework, root.Requirement.Id, [], []);
            var diagnostic = fact.ToDiagnostic(_resolver.TargetFramework, DiagnosticSeverity.Error, SolverText.OrderConstraints(constraints));
            conflicts.Add(new RuleViolation(GraphRule.OneVersionPerReachablePackage, ViolationKind.RootMissing, diagnostic.Constraints, root.Requirement.Id, diagnostic, fact.Message));
        }

        incompleteness.Sort(static (left, right) => SolverText.Compare(left.Diagnostic, right.Diagnostic));
        return Failure(
            proven ? SearchStatus.Unsatisfiable : SearchStatus.IncompleteMetadata,
            [.. conflicts.OrderBy(static violation => violation, Comparer<RuleViolation>.Create(CompareViolations))],
            incompleteness);
    }

    /// <summary>Собирает результат после перебора.</summary>
    public SearchResult Build(SearchRun run)
    {
        var objective = _objective!;
        var engine = _engine!;
        var best = run.Best;
        var stopReason = run.StopReason;

        // Обоснования pins — после поиска: для каждого pin лучшего решения — удаление с повторным разрешением.
        var pins = new List<CatalogEntry.Pin>();
        if (best is not null)
        {
            foreach (var step in best.Pins)
            {
                var justification = Justify(best, step);
                if (justification.LimitHit)
                {
                    stopReason = SearchStopReasons.Combine(stopReason, SearchStopReason.NaturalResolutionLimit);
                }

                var node = best.Result.Graph?.Find(step.Id);
                pins.Add(new CatalogEntry.Pin(node?.Id ?? step.Id, node?.Version ?? step.Version, justification.Justification));
            }
        }

        var incompleteness = SelectIncompleteness(run.Blocking, best, objective);
        var complete = incompleteness.Count == 0;
        SearchStatus status;
        if (best is not null)
        {
            status = stopReason == SearchStopReason.Exhausted && complete ? SearchStatus.Optimal : SearchStatus.Feasible;
        }
        else if (stopReason != SearchStopReason.Exhausted)
        {
            status = SearchStatus.SearchLimitReached;
        }
        else
        {
            status = complete ? SearchStatus.Unsatisfiable : SearchStatus.IncompleteMetadata;
        }

        IReadOnlyList<RuleViolation> conflicts = best is null && stopReason == SearchStopReason.Exhausted
            ? [.. run.Conflicts
                .SelectMany(conflict => complete ? engine.RenderProven(conflict) : engine.RenderUnproven(conflict.Key))
                .Distinct()
                .OrderBy(static violation => violation, Comparer<RuleViolation>.Create(CompareViolations))]
            : [];

        // Причина остановки — одна на оба пути (с решением и без): называет предел, его значение и число оценённых
        // состояний, даже когда решения нет.
        var limit = stopReason == SearchStopReason.Exhausted ? null : LimitDiagnostic(stopReason, run);
        var pinDiagnostics = pins.Select(static pin => pin.Justification.Diagnostic);
        var incompletenessDiagnostics = incompleteness.Select(static item => item.Diagnostic);
        var diagnostics = Merge(
            conflicts.Select(static violation => violation.Diagnostic).OfType<Diagnostic>(),
            limit,
            pinDiagnostics,
            incompletenessDiagnostics,
            best?.Result.Diagnostics ?? []);

        var statistics = new SearchStatistics(run.StatesEvaluated, run.ValidFound, _options.MaxStates);
        if (best is null)
        {
            return WithoutSolution(status, stopReason, conflicts, incompleteness, Freshness(), diagnostics, statistics);
        }

        var catalog = new List<CatalogEntry>();
        for (var i = 0; i < best.Roots.Length; i++)
        {
            catalog.Add(new CatalogEntry.Root(_requirements.Roots[i].Id, best.Roots[i], objective.Rank(i, best.Roots[i])));
        }

        catalog.AddRange(pins);
        catalog.Sort(static (left, right) => SearchObjective.StableIdOrder.Compare(left.Id, right.Id));
        return new SearchResult(
            status,
            stopReason,
            _requirements.Optimization,
            catalog,
            best.Result.Graph,
            new ObjectiveScore(_requirements.Optimization, best.Pins.Length, best.Bound.RankSum),
            Freshness(),
            diagnostics,
            incompleteness,
            conflicts,
            best.Result.ConstraintEvaluations,
            best.Result.ActiveConstraints,
            best.Result.ApplicableGroups,
            ExclusionsOf(best),
            statistics,
            best.Result);
    }

    // Шаг 8: обоснование pin-а лучшего решения — удаление с повторным разрешением. Необходимость доказана только
    // доказанными фактами: без pin-а разрешение сошлось с нарушениями, итог которых «Разрешение невозможно», либо
    // доказанно не имеет естественного графа (ТЗ §6.3: pin без пользовательского constraint допустим только при
    // доказанной необходимости). Нарушения с итогом «не подтверждено из-за неполноты метаданных» — не доказательство:
    // в возможном мире, где недостающие данные на месте, граф без pin-а мог бы быть допустим (ТЗ §9.5).
    private (PinJustification Justification, bool LimitHit) Justify(Solution best, PinStep pin)
    {
        var withoutPin = SearchEngine.Remove(best.Pins, pin);
        var without = _engine!.ResolveUncounted(best.Roots, withoutPin);
        var kind = PinReasonKind.NoNaturalGraph;
        var proven = true;
        var limitHit = false;
        var unprovenViolations = false;
        IReadOnlyList<RuleViolation> violations = [];
        var unreachable = without.UnreachablePins;
        switch (without.Outcome)
        {
            case ResolutionOutcome.Converged:
                violations = without.Violations;
                kind = violations.Any(violation => violation.Kind == ViolationKind.ConstraintViolated && pin.Id.Equals(violation.Package))
                    ? PinReasonKind.UserConstraint
                    : violations.Any(static violation => violation.Kind == ViolationKind.DependencyCycleDetected)
                        ? PinReasonKind.CycleRejected
                        : violations.Count > 0 ? PinReasonKind.DependencyConflict : PinReasonKind.NoNaturalGraph;
                unprovenViolations = violations.Count > 0 && _engine.BlocksPinNecessity(without, best.Roots, withoutPin);
                proven = !unprovenViolations;
                if (violations.Count > 0 && !unprovenViolations && without.Incompleteness.Any(static item => item.BlocksProof))
                {
                    // Собственная неполнота результата без pin-а к состоянию не относится, но итог его нарушений —
                    // «не подтверждено» (объясняющий проход задачи 2 консервативен): нарушения перерисовываются
                    // доказанными, иначе обоснование спорило бы само с собой.
                    without = _engine.ResolveProven(best.Roots, withoutPin);
                    violations = without.Violations;
                }

                break;

            case ResolutionOutcome.NoFixedPoint:
                kind = PinReasonKind.NoNaturalGraph;
                break;

            case ResolutionOutcome.Inconclusive:
                kind = PinReasonKind.NoNaturalGraph;
                proven = false;
                break;

            default:
                kind = PinReasonKind.NoNaturalGraph;
                proven = false;
                limitHit = true;
                break;
        }

        var node = best.Result.Graph?.Find(pin.Id);
        var id = node?.Id ?? pin.Id;
        var constraints = SolverText.OrderConstraints(_requirements.GetUserConstraints(pin.Id));
        var text = $"Добавлен дополнительный pin: {id} {pin.Version} — {Reason(kind)}.";
        if (!proven)
        {
            text += limitHit
                ? " Необходимость не доказана: разрешение без pin-а остановлено по пределу естественного разрешения."
                : unprovenViolations
                    ? " Необходимость не доказана: без pin-а разрешение сошлось с нарушениями, но неполнота метаданных не позволяет доказать, что без pin-а нет допустимого графа."
                    : " Необходимость не доказана: без pin-а естественный граф не найден, а неполнота метаданных не позволяет доказать его отсутствие.";
        }

        if (unreachable.Count > 0)
        {
            text += $" Без этого pin-а недостижимы другие pins: {string.Join(", ", unreachable)}.";
        }

        var diagnostic = new Diagnostic(DiagnosticSeverity.Info, DiagnosticCode.PinAdded, text, constraints, id, _resolver.TargetFramework, node?.Identity);
        return (new PinJustification(kind, proven, violations, diagnostic), limitHit);
    }

    // Порядок нарушений — как в результате естественного разрешения: правило, вид, пакет (в стабильном порядке ID).
    private static int CompareViolations(RuleViolation? left, RuleViolation? right)
    {
        if (left is null || right is null)
        {
            return left is null ? (right is null ? 0 : -1) : 1;
        }

        var byRule = left.Rule.CompareTo(right.Rule);
        if (byRule != 0)
        {
            return byRule;
        }

        var byKind = left.Kind.CompareTo(right.Kind);
        if (byKind != 0)
        {
            return byKind;
        }

        return left.Package is { } package && right.Package is { } other
            ? SearchObjective.StableIdOrder.Compare(package, other)
            : left.Package is null ? (right.Package is null ? 0 : -1) : 1;
    }

    // Элемент попадает в неполноту, если best нет, или его оценка строго меньше best, или — только для источников
    // (i) и (ii) — равна best. Неполнота о пакетах, не относящихся к состоянию, сюда не попадает вовсе (SearchEngine).
    private static IReadOnlyList<IncompletenessItem> SelectIncompleteness(IReadOnlyList<BlockingEntry> blocking, Solution? best, SearchObjective objective)
    {
        var items = new List<IncompletenessItem>();
        foreach (var entry in blocking)
        {
            if (best is not null)
            {
                var comparison = objective.Compare(entry.Bound, best.Bound);
                if (comparison > 0 || (comparison == 0 && !entry.KeepIfEqual))
                {
                    continue;
                }
            }

            items.Add(new IncompletenessItem(entry.Item.Kind, WithConstraints(entry.Item.Diagnostic, entry.Constraints, DiagnosticSeverity.Warning)));
        }

        return [.. items.OrderBy(static item => item.Diagnostic, Comparer<Diagnostic>.Create(SolverText.Compare))];
    }

    // Причина остановки (ТЗ §12): предел, его значение и число оценённых состояний; Error без решения, Warning при
    // найденном — с лучшим найденным вариантом как Feasible.
    private Diagnostic LimitDiagnostic(SearchStopReason reason, SearchRun run)
    {
        var hasBest = run.Best is not null;
        var evaluated = run.StatesEvaluated;
        var iterationLimitHit = run.IterationLimitHit;
        var probeLimitHit = run.ProbeLimitHit;
        var severity = hasBest ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error;
        var tail = hasBest
            ? " Лучшее найденное решение может быть не оптимальным."
            : " Решение не найдено; неисследованная часть пространства поиска может его содержать.";
        var states = $"оценено состояний — {ResolverContext.Number(evaluated)}";
        var natural = _options.NaturalResolution;
        var limits = iterationLimitHit ? $"предел применений шага итерации — {ResolverContext.Number(natural.MaxIterations)}" : string.Empty;
        if (probeLimitHit)
        {
            limits = limits.Length == 0
                ? $"предел локальных проверок точного поиска — {ResolverContext.Number(natural.MaxFixedPointProbes)}"
                : $"{limits}, предел локальных проверок точного поиска — {ResolverContext.Number(natural.MaxFixedPointProbes)}";
        }

        var text = reason switch
        {
            SearchStopReason.StateLimit => $"Поиск остановлен по пределу числа состояний: {states} при пределе {ResolverContext.Number(_options.MaxStates)}.{tail}",
            SearchStopReason.TimeLimit => $"Поиск остановлен по пределу времени: {states}, предел — {ResolverContext.Number((int)Math.Min(_options.TimeLimit!.Value.TotalMilliseconds, int.MaxValue))} мс.{tail}",
            _ => $"Поиск остановлен: естественное разрешение достигло предела ({limits}) хотя бы в одном состоянии; {states}.{tail}",
        };
        return new Diagnostic(severity, DiagnosticCode.SearchLimitReached, text, [], null, _resolver.TargetFramework);
    }

    private IReadOnlyList<RootRanking> Freshness() =>
        [.. _domains.Roots.Select(static root => new RootRanking(root.Requirement.Id, root.Ranking))];

    // Подтверждённые причины исключения версий (ТЗ §5: отчёт называет их для рассмотренных версий): домены roots,
    // домены pins рассмотренных пакетов и исключения естественного результата лучшего решения — без повторов, в едином
    // порядке диагностик.
    private IReadOnlyList<Diagnostic> ExclusionsOf(Solution best) =>
        [.. _domains.Roots.SelectMany(static root => root.Candidates.Exclusions)
            .Concat(_domains.PinDomains.SelectMany(static domain => domain.Exclusions))
            .Concat(best.Result.Exclusions)
            .Distinct()
            .Order(Comparer<Diagnostic>.Create(SolverText.Compare))];

    // Досрочный выход без решения: поиск не запускался, состояний не оценивалось; причины остановки нет.
    private SearchResult Failure(SearchStatus status, IReadOnlyList<RuleViolation> conflicts, IReadOnlyList<IncompletenessItem> incompleteness) =>
        WithoutSolution(
            status,
            SearchStopReason.Exhausted,
            conflicts,
            incompleteness,
            Freshness(),
            Merge(
                conflicts.Select(static violation => violation.Diagnostic).OfType<Diagnostic>(),
                null,
                [],
                incompleteness.Select(static item => item.Diagnostic),
                []),
            new SearchStatistics(0, 0, _options.MaxStates));

    // Результат без решения: каталог, граф и оценка пусты; прочие списки — лучший результат отсутствует.
    private SearchResult WithoutSolution(
        SearchStatus status,
        SearchStopReason stopReason,
        IReadOnlyList<RuleViolation> conflicts,
        IReadOnlyList<IncompletenessItem> incompleteness,
        IReadOnlyList<RootRanking> freshness,
        IReadOnlyList<Diagnostic> diagnostics,
        SearchStatistics statistics) =>
        new(
            status,
            stopReason,
            _requirements.Optimization,
            [],
            null,
            null,
            freshness,
            diagnostics,
            incompleteness,
            conflicts,
            [],
            [],
            [],
            [],
            statistics,
            null);

    // Диагностика с диапазонами и серьёзностью элемента неполноты.
    private static Diagnostic WithConstraints(Diagnostic diagnostic, IReadOnlyList<VersionConstraint> constraints, DiagnosticSeverity severity) =>
        new(severity, diagnostic.Code, diagnostic.Message, constraints, diagnostic.Package, diagnostic.TargetFramework, diagnostic.Version, diagnostic.Source, diagnostic.Availability, diagnostic.MetadataReason, diagnostic.Detail);

    private static string Reason(PinReasonKind kind) => kind switch
    {
        PinReasonKind.UserConstraint => "естественная версия пакета не удовлетворяет условному ограничению",
        PinReasonKind.CycleRejected => "разрывает цикл зависимостей, который стандартный restore отклоняет (NU1108)",
        PinReasonKind.DependencyConflict => "устраняет конфликт диапазонов зависимостей",
        _ => "без pin-а естественного графа нет",
    };

    // Без повторов по адресу факта (код, пакет, версия, feed, доступность, причина, детали, текст); элемент
    // неполноты с диапазонами заменяет ту же диагностику без диапазонов.
    private static IReadOnlyList<Diagnostic> Merge(
        IEnumerable<Diagnostic> conflicts,
        Diagnostic? limit,
        IEnumerable<Diagnostic> pins,
        IEnumerable<Diagnostic> incompleteness,
        IEnumerable<Diagnostic> best)
    {
        var merged = new List<Diagnostic>();
        var positions = new Dictionary<Address, int>();
        var preferred = new List<bool>();
        void Add(Diagnostic diagnostic, bool isPreferred)
        {
            var address = Address.Of(diagnostic);
            if (positions.TryGetValue(address, out var existing))
            {
                if (isPreferred && !preferred[existing])
                {
                    merged[existing] = diagnostic;
                    preferred[existing] = true;
                }

                return;
            }

            positions[address] = merged.Count;
            merged.Add(diagnostic);
            preferred.Add(isPreferred);
        }

        foreach (var diagnostic in conflicts)
        {
            Add(diagnostic, false);
        }

        if (limit is not null)
        {
            Add(limit, false);
        }

        foreach (var diagnostic in pins)
        {
            Add(diagnostic, false);
        }

        foreach (var diagnostic in incompleteness)
        {
            Add(diagnostic, true);
        }

        foreach (var diagnostic in best)
        {
            Add(diagnostic, false);
        }

        merged.Sort(SolverText.Compare);
        return merged;
    }

    private readonly record struct Address(
        DiagnosticCode Code,
        PackageId? Package,
        SourcedPackageIdentity? Version,
        PackageSource? Source,
        DownloadAvailability? Availability,
        MetadataUnavailableReason? MetadataReason,
        string? Detail,
        string Message)
    {
        public static Address Of(Diagnostic diagnostic) =>
            new(diagnostic.Code, diagnostic.Package, diagnostic.Version, diagnostic.Source, diagnostic.Availability, diagnostic.MetadataReason, diagnostic.Detail, diagnostic.Message);
    }
}
