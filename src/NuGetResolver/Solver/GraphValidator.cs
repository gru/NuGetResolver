using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Нарушение с фактом, из которого построена его диагностика (для дедупликации при сборке результата).</summary>
internal sealed record TaggedViolation(RuleViolation Violation, DiagnosticFact? Fact);

/// <summary>Результат проверки графа валидатором: нарушения, информационные диагностики и циклы.</summary>
internal sealed class ValidatedGraph
{
    public required IReadOnlyList<TaggedViolation> Violations { get; init; }

    /// <summary>Диагностики без нарушения: циклы, которые restore принимает.</summary>
    public required IReadOnlyList<Diagnostic> InfoDiagnostics { get; init; }

    public required IReadOnlyList<DependencyCycle> Cycles { get; init; }

    public bool IsValid => Violations.Count == 0;
}

/// <summary>Одно ребро графа: родитель и зависимость применимой группы его версии.</summary>
internal readonly record struct GraphEdge(ResolvedPackage Parent, PackageDependency Dependency);

/// <summary>
/// Валидатор графа по правилам §6.1 (задача 2, п. 6). Рёбра выводятся из метаданных узлов выбором применимой
/// группы, поэтому «забыть» ребро нельзя; для явно заданного графа метаданные узлов, как и записи доступности,
/// сверяются с snapshot — подменённый узел даёт нарушение правила 5. Работает и по построенному графу, и по явно
/// заданному: каждое правило нарушается напрямую негативным тестом.
/// </summary>
internal sealed class GraphValidator
{
    private readonly ResolverContext _context;
    private readonly IMetadataSnapshot _snapshot;
    private readonly bool _provenConflicts;
    private readonly List<TaggedViolation> _violations = [];
    private readonly List<Diagnostic> _infos = [];
    private Dictionary<PackageId, ResolvedPackage> _nodes = [];

    /// <param name="context">Контекст вызова.</param>
    /// <param name="snapshot">Snapshot для перечитывания доступности и метаданных узлов.</param>
    /// <param name="provenConflicts">
    /// Конфликты доказаны (итог «Разрешение невозможно»); <see langword="false"/> — когда среди затронутых ID есть
    /// неполнота, способная изменить выбор: итог «Разрешение не подтверждено из-за неполноты метаданных».
    /// </param>
    public GraphValidator(ResolverContext context, IMetadataSnapshot snapshot, bool provenConflicts = true)
    {
        _context = context;
        _snapshot = snapshot;
        _provenConflicts = provenConflicts;
    }

