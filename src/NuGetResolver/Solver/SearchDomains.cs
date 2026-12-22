using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Домен root: собственные диапазоны обеих секций, кандидаты <c>D(r)</c> (те же фильтры, что у естественного выбора)
/// и ранги свежести — пригодные версии по убыванию, индекс в списке — ранг (0 у самого свежего).
/// </summary>
internal sealed class RootDomain
{
    /// <summary>Требование root.</summary>
    public required RootRequirement Requirement { get; init; }

    /// <summary>Собственные диапазоны: из <c>packages</c> и, если ID есть в обеих секциях, из <c>constraints</c>.</summary>
    public required IReadOnlyList<PackageVersionRange> Own { get; init; }

    /// <summary>Внутренний результат выборки — причина пустого домена с возможностью непроверенного итога.</summary>
    public required SelectionResult Selection { get; init; }

    /// <summary>Кандидаты <c>D(r)</c>: пересечение диапазонов, политика prerelease, TFM, подтверждённая скачиваемость.</summary>
    public required CandidateSet Candidates { get; init; }

    /// <summary>Пригодные версии по убыванию — <c>Ranking(r)</c>.</summary>
    public required IReadOnlyList<PackageVersion> Ranking { get; init; }
}

/// <summary>Кандидат в pins: пакет потенциального графа состояния, домен «любая версия» и допускаемые в нём версии.</summary>
internal sealed class PinCandidate
{
    public PinCandidate(PackageId package, CandidateSet domain, IReadOnlyList<PackageVersion> admissible)
    {
        Package = package;
        Domain = domain;
        Admissible = admissible;
    }

    /// <summary>ID пакета — не root и не закреплён в состоянии.</summary>
    public PackageId Package { get; }

    /// <summary><c>A(p)</c>: «любая версия» с политикой prerelease, TFM и подтверждённой скачиваемостью.</summary>
    public CandidateSet Domain { get; }

    /// <summary>Версии домена, допускаемые в состоянии (фильтры а–г), по возрастанию.</summary>
    public IReadOnlyList<PackageVersion> Admissible { get; }
}

/// <summary>
/// Описание оцененного состояния: потенциальный граф пространства поиска, рёбра из фиксированных и «замороженных»
/// естественных родителей, кандидаты в pins и пакеты, к которым относится неполнота результата состояния. Из него
/// получаются дети состояния и блокирующая неполнота кандидатов в pins.
/// </summary>
/// <remarks>
/// Потенциальный граф поиска строится по версиям, способным войти в допустимое решение (см.
/// <see cref="SearchDomains.Describe"/>): версии, отсечённые пользовательским ограничением пакета или ребром
/// фиксированного пакета, в него не входят, и пакеты, достижимые только через них, сам поиск из snapshot не читает.
/// </remarks>
internal sealed class StateDescription
{
    private readonly Requirements _requirements;
    private readonly PrereleasePolicy _policy;
    private readonly IReadOnlySet<PackageId> _reached;
    private readonly IReadOnlySet<PackageId> _choiceRelevant;
    private readonly IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> _fixedEdges;
    private readonly IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> _frozenEdges;

    public StateDescription(
        Requirements requirements,
        PrereleasePolicy policy,
        bool hasGraph,
        IReadOnlySet<PackageId> reached,
        IReadOnlySet<PackageId> choiceRelevant,
        IReadOnlySet<PackageId> vertices,
        IReadOnlySet<PackageId> onCycle,
        IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> fixedEdges,
        IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> frozenEdges,
        IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> predecessors,
        IReadOnlyList<PinCandidate> candidates)
    {
        _requirements = requirements;
        _policy = policy;
        HasGraph = hasGraph;
        _reached = reached;
        _choiceRelevant = choiceRelevant;
        Vertices = vertices;
        OnCycle = onCycle;
        _fixedEdges = fixedEdges;
        _frozenEdges = frozenEdges;
        Predecessors = predecessors;
        Candidates = candidates;
    }

    /// <summary>Рёбра в цель из фиксированных пакетов графа (roots и достигнутые pins) с источниками.</summary>
    public IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> FixedEdges => _fixedEdges;

