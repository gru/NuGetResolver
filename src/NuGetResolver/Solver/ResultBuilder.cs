using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Сборка <see cref="ResolutionResult"/> (задача 2, п. 4–7): узлы неподвижной точки, активные ограничения с
/// источниками, explain-проход (почему выбрана версия или почему домен пуст), оценки constraints, проверка графа
/// и единый детерминированный список диагностик.
/// </summary>
/// <remarks>
/// <para>Диагностики объединяются по адресу факта (код, пакет, версия, feed, доступность, причина, текст): один
/// факт встречается в списке один раз; если он блокирует разрешение (нарушение §6.1), его серьёзность — Error,
/// иначе Warning. <see cref="ResolutionResult.Incompleteness"/> и <see cref="ResolutionResult.Exclusions"/>
/// ссылаются на те же объекты, что и <see cref="ResolutionResult.Diagnostics"/>.</para>
/// </remarks>
internal sealed class ResultBuilder
{
    private readonly ResolverContext _context;
    private readonly IMetadataSnapshot _snapshot;

    public ResultBuilder(ResolverContext context, IMetadataSnapshot snapshot)
    {
        _context = context;
        _snapshot = snapshot;
    }

    /// <summary>
    /// Результат с построенным графом для неподвижной точки.
    /// </summary>
    /// <param name="state">Неподвижная точка.</param>
    /// <param name="iterations">Число применений шага фазы 1.</param>
    /// <param name="probes">Число проверок фазы 2.</param>
    /// <param name="provenConflicts">
    /// Конфликты диапазонов доказаны по результату исчерпанного перебора; <see langword="false"/> — когда неполнота
    /// затронутых ID могла бы дать другую неподвижную точку.
    /// </param>
    /// <param name="blockingIncompleteness">
    /// Неполнота, влияющая на выбор (непроверенные версии, которые выбор мог бы взять, кроме уже объяснённых);
    /// попадает в <see cref="ResolutionResult.Incompleteness"/>.
    /// </param>
    /// <param name="forceUnproven">
    /// Перевести в «не подтверждено из-за неполноты» и те конфликты, у которых собственная неполнота результата
    /// отсутствует (доказанные ветви <see cref="FixedUnresolved"/>): поиск задачи 3 задаёт его, когда блокирующая
    /// неполнота пришла из другого места. Публичный путь передаёт <see langword="false"/>.
    /// </param>
    /// <param name="forceProven">
    /// Не давать собственной неполноте результата перевести конфликты в «не подтверждено»: поиск задачи 3 задаёт его,
    /// когда вся блокирующая неполнота результата относится к пакетам, не способным изменить граф состояния
    /// (<see cref="NaturalResolver.Resolve(ResolverContext, bool, bool)"/>). Публичный путь передаёт
    /// <see langword="false"/>; с <paramref name="forceUnproven"/> вместе не задаётся.
    /// </param>
    /// <remarks>
    /// Конфликты диапазонов получают итог «Разрешение невозможно» только когда в результате нет блокирующей неполноты:
    /// пока объясняющий проход (или перебор фазы 2) нашёл непроверенные данные, способные изменить выбор, они
    /// «не подтверждены из-за неполноты метаданных» (ТЗ §9.5) — и на пути сошедшейся фазы 1 тоже: версия без
    /// подтверждённой доступности ниже выбранной могла бы дать другой граф. Исключение — нарушения о фиксированной
    /// версии (<see cref="FixedUnresolved"/> в доказанных ветках): конфликт источников или отсутствие версии root/pin
    /// во всех источниках при полных индексах — факты о самой версии, от метаданных других пакетов не зависящие.
    /// </remarks>
    public ResolutionResult Converged(
        ResolutionState state,
        int iterations,
        int probes,
        bool provenConflicts = true,
        IReadOnlyList<IncompletenessFact>? blockingIncompleteness = null,
        bool forceUnproven = false,
        bool forceProven = false)
    {
        ArgumentNullException.ThrowIfNull(state);

        var edges = NaturalIteration.EdgesOf(_context, state);
        var incoming = edges
            .GroupBy(static edge => edge.Dependency.Id)
            .ToDictionary(static group => group.Key, static group => (IReadOnlyList<StateEdge>)[.. group]);
        var rootsOf = NaturalIteration.RootsReaching(_context, edges);
        var log = new FactLog();
        var violations = new List<TaggedViolation>();
        var missing = new HashSet<PackageId>();
        var active = new List<ActiveConstraint>();
        var nodes = new List<ResolvedPackage>();

        foreach (var root in _context.Requirements.Roots)
        {
            active.Add(new ActiveConstraint.Fixation(root.Id, _context.RootVersions[root.Id], FixedVersionKind.Root));
            active.AddRange(_context.Requirements.GetUserConstraints(root.Id).Select(static constraint => new ActiveConstraint.User(constraint)));
        }

        foreach (var constraint in _context.Requirements.Constraints.Where(constraint => state.IsReached(constraint.Id)))
        {
            active.Add(new ActiveConstraint.User(new VersionConstraint(constraint.Id, constraint.Range, new ConstraintSource.FromRequirements(RequirementsSection.Constraints))));
        }

        foreach (var edge in edges)
        {
            active.Add(new ActiveConstraint.Dependency(new VersionConstraint(edge.Dependency.Id, edge.Dependency.Range, new ConstraintSource.FromDependency(edge.Parent))));
        }

        // Объясняющий проход — до нарушений: найденная в нём неполнота решает, доказаны ли конфликты. Для каждого узла —
        // факты его версии, для естественного — почему не более низкие версии (факты о версиях строго ниже выбранной),
        // для неразрешённого — весь его диапазон; неполнота, способная изменить выбор в циклической системе (версии выше
        // выбранных), — из перебора.
        var explanations = new Dictionary<PackageId, SelectionResult>();
        foreach (var (id, version) in state.Versioned)
        {
            var versionFacts = _context.Catalog.Version(id, version);
            log.Version(versionFacts, _context.Target);
            if (_context.IsFixed(id))
            {
                // Версия root/pin не подтверждена ни в одном собранном источнике: её нет ни в одном собранном индексе
                // либо она есть, но подтверждённо недоступна или не проверена там, где есть. Пока хоть один применимый
                // источник неполон, в его несобранных данных та же версия может быть доступна (ТЗ §9.4 п. 5): её
                // недоступность во всех разрешённых источниках не доказана, и неполнота источников адресуется циклу
                // «собрать недостающее», как любая блокирующая неполнота. Подтверждённая в каком-либо источнике версия
                // от пробелов прочих источников не зависит; конфликт источников — факт об уже собранных данных.
                var package = _context.Catalog.Facts(id);
                if (versionFacts.Selected is null && !versionFacts.HasSourceConflict && package.HasSourceGaps)
                {
                    foreach (var gap in package.Gaps)
                    {
                        log.Gap(CandidateSelection.SourceGapFact(id, gap));
                    }
                }

                continue;
            }

            explanations[id] = _context.Selection.Select(id, DomainRequest.Of(NaturalIteration.IncomingConstraints(incoming, id)), RangeUsage.Dependency, version, false, _context.CancellationToken);
            log.Explanation(explanations[id]);
        }

        foreach (var id in state.Unresolved)
        {
            explanations[id] = _context.Selection.Select(id, DomainRequest.Of(NaturalIteration.IncomingConstraints(incoming, id)), RangeUsage.Dependency, null, false, _context.CancellationToken);
            log.Explanation(explanations[id]);
        }

        foreach (var gap in blockingIncompleteness ?? [])
        {
            log.Gap(gap);
        }

        // Пока в объяснении есть блокирующая неполнота, ни один конфликт не доказан (ТЗ §9.5): в возможном мире, где
        // недостающие данные на месте, выбор и граф могли бы быть другими. Неподтверждённая доступность версии ниже
        // выбранной меняет выбор и в ациклической системе; версия выше выбранной — только в циклической, и её вносит
        // перебор (provenConflicts). Когда поиск задачи 3 знает о блокирующей неполноте извне, конфликты не доказаны
        // и без собственной неполноты результата (forceUnproven); когда же поиск установил, что вся собственная
        // блокирующая неполнота результата относится к пакетам, не способным изменить граф этого состояния, конфликты
        // доказаны и при ней (forceProven) — ответственность на поиске, публичный путь его не задаёт.
        var conflictsProven = provenConflicts && (forceProven || !log.HasBlockingGap) && !forceUnproven;

        foreach (var (id, version) in state.Versioned)
        {
            var versionFacts = _context.Catalog.Version(id, version);
            if (_context.IsFixed(id))
            {
                if (_context.Pins.TryGetValue(id, out var pin))
                {
                    active.Add(new ActiveConstraint.Fixation(id, pin, FixedVersionKind.Pin));
                }

                // Источник метаданных фиксированной версии: выбранный по политике, иначе первый с найденными метаданными.
                if (versionFacts.Representative?.Found is { } fixedMetadata)
                {
                    nodes.Add(new ResolvedPackage(fixedMetadata, versionFacts.Representative.Availability));
                }
                else
                {
                    missing.Add(id);
                    violations.Add(FixedUnresolved(id, version, versionFacts, rootsOf.GetValueOrDefault(id) ?? [], forceUnproven));
                }

                continue;
            }

            // Естественный узел: версия пригодна, источник — выбранный по политике.
            if (versionFacts.Selected?.Found is not { } metadata)
            {
                continue;
            }

            nodes.Add(new ResolvedPackage(metadata, versionFacts.Selected.Availability));
        }

        // Достижим, но пригодной версии в пересечении входящих диапазонов нет: причина — диагностика нарушения.
        foreach (var id in state.Unresolved)
        {
            var constraints = NaturalIteration.IncomingConstraints(incoming, id);
            var selection = explanations[id];
            missing.Add(id);
            var info = selection.Exhaustion
                ?? new ExhaustionInfo(
                    CandidateExhaustionKind.IncompleteMetadata,
                    "В пересечении входящих диапазонов нет подтверждённой версии",
                    false,
                    DomainRequest.Of(constraints),
                    SolverText.OrderConstraints(constraints),
                    null);
            if (!conflictsProven && info.Proven)
            {
                info = info.AsUnproven();
            }

            var fact = info.ToFact(_context.Target, id, Fixations(ParentIds(constraints)), rootsOf.GetValueOrDefault(id) ?? []);
            var ordered = SolverText.OrderConstraints(constraints);
            violations.Add(new TaggedViolation(
                new RuleViolation(
                    GraphRule.OneVersionPerReachablePackage,
                    ViolationKind.DependencyTargetMissing,
                    ordered,
                    id,
                    fact.ToDiagnostic(_context.Target, DiagnosticSeverity.Error, ordered),
                    fact.Message),
                fact));
        }

        var graph = new ResolutionGraph(nodes);
        // Какая группа применена к каждому узлу; группа, полученная не как ближайшая совместимая (fallback .NET
        // Framework или отсутствие), — предупреждение: у версии нет группы для целевого TFM (ТЗ §10.3).
        var selections = nodes.Select(node => (Node: node, Selection: ApplicableGroupSelector.Select(node.Metadata, _context.Target))).ToList();
        IReadOnlyList<AppliedGroup> applicableGroups = [.. selections.Select(static item => new AppliedGroup(item.Node.Id, item.Node.Version, item.Selection))];
        log.MissingGroups(selections, _context.Target);
        var validated = new GraphValidator(_context, _snapshot, conflictsProven).Validate(graph);

        // Пакет без узла уже объяснён выше (причина пустого домена или непригодная фиксированная версия) с теми же
        // ограничениями и источниками; структурные нарушения «узла нет», «ребро без цели» и «входные диапазоны не
        // пересекаются» для него не дублируются — они описывают тот же дефект.
        violations.AddRange(validated.Violations.Where(item =>
            item.Violation.Kind is not (ViolationKind.DependencyTargetMissing or ViolationKind.RootMissing or ViolationKind.IncomingRangesConflict)
            || item.Violation.Package is not { } package
            || !missing.Contains(package)));
        log.Info(validated.InfoDiagnostics);

        IReadOnlyList<ConstraintEvaluation> evaluations =
        [
            .. _context.Requirements.Roots.Where(static root => root.HasConstraint).Select(root => Evaluate(state, root.Id, root.ConstraintRange!)),
            .. _context.Requirements.Constraints.Select(constraint => Evaluate(state, constraint.Id, constraint.Range)),
        ];

        IReadOnlyList<PackageId> unreachablePins = [.. _context.Pins.Keys.Where(id => !state.IsReached(id)).Order(Comparer<PackageId>.Default)];
        var (diagnostics, incompleteness, exclusions) = Merge(violations, log);

        return new ResolutionResult(
            new ResolutionOutcome.Converged(),
            graph,
            Order(violations),
            Order(active),
            applicableGroups,
            evaluations,
            diagnostics,
            incompleteness,
            exclusions,
            unreachablePins,
            [.. validated.Cycles.Select(static cycle => cycle.Members)],
            iterations,
            probes);
    }