    /// <summary>Проверяет граф по правилам 1–7.</summary>
    public ValidatedGraph Validate(ResolutionGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        _violations.Clear();
        _infos.Clear();

        var byId = new Dictionary<PackageId, List<ResolvedPackage>>();
        foreach (var node in graph.Packages)
        {
            if (!byId.TryGetValue(node.Id, out var list))
            {
                list = [];
                byId[node.Id] = list;
            }

            list.Add(node);
        }

        // При дубле ID дальнейшие правила проверяются по первому узлу: сам дубль — уже нарушение правила 1.
        var nodes = byId.ToDictionary(static pair => pair.Key, static pair => pair.Value[0]);
        _nodes = nodes;

        var edges = new List<GraphEdge>();
        foreach (var node in nodes.Values)
        {
            var selection = ApplicableGroupSelector.Select(node.Metadata, _context.Target);
            switch (selection.Group)
            {
                case ApplicableDependencyGroup.Unknown unknown:
                    Add(GraphRule.DownloadableAndCompatible, ViolationKind.DependencyGroupUnverified, [], node.Id, new DiagnosticFact(
                        DiagnosticCode.MetadataMissing,
                        $"Зависимости версии {node.Id} {node.Version} неизвестны ({unknown.Reason}): применимую группу проверить нельзя.",
                        Version: node.Identity,
                        MetadataReason: unknown.Reason,
                        Detail: unknown.Detail));
                    break;

                case ApplicableDependencyGroup.WithDependencies withDependencies:
                    edges.AddRange(withDependencies.Dependencies.Select(dependency => new GraphEdge(node, SpelledAsTarget(dependency))));
                    break;
            }
        }

        var incoming = edges
            .GroupBy(static edge => edge.Dependency.Id)
            .ToDictionary(static group => group.Key, static group => (IReadOnlyList<GraphEdge>)[.. group]);
        var rootsOf = RootsReaching(nodes, edges);
        var successors = edges
            .GroupBy(static edge => edge.Parent.Id)
            .ToDictionary(static group => group.Key, static group => (IReadOnlyList<PackageId>)[.. group.Select(static edge => edge.Dependency.Id).Distinct()]);
        IReadOnlyList<PackageId> vertices = [.. nodes.Keys.Order(Comparer<PackageId>.Default)];
        var cycles = CycleDetector.FindCycles(_context, vertices, successors).Cycles;

        ValidateUniqueness(byId);
        ValidateTargets(nodes, incoming);
        ValidateFixedVersions(nodes);
        ValidateRootRanges(nodes);
        ValidatePrereleasePolicy(nodes);
        ValidateConstraints(nodes, incoming, rootsOf);
        ValidateDependencyRanges(nodes, incoming, rootsOf);
        ValidateDownloadabilityAndCompatibility(nodes);
        ValidateReachability(nodes, rootsOf);
        ValidateNoBypass(nodes, incoming, edges, rootsOf, cycles);

        return new ValidatedGraph
        {
            Violations = [.. _violations.OrderBy(static item => item, ViolationOrder.Instance)],
            InfoDiagnostics = [.. _infos],
            Cycles = cycles,
        };
    }

    // Правило 1: одна версия на достижимый ID.
    private void ValidateUniqueness(Dictionary<PackageId, List<ResolvedPackage>> byId)
    {
        foreach (var (id, list) in byId.Where(static pair => pair.Value.Count > 1).OrderBy(static pair => pair.Key, Comparer<PackageId>.Default))
        {
            Add(GraphRule.OneVersionPerReachablePackage, ViolationKind.DuplicatePackageVersion, [], id, null,
                $"Пакет {id} входит в граф более одного раза: версии {string.Join(", ", list.Select(static node => node.Version.ToString()))}.");
        }
    }

    // Правило 1: у каждого ребра есть узел-цель.
    private void ValidateTargets(Dictionary<PackageId, ResolvedPackage> nodes, Dictionary<PackageId, IReadOnlyList<GraphEdge>> incoming)
    {
        foreach (var (id, edges) in incoming.Where(pair => !nodes.ContainsKey(pair.Key)).OrderBy(static pair => pair.Key, Comparer<PackageId>.Default))
        {
            var parents = string.Join(", ", edges.Select(static edge => edge.Parent.Identity.Id).Distinct().Order(Comparer<PackageId>.Default));
            Add(GraphRule.OneVersionPerReachablePackage, ViolationKind.DependencyTargetMissing, EdgeConstraints(edges), id, null,
                $"Пакет {id} нужен версиям {parents}, но в графе его нет.");
        }
    }

    // Правило 1: root и pin представлены именно заданной версией.
    private void ValidateFixedVersions(Dictionary<PackageId, ResolvedPackage> nodes)
    {
        foreach (var root in _context.Requirements.Roots)
        {
            if (!nodes.TryGetValue(root.Id, out var node))
            {
                Add(GraphRule.OneVersionPerReachablePackage, ViolationKind.RootMissing, _context.Requirements.GetUserConstraints(root.Id), root.Id, null,
                    $"У root {root.Id} нет узла в графе.");
                continue;
            }

            if (!node.Version.Equals(_context.RootVersions[root.Id]))
            {
                Add(GraphRule.OneVersionPerReachablePackage, ViolationKind.FixedVersionMismatch, [], root.Id, null,
                    $"Root {root.Id} зафиксирован на версии {_context.RootVersions[root.Id]}, в графе — {node.Version}.");
            }
        }

        foreach (var (id, version) in _context.Pins)
        {
            if (nodes.TryGetValue(id, out var node) && !node.Version.Equals(version))
            {
                Add(GraphRule.OneVersionPerReachablePackage, ViolationKind.FixedVersionMismatch, [], id, null,
                    $"Pin {id} зафиксирован на версии {version}, в графе — {node.Version}.");
            }
        }
    }