    /// <summary>Рёбра в цель из «замороженных» естественных родителей графа с источниками.</summary>
    public IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> FrozenEdges => _frozenEdges;

    /// <summary>Построен ли граф состояния (исход <see cref="ResolutionOutcome.Converged"/>).</summary>
    public bool HasGraph { get; }

    /// <summary>Вершины потенциального графа, достижимые от roots.</summary>
    public IReadOnlySet<PackageId> Vertices { get; }

    /// <summary>Вершины на цикле потенциального графа.</summary>
    public IReadOnlySet<PackageId> OnCycle { get; }

    /// <summary>Предки по потенциальным рёбрам: кто может зависеть от ID.</summary>
    public IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> Predecessors { get; }

    /// <summary>Кандидаты в pins — не-root и не закреплённые вершины, по возрастанию ID.</summary>
    public IReadOnlyList<PinCandidate> Candidates { get; }

    /// <summary>
    /// Достигнут ли пакет в состоянии: входит в граф либо достижим, но не разрешён (цель ребра достигнутого
    /// узла без пригодной версии). Пакет, которого в состоянии нет, появляется в продолжении только через pin-ы, и
    /// его неполнота как кандидата в pins записывается уже в том состоянии, где он достигнут. Без графа
    /// достижимость неизвестна: считается достигнутым — нижняя оценка неполноты получается слабее (меньше), но
    /// остаётся оценкой снизу.
    /// </summary>
    public bool IsReached(PackageId id) => !HasGraph || _reached.Contains(id);

    /// <summary>
    /// Относится ли неполнота результата состояния (объясняющий проход задачи 2) к данному состоянию: адрес пакета
    /// не задан, либо пакет достигнут, либо его данные могли бы изменить естественный выбор в этом состоянии — пакет
    /// достижим от члена цикла потенциального графа или от достигнутого пакета с собственной неполнотой (консервативно,
    /// без разбора того, меняют ли члены цикла версии между неподвижными точками; см. <see cref="SearchDomains.Describe"/>).
    /// Неполнота прочих пакетов могла бы повлиять лишь на продолжение с новыми pins и записывается в том состоянии,
    /// где пакет достигнут.
    /// </summary>
    public bool Covers(PackageId? package) =>
        package is null || !HasGraph || _reached.Contains(package) || _choiceRelevant.Contains(package);

    /// <summary>Есть ли в результате состояния блокирующая неполнота, относящаяся к состоянию (<see cref="Covers"/>).</summary>
    public bool Covers(ResolutionResult result) =>
        result.Incompleteness.Any(item => item.BlocksProof && Covers(item.Diagnostic.Package));

    /// <summary>
    /// Проходит ли версия обязательные для любого pin-а фильтры (а)–(в): пользовательские ограничения пакета и рёбра
    /// из фиксированных и замороженных родителей. Годится и для непроверенных версий — кандидатов в pins.
    /// </summary>
    public bool PassesRequiredEdges(PackageId package, PackageVersion version) =>
        _requirements.GetUserConstraints(package).All(constraint => constraint.Range.SatisfiesAsRoot(version, _policy))
        && Satisfies(_fixedEdges, package, version)
        && Satisfies(_frozenEdges, package, version);

    /// <summary>Ограничения элемента неполноты кандидата в pins: пользовательские ограничения пакета и рёбра из фиксированных пакетов.</summary>
    public IReadOnlyList<VersionConstraint> PinConstraints(PackageId package) =>
        SolverText.OrderConstraints([.. _requirements.GetUserConstraints(package), .. _fixedEdges.GetValueOrDefault(package) ?? []]);

    /// <summary>Дети состояния по перечисленным пакетам: пакеты по убыванию ID, версии по возрастанию.</summary>
    public IReadOnlyList<PinStep> Children(IReadOnlySet<PackageId> packages)
    {
        var steps = new List<PinStep>();
        foreach (var candidate in Candidates.Where(candidate => packages.Contains(candidate.Package)).OrderByDescending(static candidate => candidate.Package, SearchObjective.StableIdOrder))
        {
            steps.AddRange(candidate.Admissible.Select(version => new PinStep(candidate.Package, version)));
        }

        return steps;
    }