    /// <summary>
    /// Результат без графа: исход, его диагностика и объяснение всех затронутых ID обеих фаз.
    /// </summary>
    /// <param name="blocking">
    /// Неполнота, блокировавшая доказательство, для исходов после исчерпанного перебора: у
    /// <see cref="ResolutionOutcome.NoFixedPoint"/> она пуста, у <see cref="ResolutionOutcome.Inconclusive"/> — то, что
    /// не позволило доказать отсутствие графа. При заданном списке в <see cref="ResolutionResult.Incompleteness"/>
    /// входят только эти факты и неподтверждённая совместимость (оговорка, не препятствие); прочая неполнота затронутых
    /// ID — чужие версии root, перекрытые пригодными нижними версии — выбор использовать не может, поэтому остаётся
    /// предупреждением в <see cref="ResolutionResult.Diagnostics"/>, но не адресом для сбора. <see langword="null"/> —
    /// остановка по пределу, где ничего не доказано: сообщается вся неполнота затронутых ID.
    /// </param>
    public ResolutionResult WithoutGraph(ResolutionOutcome outcome, Diagnostic outcomeDiagnostic, int iterations, int probes, IReadOnlyList<IncompletenessFact>? blocking = null)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(outcomeDiagnostic);

        var log = new FactLog();
        HashSet<DiagnosticFact>? affecting = blocking is null ? null : [.. blocking.Select(static gap => gap.Fact)];
        bool Affects(IncompletenessFact gap) =>
            affecting is null || gap.Kind == IncompletenessKind.CompatibilityUnverified || affecting.Contains(gap.Fact);