    // Правило 2: диапазоны roots.
    private void ValidateRootRanges(Dictionary<PackageId, ResolvedPackage> nodes)
    {
        foreach (var root in _context.Requirements.Roots)
        {
            if (!nodes.TryGetValue(root.Id, out var node) || root.Range.SatisfiesAsRoot(node.Version, _context.Policy))
            {
                continue;
            }

            var user = new VersionConstraint(root.Id, root.Range, new ConstraintSource.FromRequirements(RequirementsSection.Packages));
            var code = node.Version.IsPrerelease && !_context.Policy.Allows(node.Version) ? DiagnosticCode.PrereleaseNotAllowed : DiagnosticCode.NoCandidateInRange;
            Add(GraphRule.RootRangesSatisfied, ViolationKind.RootRangeViolated, [user], root.Id, new DiagnosticFact(
                code,
                $"Версия {root.Id} {node.Version} не удовлетворяет диапазону {root.Range} из requirements.json (packages).",
                Package: root.Id,
                Version: node.Identity));
        }
    }

    // Правило 2: prerelease при запрещающей политике не выбирается никогда.
    private void ValidatePrereleasePolicy(Dictionary<PackageId, ResolvedPackage> nodes)
    {
        if (_context.Policy == PrereleasePolicy.Allowed)
        {
            return;
        }

        foreach (var node in nodes.Values.Where(static node => node.Version.IsPrerelease))
        {
            Add(GraphRule.RootRangesSatisfied, ViolationKind.PrereleaseNotAllowed, [], node.Id, new DiagnosticFact(
                DiagnosticCode.PrereleaseNotAllowed,
                $"Версия {node.Id} {node.Version} — prerelease, а политика allowPrerelease = false.",
                Version: node.Identity));
        }
    }

    // Правило 3: активные условные ограничения.
    private void ValidateConstraints(Dictionary<PackageId, ResolvedPackage> nodes, Dictionary<PackageId, IReadOnlyList<GraphEdge>> incoming, Dictionary<PackageId, IReadOnlyList<PackageId>> rootsOf)
    {
        foreach (var (id, node) in nodes)
        {
            if (!_context.Requirements.TryGetConstraint(id, out var range) || range.SatisfiesAsRoot(node.Version, _context.Policy))
            {
                continue;
            }

            var constraint = _context.Requirements.GetUserConstraints(id).First(static candidate => candidate.Source is ConstraintSource.FromRequirements { Section: RequirementsSection.Constraints });
            var edgesIn = incoming.GetValueOrDefault(id) ?? [];
            var constraints = SolverText.OrderConstraints([constraint, .. EdgeConstraints(edgesIn)]);
            AddConflict(GraphRule.ActiveConstraintsSatisfied, ViolationKind.ConstraintViolated, constraints, id, node.Identity,
                DiagnosticCode.NoCandidateInRange,
                // Структура §12 (план L): «Версия ID версия не удовлетворяет: нарушенный диапазон — источник».
                $"Версия {id} {node.Version} не удовлетворяет: {SolverText.ConstraintLine(constraint)}",
                [id, .. edgesIn.Select(static edge => edge.Parent.Identity.Id)],
                rootsOf.GetValueOrDefault(id) ?? []);
        }
    }