    /// <summary>
    /// Ответственные пакеты нарушений: объединение обратных замыканий целей нарушений; цели — пакет нарушения, а для
    /// отклоняемого цикла ещё все его члены; пустой пакет нарушения — все вершины. Roots и закреплённые ID исключаются
    /// тем, что детьми бывают только кандидаты (<see cref="Candidates"/>).
    /// </summary>
    public IReadOnlySet<PackageId> Responsible(IReadOnlyList<RuleViolation> violations)
    {
        var targets = new HashSet<PackageId>();
        var all = false;
        foreach (var violation in violations)
        {
            if (violation.Package is not { } package)
            {
                all = true;
                break;
            }

            targets.Add(package);
            if (violation.Kind == ViolationKind.DependencyCycleDetected)
            {
                foreach (var constraint in violation.Constraints)
                {
                    if (constraint.Source is ConstraintSource.FromDependency dependency)
                    {
                        targets.Add(dependency.Parent.Id);
                    }
                }
            }
        }

        var responsible = new HashSet<PackageId>();
        foreach (var target in all ? Vertices : targets)
        {
            responsible.UnionWith(BackwardClosure(target));
        }

        return responsible;
    }

    /// <summary>Обратное замыкание в потенциальном графе: все вершины, из которых данная достижима, включая её саму.</summary>
    public IReadOnlySet<PackageId> BackwardClosure(PackageId start)
    {
        var seen = new HashSet<PackageId>();
        var queue = new Queue<PackageId>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current))
            {
                continue;
            }

            foreach (var predecessor in Predecessors.GetValueOrDefault(current) ?? [])
            {
                queue.Enqueue(predecessor);
            }
        }

        return seen;
    }

    private static bool Satisfies(IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> edges, PackageId package, PackageVersion version) =>
        (edges.GetValueOrDefault(package) ?? []).All(edge => edge.Range.Satisfies(version));
}

/// <summary>
/// Домены поиска: домены roots, домен pin-а <c>A(p)</c> и описание состояния (потенциальный граф, фильтры домена
/// pin-а, ответственные пакеты). Фильтры версий не переизобретаются: домены строит <see cref="CandidateSelection"/>
/// задачи 2 — общий каталог фактов читает snapshot один раз на (ID, версия).
/// </summary>
/// <remarks>
/// <para>Домен pin-версий <c>w</c> пакета <c>p</c>: <c>A(p)</c> — «любая версия» с политикой prerelease, TFM и
/// подтверждённой скачиваемостью — минус версии, которые: (а) нарушают пользовательские ограничения <c>p</c>;
/// (б) нарушают рёбра в <c>p</c> из выбранных версий roots и достигнутых pins (фиксированный пакет обязан удовлетворять
/// каждому ребру); (в) нарушают ребро «замороженного» естественного родителя — каждый нефиксированный пакет его
/// обратного замыкания имеет ровно одну пригодную версию и не лежит на цикле, поэтому в любом допустимом расширении
/// родитель приносит то же ребро; (г) единственная пригодная версия <c>p</c> вне цикла (такой pin не меняет граф).
/// Фильтры (а)–(в) обязательны для любого допустимого продолжения, поэтому они же отбирают непроверенные версии —
/// кандидаты в pins — в блокирующую неполноту.</para>
/// <para>Совместимость с диапазонами прочих естественных родителей не требуется: pin, несовместимый с естественной
/// версией родителя, может быть частью допустимой пары pins.</para>
/// <para>Потенциальный граф поиска (дети состояния, ответственные пакеты, кандидаты в pins) строится по тем же
/// фильтрам (а) и (б): natural-пакет входит в него только пригодными версиями, удовлетворяющими своему пользовательскому
/// ограничению и рёбрам фиксированных пакетов (<see cref="SearchDomains.Describe"/>). Пакет, достижимый лишь через
/// прочие версии, ни в одном состоянии поиска не появляется, и сам поиск его из snapshot не читает — ни как кандидата
/// в pins, ни как ребёнка (ТЗ §13 T04).</para>
/// </remarks>
internal sealed class SearchDomains
{
    private readonly Requirements _requirements;
    private readonly NaturalResolver _resolver;
    private readonly CandidateCatalog _catalog;
    private readonly Dictionary<PackageId, CandidateSet> _anyVersion = [];
    private readonly Dictionary<PackageId, int> _eligibleCounts = [];