        // Блокировавшая неполнота входит в результат, даже если очередной проход по затронутым ID её не встретит.
        foreach (var gap in blocking ?? [])
        {
            log.Gap(gap);
        }

        foreach (var id in _context.Touched)
        {
            var package = _context.Catalog.Facts(id);
            foreach (var gap in package.Gaps)
            {
                var fact = CandidateSelection.SourceGapFact(id, gap);
                if (Affects(fact))
                {
                    log.Gap(fact);
                }
                else
                {
                    log.Warning(fact.Fact);
                }
            }

            foreach (var version in package.Versions)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                log.Version(_context.Catalog.Version(id, version), _context.Target, Affects);
            }
        }

        log.Info([outcomeDiagnostic]);
        var (diagnostics, incompleteness, exclusions) = Merge([], log);
        return new ResolutionResult(outcome, null, [], [], [], [], diagnostics, incompleteness, exclusions, [], [], iterations, probes);
    }

    // Правило 1: версия root или pin не представима — её нет ни в одном индексе, метаданных нет нигде либо они
    // противоречат друг другу в разных источниках.
    private TaggedViolation FixedUnresolved(PackageId id, PackageVersion version, VersionFacts facts, IReadOnlyList<PackageId> affectedRoots, bool forceUnproven)
    {
        var kind = _context.FixedKindOf(id)!.Value;
        IReadOnlyList<VersionConstraint> user = [];
        if (kind == FixedVersionKind.Root)
        {
            user = _context.Requirements.GetUserConstraints(id).Take(1).ToList();
        }
        var ordered = SolverText.OrderConstraints(user);
        var fixations = new[] { new ActiveConstraint.Fixation(id, version, kind) };
        var package = _context.Catalog.Facts(id);

        // Доказанные ветви (конфликт источников; версии нет ни в одном источнике при полных индексах) не зависят от
        // метаданных других пакетов и не переводятся в «не подтверждено» блокирующей неполнотой результата — только
        // явному требованию поиска (forceUnproven: неполнота, блокирующая доказательство, найдена вне этого состояния).
        DiagnosticFact fact;
        if (facts.Exclusions.FirstOrDefault(static exclusion => exclusion.Code == DiagnosticCode.SourceConflict) is { } conflict)
        {
            // Без политики приоритета источник версии не выбирается, а от него зависят рёбра графа: узел не строится,
            // конфликт — доказанная причина (данные источников расходятся).
            fact = new DiagnosticFact(
                DiagnosticCode.SourceConflict,
                SolverText.ConflictMessage(
                    _context.Target,
                    $"Метаданные версии {id} {version} в источниках {conflict.Detail} расходятся — выбор источника неоднозначен",
                    ordered,
                    fixations,
                    affectedRoots,
                    proven: !forceUnproven),
                Package: id,
                Detail: conflict.Detail);
        }
        else if (facts.IsListedNowhere && !package.HasSourceGaps)
        {
            var where = package.HasNoApplicableSources ? "ни в одном применимом источнике (source mapping)" : "ни в одном разрешённом источнике";
            fact = new DiagnosticFact(
                DiagnosticCode.NoCandidateInRange,
                SolverText.ConflictMessage(_context.Target, $"Версии {id} {version} нет {where}", ordered, fixations, affectedRoots, proven: !forceUnproven),
                Package: id);
        }
        else
        {
            var primary = facts.Gaps.Select(static gap => gap.Fact).FirstOrDefault()
                ?? package.Gaps.Select(gap => CandidateSelection.SourceGapFact(id, gap).Fact).FirstOrDefault();
            var verdict = primary is null
                ? $"Метаданные версии {id} {version} неизвестны"
                : $"Метаданные версии {id} {version} отсутствуют ({primary.MetadataReason})";
            fact = new DiagnosticFact(
                DiagnosticCode.MetadataMissing,
                SolverText.ConflictMessage(_context.Target, verdict, ordered, fixations, affectedRoots, proven: false),
                Package: id,
                Version: primary?.Version,
                Source: primary?.Source,
                Availability: primary?.Availability,
                MetadataReason: primary?.MetadataReason,
                Detail: primary?.Detail);
        }

        return new TaggedViolation(
            new RuleViolation(GraphRule.OneVersionPerReachablePackage, ViolationKind.FixedVersionUnresolved, ordered, id, fact.ToDiagnostic(_context.Target, DiagnosticSeverity.Error, ordered), fact.Message),
            fact);
    }

    // Оценка условного ограничения считается после выбора версии и в выбор не вмешивается.
    private ConstraintEvaluation Evaluate(ResolutionState state, PackageId id, PackageVersionRange range)
    {
        var constraint = new VersionConstraint(id, range, new ConstraintSource.FromRequirements(RequirementsSection.Constraints));
        if (!state.IsReached(id))
        {
            return new ConstraintEvaluation(constraint, ConstraintStatus.Absent, null);
        }

        if (_context.Pins.TryGetValue(id, out var pin))
        {
            return new ConstraintEvaluation(constraint, range.SatisfiesAsRoot(pin, _context.Policy) ? ConstraintStatus.Pinned : ConstraintStatus.Conflict, pin);
        }

        return state.TryGetVersion(id, out var version) && range.SatisfiesAsRoot(version, _context.Policy)
            ? new ConstraintEvaluation(constraint, ConstraintStatus.Satisfied, version)
            : new ConstraintEvaluation(constraint, ConstraintStatus.Conflict, state.VersionOrIdle(id));
    }

    private IReadOnlyList<ActiveConstraint.Fixation> Fixations(IEnumerable<PackageId> ids) =>
        [.. ids.Where(_context.IsFixed).Distinct().Order(Comparer<PackageId>.Default).Select(id => new ActiveConstraint.Fixation(id, _context.RootVersions.GetValueOrDefault(id) ?? _context.Pins[id], _context.FixedKindOf(id)!.Value))];

    private sealed class ViolationOrder : IComparer<RuleViolation>
    {
        public static ViolationOrder Instance { get; } = new();

        public int Compare(RuleViolation? left, RuleViolation? right)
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
            return byKind != 0 ? byKind : Comparer<PackageId>.Default.Compare(left.Package, right.Package);
        }
    }

    private static IEnumerable<PackageId> ParentIds(IEnumerable<VersionConstraint> constraints) =>
        constraints.Select(static constraint => constraint.Source).OfType<ConstraintSource.FromDependency>().Select(static dependency => dependency.Parent.Id);

    private static IReadOnlyList<RuleViolation> Order(IEnumerable<TaggedViolation> violations) =>
        [.. violations.Select(static item => item.Violation).OrderBy(static violation => violation, ViolationOrder.Instance)];

    private static IReadOnlyList<ActiveConstraint> Order(IEnumerable<ActiveConstraint> active) =>
        [.. active
            .OrderBy(static constraint => constraint.TargetId, Comparer<PackageId>.Default)
            .ThenBy(static constraint => constraint, ActiveConstraintOrder.Instance)];

    private (IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<IncompletenessItem> Incompleteness, IReadOnlyList<Diagnostic> Exclusions) Merge(
        IReadOnlyList<TaggedViolation> violations,
        FactLog log)
    {
        var merged = new List<Diagnostic>();
        var positions = new Dictionary<DiagnosticKey, int>();

        void Add(Diagnostic diagnostic)
        {
            if (positions.TryGetValue(DiagnosticKey.Of(diagnostic), out var existing))
            {
                if (diagnostic.Severity > merged[existing].Severity)
                {
                    merged[existing] = diagnostic;
                }

                return;
            }

            positions[DiagnosticKey.Of(diagnostic)] = merged.Count;
            merged.Add(diagnostic);
        }

        foreach (var diagnostic in violations.Select(static item => item.Violation.Diagnostic).OfType<Diagnostic>())
        {
            Add(diagnostic);
        }

        foreach (var info in log.Infos)
        {
            Add(info);
        }

        var kinds = new Dictionary<DiagnosticKey, IncompletenessKind>();
        var exclusionKeys = new HashSet<DiagnosticKey>();
        foreach (var fact in log.Warnings)
        {
            var diagnostic = fact.ToDiagnostic(_context.Target, DiagnosticSeverity.Warning);
            Add(diagnostic);
            if (log.GapKinds.TryGetValue(fact, out var kind))
            {
                kinds.TryAdd(DiagnosticKey.Of(diagnostic), kind);
            }

            if (log.ExclusionFacts.Contains(fact))
            {
                exclusionKeys.Add(DiagnosticKey.Of(diagnostic));
            }
        }

        merged.Sort(SolverText.Compare);
        IReadOnlyList<Diagnostic> diagnostics = merged;
        IReadOnlyList<IncompletenessItem> incompleteness = [.. merged.Where(diagnostic => kinds.ContainsKey(DiagnosticKey.Of(diagnostic))).Select(diagnostic => new IncompletenessItem(kinds[DiagnosticKey.Of(diagnostic)], diagnostic))];
        IReadOnlyList<Diagnostic> exclusions = [.. merged.Where(diagnostic => exclusionKeys.Contains(DiagnosticKey.Of(diagnostic)))];
        return (diagnostics, incompleteness, exclusions);
    }

    private sealed class ActiveConstraintOrder : IComparer<ActiveConstraint>
    {
        public static ActiveConstraintOrder Instance { get; } = new();

        public int Compare(ActiveConstraint? left, ActiveConstraint? right)
        {
            if (left is null || right is null)
            {
                return left is null ? (right is null ? 0 : -1) : 1;
            }

            var byKind = Rank(left).CompareTo(Rank(right));
            if (byKind != 0)
            {
                return byKind;
            }

            return left switch
            {
                ActiveConstraint.User user when right is ActiveConstraint.User otherUser => string.Compare(user.Constraint.Source.ToString(), otherUser.Constraint.Source.ToString(), StringComparison.Ordinal),
                ActiveConstraint.Dependency dependency when right is ActiveConstraint.Dependency otherDependency => string.Compare(dependency.Constraint.Source.ToString(), otherDependency.Constraint.Source.ToString(), StringComparison.Ordinal),
                _ => string.Compare(left.Range.ToString(), right.Range.ToString(), StringComparison.Ordinal),
            };
        }

        private static int Rank(ActiveConstraint constraint) => constraint switch
        {
            ActiveConstraint.Fixation => 0,
            ActiveConstraint.User => 1,
            _ => 2,
        };
    }

    /// <summary>Адрес факта без серьёзности и ограничений: по нему одна и та же причина встречается один раз.</summary>
    private readonly record struct DiagnosticKey(
        DiagnosticCode Code,
        PackageId? Package,
        SourcedPackageIdentity? Version,
        PackageSource? Source,
        DownloadAvailability? Availability,
        MetadataUnavailableReason? MetadataReason,
        string? Detail,
        string Message)
    {
        public static DiagnosticKey Of(Diagnostic diagnostic) =>
            new(diagnostic.Code, diagnostic.Package, diagnostic.Version, diagnostic.Source, diagnostic.Availability, diagnostic.MetadataReason, diagnostic.Detail, diagnostic.Message);
    }

    /// <summary>Факты explain-прохода: подтверждённые исключения, неполнота и информационные сообщения.</summary>
    private sealed class FactLog
    {
        private readonly Dictionary<DiagnosticFact, IncompletenessKind> _gapKinds = [];
        private readonly HashSet<DiagnosticFact> _exclusionFacts = [];
        private readonly HashSet<DiagnosticFact> _seen = [];
        private readonly List<DiagnosticFact> _warnings = [];

        public List<Diagnostic> Infos { get; } = [];

        public IReadOnlyList<DiagnosticFact> Warnings => _warnings;

        public IReadOnlyDictionary<DiagnosticFact, IncompletenessKind> GapKinds => _gapKinds;

        /// <summary>Есть ли неполнота, блокирующая доказательство (всё, кроме неподтверждённой совместимости).</summary>
        public bool HasBlockingGap => _gapKinds.Values.Any(static kind => kind != IncompletenessKind.CompatibilityUnverified);

        /// <summary>Факт как предупреждение без адреса неполноты: сообщается, но не входит в Incompleteness.</summary>
        public void Warning(DiagnosticFact fact) => Add(fact, null, isExclusion: false);

        public IReadOnlySet<DiagnosticFact> ExclusionFacts => _exclusionFacts;

        public void Gap(IncompletenessFact gap) => Add(gap.Fact, gap.Kind, isExclusion: false);

        /// <param name="affects">
        /// Какая неполнота версии влияет на результат; <see langword="null"/> — вся. Остальное — предупреждение без адреса.
        /// </param>
        public void Version(VersionFacts facts, NuGetFramework target, Func<IncompletenessFact, bool>? affects = null)
        {
            foreach (var exclusion in facts.Exclusions)
            {
                Add(exclusion, null, isExclusion: true);
            }

            foreach (var gap in facts.Gaps)
            {
                Add(gap.Fact, affects is null || affects(gap) ? gap.Kind : null, isExclusion: false);
            }

            if (facts.HasInfoNoAssets)
            {
                Infos.Add(new DiagnosticFact(
                    DiagnosticCode.CompatibilityUnverified,
                    $"Версия {facts.Id} {facts.Version} не содержит lib/ref assets (meta-пакет): совместимость с {SolverText.Tfm(target)} проверяется финальным restore.",
                    Version: facts.Selected?.Identity).ToDiagnostic(target, DiagnosticSeverity.Info));
            }
        }

        public void Explanation(SelectionResult selection)
        {
            foreach (var exclusion in selection.Exclusions)
            {
                Add(exclusion, null, isExclusion: true);
            }

            foreach (var gap in selection.Incompleteness)
            {
                Add(gap.Fact, gap.Kind, isExclusion: false);
            }
        }

        /// <summary>
        /// Узлы, чья применимая группа получена не как ближайшая совместимая: fallback .NET Framework или отсутствие
        /// группы — <see cref="DiagnosticCode.DependencyGroupMissing"/> (Warning; ТЗ §10.3).
        /// </summary>
        public void MissingGroups(IEnumerable<(ResolvedPackage Node, GroupSelection Selection)> applied, NuGetFramework target)
        {
            foreach (var (node, selection) in applied.Where(static item => item.Selection.Origin != GroupOrigin.Nearest))
            {
                var text = selection.Origin == GroupOrigin.FrameworkFallback
                    ? $"У версии {node.Id} {node.Version} нет dependency group, совместимой с {SolverText.Tfm(target)}: применена группа .NET Framework {FrameworkOf(selection.Group)} (fallback по правилу NuGet)."
                    : $"У версии {node.Id} {node.Version} нет dependency group, совместимой с {SolverText.Tfm(target)}, и нет fallback-группы .NET Framework: зависимости версии не применяются.";
                Add(new DiagnosticFact(DiagnosticCode.DependencyGroupMissing, text, Version: node.Identity), null, isExclusion: false);
            }

            static string FrameworkOf(ApplicableDependencyGroup group) => group switch
            {
                ApplicableDependencyGroup.WithDependencies withDependencies => withDependencies.Framework.GetShortFolderName(),
                ApplicableDependencyGroup.Empty empty => empty.Framework.GetShortFolderName(),
                _ => string.Empty,
            };
        }

        public void Info(IEnumerable<Diagnostic> infos) => Infos.AddRange(infos);

        private void Add(DiagnosticFact fact, IncompletenessKind? kind, bool isExclusion)
        {
            if (_seen.Add(fact))
            {
                _warnings.Add(fact);
            }

            if (kind is { } value)
            {
                _gapKinds.TryAdd(fact, value);
            }

            if (isExclusion)
            {
                _exclusionFacts.Add(fact);
            }
        }
    }
}