    // Правило 4: каждое ребро проверяется — ни одно не игнорируется, включая входящие в root и pin.
    private void ValidateDependencyRanges(Dictionary<PackageId, ResolvedPackage> nodes, Dictionary<PackageId, IReadOnlyList<GraphEdge>> incoming, Dictionary<PackageId, IReadOnlyList<PackageId>> rootsOf)
    {
        foreach (var (targetId, edges) in incoming)
        {
            if (!nodes.TryGetValue(targetId, out var target))
            {
                continue;
            }

            var isFixed = _context.IsFixed(targetId);
            foreach (var edge in edges)
            {
                // Для root и pin prerelease-политика к ребру не применяется: закреплённая версия задаёт сам пользователь
                // (правило 2 проверяет политику отдельно), ребро проверяется как в restore.
                var satisfied = isFixed ? edge.Dependency.Range.Satisfies(target.Version) : edge.Dependency.Range.SatisfiesAsDependency(target.Version, _context.Policy);
                if (satisfied)
                {
                    continue;
                }

                var constraint = ToConstraint(edge);
                var disjoint = edge.Dependency.Range.IntersectWith(PackageVersionRange.Exact(target.Version)) is null;
                var code = !disjoint && target.Version.IsPrerelease ? DiagnosticCode.PrereleaseNotAllowed : DiagnosticCode.NoIntersectingVersions;
                AddConflict(GraphRule.DependencyRangesSatisfied, ViolationKind.DependencyRangeViolated, [constraint], targetId, target.Identity, code,
                    disjoint
                        ? "Пересечение диапазонов пусто"
                        : $"Версия {targetId} {target.Version} не удовлетворяет диапазону (prerelease вне диапазона с prerelease-границей)",
                    [edge.Parent.Identity.Id, targetId],
                    rootsOf.GetValueOrDefault(targetId) ?? []);
            }
        }
    }