    public SearchDomains(Requirements requirements, NaturalResolver resolver, CandidateCatalog catalog)
    {
        _requirements = requirements;
        _resolver = resolver;
        _catalog = catalog;
        Own = [.. requirements.Roots.Select(OwnOf)];
    }

    /// <summary>Собственные диапазоны каждого root (в порядке <see cref="Requirements.Roots"/>), без чтения snapshot.</summary>
    public IReadOnlyList<IReadOnlyList<PackageVersionRange>> Own { get; }

    /// <summary>Домены roots с кандидатами и рангами; заполняется <see cref="LoadRootCandidates"/>.</summary>
    public IReadOnlyList<RootDomain> Roots { get; private set; } = [];

    /// <summary>Собственные диапазоны root: из <c>packages</c> и, если ID есть в обеих секциях, из <c>constraints</c>.</summary>
    public static IReadOnlyList<PackageVersionRange> OwnOf(RootRequirement root)
    {
        List<PackageVersionRange> own = [root.Range];
        if (root.ConstraintRange is { } constraint)
        {
            own.Add(constraint);
        }

        return own;
    }

    /// <summary>
    /// Читает домены всех roots: <c>D(r) = GetCandidates(r.Id, Own(r), RangeUsage.Root)</c> — пересечение собственных
    /// диапазонов, политика prerelease, TFM, подтверждённая скачиваемость; одна запись на версию.
    /// </summary>
    public void LoadRootCandidates(CancellationToken cancellationToken)
    {
        var roots = new List<RootDomain>(_requirements.Roots.Count);
        foreach (var root in _requirements.Roots)
        {
            var own = OwnOf(root);
            // Диапазоны — с источниками (packages, затем constraints): на отбор кандидатов источник не влияет,
            // а диагностика пустого домена называет секцию файла требований.
            IReadOnlyList<DomainRequest> requests = [.. _requirements.GetUserConstraints(root.Id).Select(static constraint => new DomainRequest(constraint.Range, constraint))];
            var selection = new CandidateSelection(_catalog).Select(root.Id, requests, RangeUsage.Root, null, false, cancellationToken);
            roots.Add(new RootDomain
            {
                Requirement = root,
                Own = own,
                Selection = selection,
                Candidates = selection.ToCandidateSet(_catalog.Target, root.Id),
                Ranking = [.. selection.Eligible.Select(static identity => identity.Version).OrderByDescending(static version => version)],
            });
        }

        Roots = roots;
    }

    /// <summary>Домен pin-а <c>A(p)</c>: «любая версия» с политикой prerelease, TFM и подтверждённой скачиваемостью. Мемоизируется.</summary>
    public CandidateSet AnyVersion(PackageId package, CancellationToken cancellationToken)
    {
        if (!_anyVersion.TryGetValue(package, out var domain))
        {
            domain = _resolver.GetCandidates(_catalog, package, [], RangeUsage.Root, cancellationToken);
            _anyVersion[package] = domain;
        }

        return domain;
    }

    /// <summary>
    /// Домены <c>A(p)</c> всех пакетов, рассматривавшихся поиском как кандидаты в pins, в стабильном порядке ID.
    /// </summary>
    public IReadOnlyList<CandidateSet> PinDomains =>
        [.. _anyVersion.OrderBy(static pair => pair.Key, SearchObjective.StableIdOrder).Select(static pair => pair.Value)];

    /// <summary>Число пригодных версий ID во всех индексах (без диапазонов и политики).</summary>
    public int EligibleCount(PackageId package)
    {
        if (!_eligibleCounts.TryGetValue(package, out var count))
        {
            count = _catalog.EligibleVersions(package).Count;
            _eligibleCounts[package] = count;
        }

        return count;
    }