    // Правило 5: доступность и метаданные узла перечитываются из snapshot и сверяются с узлом; совместимость по assets;
    // группа известна.
    private void ValidateDownloadabilityAndCompatibility(Dictionary<PackageId, ResolvedPackage> nodes)
    {
        foreach (var node in nodes.Values)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            var actual = _snapshot.GetAvailability(node.Identity);
            if (!actual.Equals(node.Availability))
            {
                Add(GraphRule.DownloadableAndCompatible, ViolationKind.AvailabilityMismatch, [], node.Id, new DiagnosticFact(
                    actual.IsUnavailable ? DiagnosticCode.VersionUnavailable : DiagnosticCode.AvailabilityUnknown,
                    $"Запись доступности узла {node.Id} {node.Version} ({SolverText.AvailabilityText(node.Availability)}) не совпадает с snapshot для источника {node.Identity.Source.Name} ({SolverText.AvailabilityText(actual)}).",
                    Version: node.Identity,
                    Availability: actual));
                continue;
            }

            // Валидатор не доверяет и метаданным узла: рёбра выводятся из них, поэтому «забыть» ребро подменой узла нельзя.
            // Сравнение — то же, что для одной версии в разных feeds; записи метаданных в snapshot нет — уже названо
            // проверкой доступности (не подтверждена).
            if (_snapshot.GetVersionMetadata(node.Identity) is PackageVersionMetadataState.Found recorded
                && !MetadataEquivalence.Same(node.Metadata, recorded.Metadata))
            {
                Add(GraphRule.DownloadableAndCompatible, ViolationKind.MetadataMismatch, [], node.Id, null,
                    $"Метаданные узла {node.Id} {node.Version} (dependency groups, assets) не совпадают с snapshot для источника {node.Identity.Source.Name}.");
            }

            if (actual.IsUnavailable)
            {
                Add(GraphRule.DownloadableAndCompatible, ViolationKind.VersionUnavailable, [], node.Id, new DiagnosticFact(
                    DiagnosticCode.VersionUnavailable,
                    $"Версия {node.Id} {node.Version} подтверждённо недоступна в источнике {node.Identity.Source.Name} ({SolverText.AvailabilityText(actual)}).",
                    Version: node.Identity,
                    Availability: actual));
                continue;
            }

            if (actual.IsUnknown)
            {
                Add(GraphRule.DownloadableAndCompatible, ViolationKind.DownloadNotConfirmed, [], node.Id, new DiagnosticFact(
                    DiagnosticCode.AvailabilityUnknown,
                    $"Доступность версии {node.Id} {node.Version} в источнике {node.Identity.Source.Name} не подтверждена ({SolverText.AvailabilityText(actual)}).",
                    Version: node.Identity,
                    Availability: actual));
                continue;
            }

            var assets = AssetCompatibility.Assess(node.Metadata.Assets, _context.Target);
            if (assets.IsIncompatible)
            {
                Add(GraphRule.DownloadableAndCompatible, ViolationKind.FrameworkIncompatible, [], node.Id, new DiagnosticFact(
                    DiagnosticCode.FrameworkIncompatible,
                    $"Версия {node.Id} {node.Version} несовместима с {SolverText.Tfm(_context.Target)}: поддерживает {SolverText.FrameworkList(assets.SupportedFrameworks)}.",
                    Version: node.Identity));
            }
        }
    }

    // Правило 6: только достижимые зависимости; pin не создаёт корневую зависимость.
    private void ValidateReachability(Dictionary<PackageId, ResolvedPackage> nodes, Dictionary<PackageId, IReadOnlyList<PackageId>> rootsOf)
    {
        foreach (var (id, node) in nodes)
        {
            if (rootsOf.TryGetValue(id, out var roots) && roots.Count > 0)
            {
                continue;
            }

            Add(GraphRule.OnlyReachableDependencies, ViolationKind.PackageUnreachable, [], id, null,
                _context.FixedKindOf(id) == FixedVersionKind.Pin
                    ? $"Pin {id} {node.Version} не достигается из roots: pin создаёт новую корневую зависимость."
                    : $"Узел {id} {node.Version} не достижим от roots по рёбрам графа.");
        }
    }

    // Правило 7: входные диапазоны попарно пересекаются; естественная версия минимальна; циклы, которые restore отклонит.
    private void ValidateNoBypass(Dictionary<PackageId, ResolvedPackage> nodes, Dictionary<PackageId, IReadOnlyList<GraphEdge>> incoming, List<GraphEdge> edges, Dictionary<PackageId, IReadOnlyList<PackageId>> rootsOf, IReadOnlyList<DependencyCycle> cycles)
    {
        // Входные диапазоны каждого пакета — узла или цели ребра без узла — попарно пересекаются.
        foreach (var id in incoming.Keys.Concat(nodes.Keys).Distinct().Order(Comparer<PackageId>.Default))
        {
            var all = SolverText.OrderConstraints([.. _context.Requirements.GetUserConstraints(id), .. EdgeConstraints(incoming.GetValueOrDefault(id) ?? [])]);
            for (var i = 0; i < all.Count; i++)
            {
                for (var j = i + 1; j < all.Count; j++)
                {
                    if (all[i].Range.IntersectWith(all[j].Range) is not null)
                    {
                        continue;
                    }

                    AddConflict(GraphRule.NoSilentConflictBypass, ViolationKind.IncomingRangesConflict, [all[i], all[j]], id, nodes.GetValueOrDefault(id)?.Identity,
                        DiagnosticCode.NoIntersectingVersions, "Пересечение диапазонов пусто",
                        ParentsOf([all[i], all[j]]),
                        rootsOf.GetValueOrDefault(id) ?? []);
                }
            }
        }

        foreach (var (id, node) in nodes)
        {
            var edgesIn = incoming.GetValueOrDefault(id) ?? [];
            if (!_context.IsFixed(id) && edgesIn.Count > 0)
            {
                var edgeConstraints = EdgeConstraints(edgesIn);
                var expected = _context.Selection.PickMinimum(id, edgeConstraints, _context.CancellationToken);
                if (expected is null || !expected.Equals(node.Version))
                {
                    Add(GraphRule.NoSilentConflictBypass, ViolationKind.NonMinimalNaturalVersion, edgeConstraints, id, null,
                        expected is null
                            ? $"Пакет {id} не имеет пригодной версии в пересечении входящих диапазонов, а в графе — {node.Version} без pin."
                            : $"Естественная версия {id} — {expected}, в графе {node.Version} без pin.");
                }
            }
        }

        foreach (var cycle in cycles)
        {
            var members = cycle.Members.ToHashSet();
            var constraints = SolverText.OrderConstraints(edges
                .Where(edge => members.Contains(edge.Parent.Id) && members.Contains(edge.Dependency.Id))
                .Select(ToConstraint));
            if (cycle.RestoreAccepts)
            {
                _infos.Add(new Diagnostic(DiagnosticSeverity.Info, DiagnosticCode.DependencyCycle,
                    $"Цикл зависимостей {cycle}: не менее двух членов закреплены как roots или pins — стандартный restore принимает такой цикл.",
                    constraints, cycle.Members[0], _context.Target));
                continue;
            }

            var why = cycle.IsSelfLoop
                ? "петля зависимости, стандартный restore отклоняет её (NU1108)"
                : "менее двух членов цикла закреплены как roots или pins, стандартный restore отклоняет его (NU1108)";
            Add(GraphRule.NoSilentConflictBypass, ViolationKind.DependencyCycleDetected, constraints, cycle.Members[0], new DiagnosticFact(
                DiagnosticCode.DependencyCycle,
                $"Обнаружен цикл зависимостей {cycle}: {why}.{Verdict()}",
                Package: cycle.Members[0]));
        }
    }

    // Итого конфликта — тот же, что у конфликта диапазонов (SolverText.ConflictMessage): доказанный отказ,
    // а при неполноте, способной изменить выбор, — «не подтверждено из-за неполноты»: в возможном мире, где недостающие
    // данные на месте, граф мог бы не содержать этого цикла (ТЗ §9.5).
    private string Verdict() =>
        _provenConflicts
            ? $"\nРазрешение невозможно для {SolverText.Tfm(_context.Target)}."
            : $"\nРазрешение не подтверждено из-за неполноты метаданных для {SolverText.Tfm(_context.Target)}.";

    // ID цели ребра — в написании узла графа (метаданные версии в feed), а для цели без узла — в написании индекса
    // пакета, если его факты уже читались; иначе — как записала зависимость. Без чтения snapshot: явный граф может
    // содержать цель, о которой поиск ничего не спрашивал.
    private PackageDependency SpelledAsTarget(PackageDependency dependency)
    {
        var target = _nodes.TryGetValue(dependency.Id, out var node) ? node.Id : _context.Catalog.FindCanonicalId(dependency.Id) ?? dependency.Id;
        return string.Equals(target.Value, dependency.Id.Value, StringComparison.Ordinal) ? dependency : new PackageDependency(target, dependency.Range, dependency.Framework);
    }

    /// <summary>Нарушение, текст которого совпадает с текстом его диагностики.</summary>
    private void Add(GraphRule rule, ViolationKind kind, IReadOnlyList<VersionConstraint> constraints, PackageId package, DiagnosticFact fact) =>
        Add(rule, kind, constraints, package, fact, fact.Message);

    private void Add(GraphRule rule, ViolationKind kind, IReadOnlyList<VersionConstraint> constraints, PackageId package, DiagnosticFact? fact, string message)
    {
        var ordered = SolverText.OrderConstraints(constraints);
        var diagnostic = fact?.ToDiagnostic(_context.Target, DiagnosticSeverity.Error, ordered);
        _violations.Add(new TaggedViolation(new RuleViolation(rule, kind, ordered, package, diagnostic, message), fact));
    }

    /// <summary>Нарушение-конфликт: текст нарушения и диагностики — сообщение по структуре §12.</summary>
    private void AddConflict(
        GraphRule rule,
        ViolationKind kind,
        IReadOnlyList<VersionConstraint> constraints,
        PackageId package,
        SourcedPackageIdentity? version,
        DiagnosticCode code,
        string verdict,
        IEnumerable<PackageId> fixedParents,
        IReadOnlyList<PackageId> affectedRoots)
    {
        var ordered = SolverText.OrderConstraints(constraints);
        // Затронутые roots — по ID, как в сообщении Resolve: порядок объявления требований на вывод не влияет.
        var message = SolverText.ConflictMessage(_context.Target, verdict, ordered, Fixations(fixedParents), [.. affectedRoots.Order(Comparer<PackageId>.Default)], proven: _provenConflicts);
        _violations.Add(new TaggedViolation(
            new RuleViolation(rule, kind, ordered, package, new DiagnosticFact(code, message, Package: package, Version: version).ToDiagnostic(_context.Target, DiagnosticSeverity.Error, ordered), message),
            null));
    }

    private IReadOnlyList<ActiveConstraint.Fixation> Fixations(IEnumerable<PackageId> ids) =>
        [.. ids.Where(_context.IsFixed).Distinct().Order(Comparer<PackageId>.Default).Select(id => new ActiveConstraint.Fixation(id, _context.RootVersions.GetValueOrDefault(id) ?? _context.Pins[id], _context.FixedKindOf(id)!.Value))];

    private static IEnumerable<PackageId> ParentsOf(VersionConstraint constraint) =>
        constraint.Source is ConstraintSource.FromDependency dependency ? [dependency.Parent.Id] : [];

    private static IEnumerable<PackageId> ParentsOf(IEnumerable<VersionConstraint> constraints) => constraints.SelectMany(ParentsOf);

    private static IReadOnlyList<VersionConstraint> EdgeConstraints(IEnumerable<GraphEdge> edges) =>
        [.. edges.Select(ToConstraint)];

    private static VersionConstraint ToConstraint(GraphEdge edge) =>
        new(edge.Dependency.Id, edge.Dependency.Range, new ConstraintSource.FromDependency(edge.Parent.Identity));

    /// <summary>Для каждого узла — roots, от которых он достижим по рёбрам графа (root достижим из самого себя).</summary>
    private Dictionary<PackageId, IReadOnlyList<PackageId>> RootsReaching(Dictionary<PackageId, ResolvedPackage> nodes, List<GraphEdge> edges)
    {
        var outgoing = edges.ToLookup(static edge => edge.Parent.Id);
        var reaching = new Dictionary<PackageId, List<PackageId>>();
        foreach (var root in _context.Requirements.Roots)
        {
            if (!nodes.ContainsKey(root.Id))
            {
                continue;
            }

            var seen = new HashSet<PackageId>();
            var queue = new Queue<PackageId>();
            queue.Enqueue(root.Id);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!seen.Add(current))
                {
                    continue;
                }

                foreach (var edge in outgoing[current])
                {
                    queue.Enqueue(edge.Dependency.Id);
                }
            }

            foreach (var reached in seen)
            {
                if (reaching.TryGetValue(reached, out var list))
                {
                    list.Add(root.Id);
                }
                else
                {
                    reaching[reached] = [root.Id];
                }
            }
        }

        return reaching.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<PackageId>)pair.Value);
    }

    private sealed class ViolationOrder : IComparer<TaggedViolation>
    {
        public static ViolationOrder Instance { get; } = new();

        public int Compare(TaggedViolation? left, TaggedViolation? right)
        {
            if (left is null || right is null)
            {
                return left is null ? (right is null ? 0 : -1) : 1;
            }

            var byRule = left.Violation.Rule.CompareTo(right.Violation.Rule);
            if (byRule != 0)
            {
                return byRule;
            }

            var byKind = left.Violation.Kind.CompareTo(right.Violation.Kind);
            return byKind != 0 ? byKind : Comparer<PackageId>.Default.Compare(left.Violation.Package, right.Violation.Package);
        }
    }
}