    /// <summary>
    /// Описание оцененного состояния. Потенциальный граф поиска строится по версиям, способным войти в допустимое
    /// продолжение состояния: fixed — своя версия, natural — пригодные версии, удовлетворяющие пользовательским
    /// ограничениям пакета (фильтр (а)) и рёбрам из фиксированных пакетов (фильтр (б)). Оба фильтра обязательны в любом
    /// продолжении: фиксированные пакеты не меняются, а пользовательское ограничение действует, пока пакет в графе
    /// (ТЗ §6.1 п. 3–4). Версия, нарушающая их, не входит ни в одно допустимое решение, а пакет, достижимый только
    /// через такие версии, не может появиться ни в одном состоянии поиска: сам поиск его из snapshot не читает, он не
    /// бывает ребёнком и его неполнота не блокирует доказательства (ТЗ §9.1 — обоснованное отсечение кандидатов;
    /// §13 T04). Потенциальный граф естественного разрешения (фаза 2 задачи 2) — отдельный, по всем пригодным версиям:
    /// в состоянии с отклоняемым циклом, неразрешённым узлом или осцилляцией он может затронуть такой пакет и прочесть
    /// его индекс — найденный им пробел к состоянию не относится и поиском отбрасывается (<see cref="StateDescription.Covers"/>).
    /// </summary>
    /// <remarks>
    /// Неполнота результата состояния записывается поиском, только если она относится к состоянию
    /// (<see cref="StateDescription.Covers"/>): к достигнутому пакету либо к пакету, чьи данные могли бы изменить
    /// естественный выбор здесь, — члену цикла потенциального графа (версия в неподвижной точке не определена
    /// однозначно), достигнутому пакету с собственной блокирующей неполнотой и всему, что достижимо от них по
    /// потенциальным рёбрам. Принадлежность циклу берётся консервативно — любая циклическая компонента графа поиска,
    /// без разбора того, меняют ли её члены версии между неподвижными точками на самом деле: лишний элемент даёт лишь
    /// консервативный Feasible/IncompleteMetadata, а пропущенный — ложный Optimal/Unsatisfiable. Версия прочего
    /// natural-пакета определена предками однозначно — минимум пригодных версий в пересечении рёбер, — и его прочие
    /// версии естественный выбор не берёт; пакет, достижимый только через них, появляется лишь в продолжении с новым
    /// pin-ом, и его неполнота записывается в том состоянии с его оценкой. Объясняющий проход задачи 2 здесь
    /// консервативен: он считает блокирующей неполноту любого затронутого ID, включая вершины своего потенциального
    /// графа по всем пригодным версиям.
    /// </remarks>
    public StateDescription Describe(ResolverContext context, ResolutionResult result, CancellationToken cancellationToken)
    {
        // Рёбра фиксированных пакетов в их целях — диапазоны по написанию зависимости: фильтр (б) версий потенциального
        // графа. Roots — всегда; достигнутые pins — по графу.
        var fixedRanges = new Dictionary<PackageId, List<PackageVersionRange>>();
        HashSet<PackageId> reached = [];
        if (result.Graph is { } fixedGraph)
        {
            // Достигнутые: узлы графа и цели рёбер, у которых не нашлось пригодной версии (неразрешённые), — все ID,
            // до которых естественное разрешение дошло.
            reached = [.. fixedGraph.Packages.Select(static node => node.Id)];
            reached.UnionWith(result.ActiveConstraints.OfType<ActiveConstraint.Dependency>().Select(static constraint => constraint.TargetId));
            foreach (var node in fixedGraph.Packages)
            {
                if (context.IsFixed(node.Id))
                {
                    AddRanges(fixedRanges, _catalog.Version(node.Id, node.Version).Dependencies);
                }
            }
        }
        else
        {
            // Без графа достижимость pins неизвестна — берутся только рёбра roots, которые достигнуты всегда.
            foreach (var root in _requirements.Roots)
            {
                AddRanges(fixedRanges, _catalog.Version(root.Id, context.RootVersions[root.Id]).Dependencies);
            }
        }

        var potential = PotentialGraph.Build(context, id => SearchSelectable(context, id, fixedRanges));
        var vertices = potential.Vertices.ToHashSet();
        var onCycle = new HashSet<PackageId>();
        var predecessors = new Dictionary<PackageId, List<PackageId>>();
        foreach (var component in potential.Components.Where(potential.IsCyclic))
        {
            onCycle.UnionWith(component);
        }

        foreach (var (parent, targets) in potential.Successors)
        {
            foreach (var target in targets)
            {
                if (!predecessors.TryGetValue(target, out var list))
                {
                    list = [];
                    predecessors[target] = list;
                }

                list.Add(parent);
            }
        }

        // Пакеты, чьи данные могли бы изменить естественный выбор в состоянии: члены циклов потенциального графа и
        // достигнутые пакеты с собственной блокирующей неполнотой — и всё, что достижимо от них по потенциальным рёбрам
        // (любой пригодной версией).
        var choiceRelevant = new HashSet<PackageId>(onCycle);
        var uncertain = new Queue<PackageId>(onCycle);
        foreach (var item in result.Incompleteness)
        {
            if (item.BlocksProof && item.Diagnostic.Package is { } package && reached.Contains(package) && choiceRelevant.Add(package))
            {
                uncertain.Enqueue(package);
            }
        }

        while (uncertain.Count > 0)
        {
            foreach (var target in potential.Successors.GetValueOrDefault(uncertain.Dequeue()) ?? [])
            {
                if (choiceRelevant.Add(target))
                {
                    uncertain.Enqueue(target);
                }
            }
        }

        // Рёбра в цель из фиксированных пакетов и из замороженных естественных родителей. ID целей — в написании вершин
        // потенциального графа (написание индекса), а не в регистре зависимостей.
        var fixedEdges = new Dictionary<PackageId, List<VersionConstraint>>();
        var frozenEdges = new Dictionary<PackageId, List<VersionConstraint>>();
        var frozen = new Dictionary<PackageId, bool>();
        var spelling = potential.Vertices.ToDictionary(static id => id, static id => id);
        if (result.Graph is { } graph)
        {
            foreach (var node in graph.Packages)
            {
                var edges = context.IsFixed(node.Id) ? fixedEdges
                    : IsFrozen(node.Id, context, onCycle, predecessors, frozen) ? frozenEdges
                    : null;
                if (edges is not null)
                {
                    AddEdges(edges, node.Identity, _catalog.Version(node.Id, node.Version).Dependencies, spelling);
                }
            }
        }
        else
        {
            // Без графа достижимость pins неизвестна — берутся только рёбра roots, которые достигнуты всегда.
            foreach (var root in _requirements.Roots)
            {
                var facts = _catalog.Version(root.Id, context.RootVersions[root.Id]);
                if (facts.Representative?.Identity is { } parent)
                {
                    AddEdges(fixedEdges, parent, facts.Dependencies, spelling);
                }
            }
        }

        var candidates = new List<PinCandidate>();
        foreach (var id in potential.Vertices.Where(id => !context.IsFixed(id)))
        {
            var domain = AnyVersion(id, cancellationToken);
            candidates.Add(new PinCandidate(id, domain, [.. domain.Eligible.Select(static identity => identity.Version).Where(version => IsAdmissible(id, version, domain, fixedEdges, frozenEdges, onCycle))]));
        }

        return new StateDescription(
            _requirements,
            _catalog.Policy,
            result.Graph is not null,
            reached,
            choiceRelevant,
            vertices,
            onCycle,
            Convert(fixedEdges),
            Convert(frozenEdges),
            predecessors.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<PackageId>)pair.Value),
            candidates);

        static void AddRanges(Dictionary<PackageId, List<PackageVersionRange>> ranges, IReadOnlyList<PackageDependency> dependencies)
        {
            foreach (var dependency in dependencies)
            {
                if (!ranges.TryGetValue(dependency.Id, out var list))
                {
                    list = [];
                    ranges[dependency.Id] = list;
                }

                list.Add(dependency.Range);
            }
        }

        static void AddEdges(Dictionary<PackageId, List<VersionConstraint>> edges, SourcedPackageIdentity parent, IReadOnlyList<PackageDependency> dependencies, Dictionary<PackageId, PackageId> spelling)
        {
            foreach (var dependency in dependencies)
            {
                var target = spelling.GetValueOrDefault(dependency.Id) ?? dependency.Id;
                if (!edges.TryGetValue(target, out var list))
                {
                    list = [];
                    edges[target] = list;
                }

                list.Add(new VersionConstraint(target, dependency.Range, new ConstraintSource.FromDependency(parent)));
            }
        }

        static IReadOnlyDictionary<PackageId, IReadOnlyList<VersionConstraint>> Convert(Dictionary<PackageId, List<VersionConstraint>> edges) =>
            edges.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<VersionConstraint>)pair.Value);
    }

    // Версии ID в потенциальном графе поиска: fixed — своя; natural — пригодные, удовлетворяющие фильтрам (а) и (б).
    private IReadOnlyList<PackageVersion> SearchSelectable(ResolverContext context, PackageId id, Dictionary<PackageId, List<PackageVersionRange>> fixedRanges)
    {
        var versions = context.SelectableVersions(id);
        if (context.IsFixed(id) || versions.Count == 0)
        {
            return versions;
        }

        var user = _requirements.GetUserConstraints(id);
        var ranges = fixedRanges.GetValueOrDefault(id) ?? [];
        if (user.Count == 0 && ranges.Count == 0)
        {
            return versions;
        }

        return [.. versions.Where(version => user.All(constraint => constraint.Range.SatisfiesAsRoot(version, _catalog.Policy))
            && ranges.All(range => range.Satisfies(version)))];
    }

    // Фильтры (а)–(г) домена pin-а.
    private bool IsAdmissible(
        PackageId package,
        PackageVersion version,
        CandidateSet domain,
        Dictionary<PackageId, List<VersionConstraint>> fixedEdges,
        Dictionary<PackageId, List<VersionConstraint>> frozenEdges,
        IReadOnlySet<PackageId> onCycle)
    {
        if (_requirements.GetUserConstraints(package).Any(constraint => !constraint.Range.SatisfiesAsRoot(version, _catalog.Policy)))
        {
            return false;
        }

        if (!Satisfies(fixedEdges, package, version) || !Satisfies(frozenEdges, package, version))
        {
            return false;
        }

        // (г): единственная пригодная версия вне цикла — pin не меняет граф. Для prerelease-версии фильтр не применяется:
        // как закреплённая она проходит ребро по правилу 4 (обычный Satisfies), а естественный выбор её не возьмёт
        // (диапазон зависимости без prerelease-границы её не запрашивает) — pin может оказаться необходимым.
        return version.IsPrerelease || domain.Eligible.Count != 1 || onCycle.Contains(package);
    }

    // «Замороженный» естественный родитель: каждый нефиксированный пакет его обратного замыкания (включая его самого)
    // имеет ровно одну пригодную версию и не лежит на цикле потенциального графа — в любом расширении родитель приносит
    // то же ребро.
    private bool IsFrozen(PackageId parent, ResolverContext context, IReadOnlySet<PackageId> onCycle, Dictionary<PackageId, List<PackageId>> predecessors, Dictionary<PackageId, bool> memo)
    {
        if (memo.TryGetValue(parent, out var known))
        {
            return known;
        }

        var frozen = true;
        var seen = new HashSet<PackageId>();
        var queue = new Queue<PackageId>();
        queue.Enqueue(parent);
        while (queue.Count > 0 && frozen)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current))
            {
                continue;
            }

            if (!context.IsFixed(current) && (EligibleCount(current) != 1 || onCycle.Contains(current)))
            {
                frozen = false;
                break;
            }

            foreach (var predecessor in predecessors.GetValueOrDefault(current) ?? [])
            {
                queue.Enqueue(predecessor);
            }
        }

        memo[parent] = frozen;
        return frozen;
    }

    private static bool Satisfies(Dictionary<PackageId, List<VersionConstraint>> edges, PackageId package, PackageVersion version) =>
        (edges.GetValueOrDefault(package) ?? []).All(edge => edge.Range.Satisfies(version));
}
