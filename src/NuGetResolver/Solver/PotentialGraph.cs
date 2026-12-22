using System.Globalization;
using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Контекст одного вызова разрешения: аргументы, каталог, выборка, затронутые ID и токен отмены.</summary>
internal sealed class ResolverContext
{
    private readonly HashSet<PackageId> _touched = [];

    public ResolverContext(
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> rootVersions,
        IReadOnlyDictionary<PackageId, PackageVersion> pins,
        CandidateCatalog catalog,
        CandidateSelection selection,
        NaturalResolutionOptions options,
        CancellationToken cancellationToken)
    {
        Requirements = requirements;
        RootVersions = rootVersions;
        Pins = pins;
        Catalog = catalog;
        Selection = selection;
        Options = options;
        CancellationToken = cancellationToken;

        // Roots прочитаны с первого шага (их версии заданы извне), поэтому их факты входят в затронутые ID:
        // индекс root неполнотой доказательства не считается (см. FindBlockingIncompleteness), но сообщается как факт.
        _touched.UnionWith(rootVersions.Keys);
    }

    /// <summary>Требования запуска.</summary>
    public Requirements Requirements { get; }

    /// <summary>Версии roots по ID требований: ровно по одному на root.</summary>
    public IReadOnlyDictionary<PackageId, PackageVersion> RootVersions { get; }

    /// <summary>Версии pins по ID.</summary>
    public IReadOnlyDictionary<PackageId, PackageVersion> Pins { get; }

    /// <summary>Каталог фактов (общий для resolver).</summary>
    public CandidateCatalog Catalog { get; }

    /// <summary>Выборка доменов (общая для resolver).</summary>
    public CandidateSelection Selection { get; }

    /// <summary>Предохранители.</summary>
    public NaturalResolutionOptions Options { get; }

    /// <summary>Токен отмены.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Целевой TFM.</summary>
    public NuGetFramework Target => Catalog.Target;

    /// <summary>Политика prerelease.</summary>
    public PrereleasePolicy Policy => Catalog.Policy;

    /// <summary>
    /// ID, прочитанные за вызов: roots, пакеты траектории и потенциального графа, достигнутые pins; constraint-only и
    /// недостижимые pins сюда не попадают.
    /// </summary>
    public IReadOnlyList<PackageId> Touched => [.. _touched.Order(Comparer<PackageId>.Default)];

    /// <summary>Регистрирует ID как прочитанный за вызов (без чтения фактов) — для пакетов траектории.</summary>
    public void Touch(PackageId id) => _touched.Add(id);

    /// <summary>Факты об ID с регистрацией касания.</summary>
    public PackageFacts Facts(PackageId id)
    {
        _touched.Add(id);
        return Catalog.Facts(id);
    }

    /// <summary>Зафиксирован ли ID (root или pin).</summary>
    public bool IsFixed(PackageId id) => RootVersions.ContainsKey(id) || Pins.ContainsKey(id);

    /// <summary>Вид фиксации ID или <see langword="null"/>.</summary>
    public FixedVersionKind? FixedKindOf(PackageId id) =>
        RootVersions.ContainsKey(id) ? FixedVersionKind.Root : Pins.ContainsKey(id) ? FixedVersionKind.Pin : null;

    /// <summary>Зафиксированная версия ID (root или pin), если ID закреплён.</summary>
    public bool TryGetFixedVersion(PackageId id, out PackageVersion version)
    {
        if (RootVersions.TryGetValue(id, out var rootVersion))
        {
            version = rootVersion;
            return true;
        }

        return Pins.TryGetValue(id, out version!);
    }

    /// <summary>
    /// Неполнота затронутых ID, влияющая на доказательство отсутствия или невозможности: непроверенные версии,
    /// отсутствующие метаданные, неполные индексы. Версии, которые естественный выбор не может взять ни в одном
    /// состоянии, доказательство не блокируют (ТЗ §9.4 п. 6).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>root и достигнутый pin: важна только зафиксированная версия — её непроверенные факты, а пока она не подтверждена
    /// ни в одном собранном источнике (её там нет либо она недоступна или не проверена) и хоть один применимый источник
    /// неполон — неполнота источников этого пакета;</item>
    /// <item>natural-пакет: важны версии, входящие хотя бы в один применённый диапазон зависимостей (диапазоны рёбер
    /// выбираемых версий затронутых пакетов) и не перекрытые пригодной версией ниже, проходящей каждый диапазон, который
    /// проходит эта версия: минимум пересечения всегда взял бы нижнюю;</item>
    /// <item>неполнота уровня источника natural-пакета (индекс не собран, неполон, источник недоступен) блокирует
    /// всегда: в несобранных данных могут быть версии, меняющие неподвижную точку.</item>
    /// </list>
    /// Классифицирует все версии затронутых ID, поэтому вызывается только после исчерпания перебора.
    /// </remarks>
    public IReadOnlyList<IncompletenessFact> FindBlockingIncompleteness()
    {
        var applied = AppliedRanges();
        var blocking = new List<IncompletenessFact>();
        foreach (var id in Touched)
        {
            CancellationToken.ThrowIfCancellationRequested();
            var package = Facts(id);
            if (TryGetFixedVersion(id, out var fixedVersion))
            {
                AddBlockingOfFixedVersion(id, fixedVersion, package, blocking);
                continue;
            }

            blocking.AddRange(package.Gaps.Select(gap => CandidateSelection.SourceGapFact(id, gap)));
            foreach (var version in package.Versions)
            {
                CancellationToken.ThrowIfCancellationRequested();
                var facts = Catalog.Version(id, version);
                var gaps = facts.Gaps.Where(static gap => gap.Kind != IncompletenessKind.CompatibilityUnverified).ToList();
                if (gaps.Count > 0 && CouldBeChosen(id, version, package, applied.GetValueOrDefault(id) ?? []))
                {
                    blocking.AddRange(gaps);
                }
            }
        }

        return blocking;
    }

    // Версия root или pin: её собственные непроверенные факты. Версия не подтверждена ни в одном собранном источнике
    // (её нет ни в одном индексе либо она недоступна или не проверена там, где есть): пока хоть один применимый источник
    // неполон, в его несобранных данных она может быть доступна, и неполнота источников блокирует доказательство (ТЗ
    // §9.4 п. 5, §9.5). Когда все индексы полны, её отсутствие или недоступность — доказанный факт; подтверждённая в
    // каком-либо источнике версия от пробелов прочих источников не зависит; конфликт источников — факт об уже собранных данных.
    private void AddBlockingOfFixedVersion(PackageId id, PackageVersion version, PackageFacts package, List<IncompletenessFact> blocking)
    {
        var facts = Catalog.Version(id, version);
        if (facts.Selected is null && !facts.HasSourceConflict && package.HasSourceGaps)
        {
            blocking.AddRange(package.Gaps.Select(gap => CandidateSelection.SourceGapFact(id, gap)));
        }

        blocking.AddRange(facts.Gaps.Where(static gap => gap.Kind != IncompletenessKind.CompatibilityUnverified));
    }

    // Применённые диапазоны зависимостей на каждый затронутый ID: рёбра выбираемых версий затронутых пакетов.
    private Dictionary<PackageId, List<PackageVersionRange>> AppliedRanges()
    {
        var applied = new Dictionary<PackageId, List<PackageVersionRange>>();
        foreach (var parent in Touched)
        {
            foreach (var version in SelectableVersions(parent))
            {
                foreach (var dependency in Catalog.Version(parent, version).Dependencies)
                {
                    if (!applied.TryGetValue(dependency.Id, out var ranges))
                    {
                        ranges = [];
                        applied[dependency.Id] = ranges;
                    }

                    ranges.Add(dependency.Range);
                }
            }
        }

        return applied;
    }

    // Может ли выбор когда-нибудь взять версию: она проходит хотя бы один применённый диапазон, и нет пригодной
    // версии ниже, проходящей каждый диапазон, который проходит она (та войдёт в любое пересечение вместе с ней и
    // окажется минимумом).
    private bool CouldBeChosen(PackageId id, PackageVersion version, PackageFacts package, IReadOnlyList<PackageVersionRange> applied)
    {
        if (!applied.Any(range => range.SatisfiesAsDependency(version, Policy)))
        {
            return false;
        }

        foreach (var lower in package.Versions)
        {
            if (lower.CompareTo(version) >= 0)
            {
                break;
            }

            if (Catalog.Version(id, lower).IsEligible
                && applied.All(range => !range.SatisfiesAsDependency(version, Policy) || range.SatisfiesAsDependency(lower, Policy)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Версия, пригодная для естественного выбора, в состоянии: natural — только пригодные, fixed — своя.</summary>
    public IReadOnlyList<PackageVersion> SelectableVersions(PackageId id) =>
        RootVersions.TryGetValue(id, out var rootVersion) ? [rootVersion]
        : Pins.TryGetValue(id, out var pinVersion) ? ReachedPin(id, pinVersion)
        : [.. Facts(id).Versions.Where(version => Catalog.Version(id, version).IsEligible)];

    // Достигнутый pin читается как любой достигнутый пакет: его факты входят в затронутые ID.
    private IReadOnlyList<PackageVersion> ReachedPin(PackageId id, PackageVersion version)
    {
        _touched.Add(id);
        return [version];
    }

    /// <summary>Число с текстом в инвариантной культуре.</summary>
    public static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Цикл зависимостей состояния или графа: члены по порядку следования рёбер (за последним следует первый) и число
/// членов, закреплённых как root или pin. Каждый простой цикл оценивается сам по себе: цикл внутри той же компоненты
/// сильной связности, что и «принятый», — отдельный цикл со своим числом закреплённых членов.
/// </summary>
internal sealed record DependencyCycle(IReadOnlyList<PackageId> Members, bool IsSelfLoop, int FixedMembers)
{
    /// <summary>
    /// Стандартный restore принимает цикл только при не менее чем двух прямых ссылках или центрально закреплённых
    /// версиях среди членов; петлю — никогда, в какой бы компоненте она ни лежала.
    /// </summary>
    public bool RestoreAccepts => !IsSelfLoop && FixedMembers >= 2;

    /// <summary>Запись «A → B → A».</summary>
    public override string ToString() =>
        string.Join(" → ", Members) + (Members.Count > 0 ? $" → {Members[0]}" : string.Empty);
}

/// <summary>
/// Потенциальный граф: ID и рёбра «P может зависеть от X» — по версиям, способным быть выбранной. Нужен фазе 2
/// для выделения циклических компонент; строится только когда результат фазы 1 содержит неразрешённые узлы,
/// цикл, который restore отклонит, либо траектория осциллировала.
/// </summary>
internal sealed class PotentialGraph
{
    private PotentialGraph(IReadOnlyList<PackageId> vertices, IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> successors, IReadOnlyList<IReadOnlyList<PackageId>> components)
    {
        Vertices = vertices;
        Successors = successors;
        Components = components;
    }

    /// <summary>Вершины, достижимые от roots, по ID.</summary>
    public IReadOnlyList<PackageId> Vertices { get; }

    /// <summary>Рёбра P ⇒ X.</summary>
    public IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> Successors { get; }

    /// <summary>Компоненты сильной связности в топологическом порядке (предки раньше потомков).</summary>
    public IReadOnlyList<IReadOnlyList<PackageId>> Components { get; }

    /// <summary>Есть циклическая компонента.</summary>
    public bool HasCycle => Components.Any(component => IsCyclic(component));

    /// <summary>Компонента с циклом: более одного члена либо петля.</summary>
    public bool IsCyclic(IReadOnlyList<PackageId> component) =>
        component.Count > 1 || Successors[component[0]].Contains(component[0]);

    /// <summary>
    /// Замыкает множество ID от roots по потенциальным рёбрам и выделяет компоненты. Вершины — roots в написании
    /// требований и цели рёбер в написании их индекса: каждая вершина затем читается целиком, так что каноническое
    /// написание цели не стоит лишних обращений к snapshot.
    /// </summary>
    /// <param name="context">Контекст состояния.</param>
    /// <param name="selectableVersions">
    /// Версии, из которых берутся рёбра natural-пакета; по умолчанию — все пригодные
    /// (<see cref="ResolverContext.SelectableVersions"/>). Поиск задачи 3 передаёт подмножество, способное войти в
    /// допустимое решение (<see cref="SearchDomains.Describe"/>); для fixed версии одна и параметр её не меняет.
    /// </param>
    public static PotentialGraph Build(ResolverContext context, Func<PackageId, IReadOnlyList<PackageVersion>>? selectableVersions = null)
    {
        var successors = new Dictionary<PackageId, IReadOnlyList<PackageId>>();
        var queue = new Queue<PackageId>(context.RootVersions.Keys);
        // Достигнутые вершины: ID → экземпляр с каноническим написанием.
        var seen = context.RootVersions.Keys.ToDictionary(static id => id, static id => id);
        while (queue.Count > 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var id = queue.Dequeue();
            var targets = new SortedSet<PackageId>();
            foreach (var version in (selectableVersions ?? context.SelectableVersions)(id))
            {
                foreach (var dependency in context.Catalog.Version(id, version).Dependencies)
                {
                    var target = seen.TryGetValue(dependency.Id, out var known) ? known : context.Catalog.CanonicalId(dependency.Id);
                    if (seen.TryAdd(target, target))
                    {
                        queue.Enqueue(target);
                    }

                    targets.Add(target);
                }
            }

            successors[id] = [.. targets];
        }

        IReadOnlyList<PackageId> vertices = [.. successors.Keys.Order(Comparer<PackageId>.Default)];
        return new PotentialGraph(vertices, successors, StrongComponents(vertices, successors));
    }

    /// <summary>Компоненты сильной связности (итеративный алгоритм Тарьяна) в топологическом порядке.</summary>
    public static IReadOnlyList<IReadOnlyList<PackageId>> StrongComponents(IReadOnlyList<PackageId> vertices, IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> successors)
    {
        var index = new Dictionary<PackageId, int>();
        var low = new Dictionary<PackageId, int>();
        var onStack = new HashSet<PackageId>();
        var stack = new Stack<PackageId>();
        var components = new List<IReadOnlyList<PackageId>>();
        var counter = 0;

        foreach (var root in vertices)
        {
            if (index.ContainsKey(root))
            {
                continue;
            }

            var callStack = new Stack<(PackageId Node, int ChildIndex)>();
            index[root] = low[root] = counter++;
            stack.Push(root);
            onStack.Add(root);
            callStack.Push((root, 0));

            while (callStack.Count > 0)
            {
                var (node, childIndex) = callStack.Peek();
                var children = successors.TryGetValue(node, out var found) ? found : [];
                if (childIndex < children.Count)
                {
                    callStack.Pop();
                    callStack.Push((node, childIndex + 1));
                    var child = children[childIndex];
                    if (!index.ContainsKey(child))
                    {
                        index[child] = low[child] = counter++;
                        stack.Push(child);
                        onStack.Add(child);
                        callStack.Push((child, 0));
                    }
                    else if (onStack.Contains(child))
                    {
                        low[node] = Math.Min(low[node], index[child]);
                    }

                    continue;
                }

                callStack.Pop();
                if (low[node] == index[node])
                {
                    var component = new List<PackageId>();
                    PackageId member;
                    do
                    {
                        member = stack.Pop();
                        onStack.Remove(member);
                        component.Add(member);
                    }
                    while (!member.Equals(node));
                    component.Sort(Comparer<PackageId>.Default);
                    components.Add(component);
                }

                if (callStack.Count > 0)
                {
                    var parent = callStack.Peek().Node;
                    low[parent] = Math.Min(low[parent], low[node]);
                }
            }
        }

        // Тарьян выдаёт компоненты в порядке, обратном топологическому (потомки раньше предков).
        components.Reverse();
        return components;
    }
}

/// <summary>
/// Анализ циклов состояния или графа: циклы для отчёта и точное множество узлов, лежащих хотя бы на одном простом
/// цикле, который restore отклонит.
/// </summary>
internal sealed class CycleAnalysis
{
    /// <summary>Циклы для отчёта: в порядке компонент (предки раньше потомков), внутри компоненты — по членам.</summary>
    public required IReadOnlyList<DependencyCycle> Cycles { get; init; }

    /// <summary>Узлы хотя бы на одном отклоняемом простом цикле: петля либо цикл менее чем с двумя roots/pins.</summary>
    public required IReadOnlySet<PackageId> RejectedNodes { get; init; }

    /// <summary>Есть цикл, который restore отклонит.</summary>
    public bool HasRejectedCycle => RejectedNodes.Count > 0;
}

/// <summary>
/// Поиск циклов в состоянии и графе и оценка «какие циклы restore отклонит». Restore оценивает каждый простой цикл
/// сам по себе (NU1108): поэтому в одной компоненте сильной связности отдельно учитываются петли, циклы без
/// закреплённых членов и циклы ровно с одним закреплённым членом — даже когда первый найденный путь компоненты
/// выглядит «принятым».
/// </summary>
/// <remarks>
/// <para>Узел <c>v</c> лежит на отклоняемом простом цикле тогда и только тогда, когда выполняется одно из трёх
/// условий, и все три проверяются структурно, без перечисления простых циклов:</para>
/// <list type="number">
/// <item><c>v → v</c> — петля;</item>
/// <item><c>v</c> не закреплён и лежит на цикле внутри подграфа незакреплённых узлов компоненты (ноль закреплённых
/// членов) — то есть в циклической компоненте сильной связности этого подграфа;</item>
/// <item><c>v</c> лежит на цикле ровно с одним закреплённым членом <c>f</c>: от незакреплённых наследников <c>f</c>
/// достижимы его незакреплённые предки через <c>v</c> (замыкания по подграфу незакреплённых узлов).</item>
/// </list>
/// <para>Достаточность третьего условия: замкнутый обход <c>f → a →* v →* b → f</c> содержит <c>f</c> один раз,
/// поэтому из него получается простой цикл через <c>v</c> с единственным закреплённым членом <c>f</c>; если <c>v</c>
/// при сокращении обхода выброшен, оставшийся отрезок <c>x →* v →* x</c> не содержит <c>f</c> — замкнутый обход по
/// незакреплённым узлам, и (по индукции по длине) <c>v</c> лежит на простом цикле без закреплённых членов.</para>
/// </remarks>
internal static class CycleDetector
{
    /// <summary>Анализ циклов состояния: рёбра — зависимости применимых групп выбранных версий.</summary>
    public static CycleAnalysis Analyze(ResolverContext context, ResolutionState state)
    {
        var edges = NaturalIteration.EdgesOf(context, state);
        var successors = edges
            .GroupBy(static edge => edge.Parent.Id)
            .ToDictionary(static group => group.Key, static group => (IReadOnlyList<PackageId>)[.. group.Select(static edge => edge.Dependency.Id).Distinct().Order(Comparer<PackageId>.Default)]);
        IReadOnlyList<PackageId> vertices = [.. state.Assigned.Select(static pair => pair.Key).Order(Comparer<PackageId>.Default)];
        return FindCycles(context, vertices, successors);
    }

    /// <summary>Число узлов состояния на циклах, которые restore отклонит (петли и циклы менее чем с двумя roots/pins).</summary>
    public static int CountRejectedNodes(ResolverContext context, ResolutionState state) => Analyze(context, state).RejectedNodes.Count;

    /// <summary>Цикл среди изменившихся пакетов повторного состояния — объяснение осцилляции; <see langword="null"/>, если не найден.</summary>
    public static IReadOnlyList<PackageId>? FindCycleAmong(ResolverContext context, ResolutionState state, IReadOnlyList<PackageId> changed)
    {
        var set = changed.ToHashSet();
        return Analyze(context, state).Cycles.FirstOrDefault(cycle => cycle.Members.All(set.Contains))?.Members;
    }

    /// <summary>
    /// Анализ циклов графа с данными вершинами и рёбрами: по одному принятому циклу на компоненту, плюс каждая петля и
    /// каждый вложенный отклоняемый цикл; множество отклоняемых узлов — точное.
    /// </summary>
    public static CycleAnalysis FindCycles(ResolverContext context, IReadOnlyList<PackageId> vertices, IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> successors)
    {
        var cycles = new List<DependencyCycle>();
        var rejected = new HashSet<PackageId>();
        foreach (var component in PotentialGraph.StrongComponents(vertices, successors))
        {
            var hasSelfLoop = HasEdge(successors, component[0], component[0]);
            if (component.Count == 1 && !hasSelfLoop)
            {
                continue;
            }

            AnalyzeComponent(component, successors, context.IsFixed, cycles, rejected);
        }

        return new CycleAnalysis { Cycles = cycles, RejectedNodes = rejected };
    }

    /// <summary>Один простой цикл, который restore отклоняет, — нарушение; один принятый цикл компоненты — справка.</summary>
    private static void AnalyzeComponent(
        IReadOnlyList<PackageId> component,
        IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> successors,
        Func<PackageId, bool> isFixed,
        List<DependencyCycle> cycles,
        HashSet<PackageId> rejected)
    {
        var members = component.ToHashSet();

        // Рёбра компоненты внутри неё, по ID: результат не зависит от порядка рёбер во входном словаре.
        var inside = component.ToDictionary(
            static member => member,
            member => (IReadOnlyList<PackageId>)[.. (successors.GetValueOrDefault(member) ?? []).Where(members.Contains).Order(Comparer<PackageId>.Default)]);
        var reportedBefore = cycles.Count;

        // Петли: restore отклоняет каждую, сколь бы ни было закреплённых членов вокруг.
        foreach (var member in component.Where(member => inside[member].Contains(member)))
        {
            cycles.Add(new DependencyCycle([member], IsSelfLoop: true, FixedMembers: isFixed(member) ? 1 : 0));
            rejected.Add(member);
        }

        if (component.Count == 1)
        {
            return;
        }

        var naturals = component.Where(member => !isFixed(member)).ToHashSet();

        // Циклы без закреплённых членов: циклические компоненты подграфа незакреплённых узлов.
        var induced = naturals.ToDictionary(
            static natural => natural,
            natural => (IReadOnlyList<PackageId>)[.. inside[natural].Where(naturals.Contains)]);
        IReadOnlyList<PackageId> naturalVertices = [.. naturals.Order(Comparer<PackageId>.Default)];
        var predecessors = naturalVertices.ToDictionary(static natural => natural, static natural => new List<PackageId>());
        foreach (var natural in naturalVertices)
        {
            foreach (var target in induced[natural])
            {
                predecessors[target].Add(natural);
            }
        }

        foreach (var sub in PotentialGraph.StrongComponents(naturalVertices, induced))
        {
            if (sub.Count > 1)
            {
                cycles.Add(new DependencyCycle(FindPath(sub[0], sub.ToHashSet(), induced), IsSelfLoop: false, FixedMembers: 0));
                rejected.UnionWith(sub);
            }
        }

        // Циклы ровно с одним закреплённым членом f: незакреплённый наследник f достижим до незакреплённого предка f.
        var backward = naturalVertices.ToDictionary(static natural => natural, natural => (IReadOnlyList<PackageId>)[.. predecessors[natural].Order(Comparer<PackageId>.Default)]);
        var forwardFrom = new Dictionary<PackageId, HashSet<PackageId>>();
        var backwardFrom = new Dictionary<PackageId, HashSet<PackageId>>();
        foreach (var pinned in component.Where(isFixed))
        {
            var nexts = inside[pinned].Where(naturals.Contains).ToList();
            IReadOnlyList<PackageId> prevs = [.. component.Where(member => naturals.Contains(member) && inside[member].Contains(pinned))];
            var reachableFrom = nexts.SelectMany(next => Closure(next, induced, forwardFrom)).ToHashSet();
            var reachingTo = prevs.SelectMany(prev => Closure(prev, backward, backwardFrom)).ToHashSet();
            reachableFrom.IntersectWith(reachingTo);
            if (reachableFrom.Count == 0)
            {
                continue;
            }

            rejected.Add(pinned);
            rejected.UnionWith(reachableFrom);

            // Представитель: наименьший наследник a, из которого достижим предок f; путь a →* b — кратчайший по рёбрам подграфа.
            var start = nexts.First(next => prevs.Any(prev => Closure(next, induced, forwardFrom).Contains(prev)));
            var end = prevs.Where(prev => Closure(start, induced, forwardFrom).Contains(prev)).Order(Comparer<PackageId>.Default).First();
            cycles.Add(new DependencyCycle([pinned, .. Path(start, end, induced, [])!], IsSelfLoop: false, FixedMembers: 1));
        }

        // Принятый цикл компоненты — справка: первый замкнувшийся путь от наименьшего члена, если он сам принят; иначе
        // (путь оказался отклоняемым, а отклоняемые циклы уже названы выше) — любой принятый цикл через два
        // закреплённых члена, если он есть. Когда отклоняемых циклов нет, главный путь принят по построению.
        var main = FindPath(component[0], members, inside);
        var mainFixed = main.Count(isFixed);
        IReadOnlyList<PackageId>? accepted = main.Count > 1 && mainFixed >= 2 ? main : null;
        if (cycles.Count == reportedBefore || accepted is not null)
        {
            cycles.Add(new DependencyCycle(accepted ?? main, IsSelfLoop: main.Count == 1 && accepted is null, FixedMembers: accepted is null ? mainFixed : accepted.Count(isFixed)));
        }
        else if (FindAcceptedCycle(component, inside, isFixed) is { } found)
        {
            cycles.Add(new DependencyCycle(found, IsSelfLoop: false, FixedMembers: found.Count(isFixed)));
        }

        cycles.Sort(reportedBefore, cycles.Count - reportedBefore, CycleOrder.Instance);
    }

    /// <summary>Замыкание узла по рёбрам (рефлексивное: сам узел входит), с мемоизацией.</summary>
    private static HashSet<PackageId> Closure(PackageId start, IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> adjacency, Dictionary<PackageId, HashSet<PackageId>> cache)
    {
        if (cache.TryGetValue(start, out var found))
        {
            return found;
        }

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

            foreach (var next in adjacency.GetValueOrDefault(current) ?? [])
            {
                queue.Enqueue(next);
            }
        }

        cache[start] = seen;
        return seen;
    }

    /// <summary>
    /// Простой цикл не менее чем с двумя закреплёнными членами или <see langword="null"/>, если по кратчайшим путям он
    /// не нашёлся: для каждой упорядоченной пары закреплённых членов — кратчайший путь вперёд и кратчайший обратно в
    /// обход внутренних узлов первого. Достаточное условие, не перебор простых циклов.
    /// </summary>
    private static IReadOnlyList<PackageId>? FindAcceptedCycle(IReadOnlyList<PackageId> component, IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> inside, Func<PackageId, bool> isFixed)
    {
        var fixedMembers = component.Where(isFixed).ToList();
        foreach (var start in fixedMembers)
        {
            foreach (var other in fixedMembers.Where(member => !member.Equals(start)))
            {
                if (Path(start, other, inside, []) is not { } forward || Path(other, start, inside, forward.Skip(1).SkipLast(1)) is not { } back)
                {
                    continue;
                }

                // Члены — по порядку следования рёбер, без повторения первого в конце (за последним следует первый).
                return [.. forward, .. back.Skip(1).SkipLast(1)];
            }
        }

        return null;
    }

    /// <summary>
    /// Кратчайший путь от <paramref name="start"/> до <paramref name="end"/> по рёбрам в обход <paramref name="excluded"/>;
    /// [<paramref name="start"/>], если они совпадают, и <see langword="null"/>, если пути нет.
    /// </summary>
    private static IReadOnlyList<PackageId>? Path(PackageId start, PackageId end, IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> adjacency, IEnumerable<PackageId> excluded)
    {
        if (start.Equals(end))
        {
            return [start];
        }

        var blocked = excluded.ToHashSet();
        var parent = new Dictionary<PackageId, PackageId> { [start] = start };
        var queue = new Queue<PackageId>();
        queue.Enqueue(start);
        while (queue.Count > 0 && !parent.ContainsKey(end))
        {
            var current = queue.Dequeue();
            foreach (var next in adjacency.GetValueOrDefault(current) ?? [])
            {
                if (!blocked.Contains(next) && parent.TryAdd(next, current))
                {
                    queue.Enqueue(next);
                }
            }
        }

        if (!parent.ContainsKey(end))
        {
            return null;
        }

        var path = new List<PackageId>();
        for (var current = end; !current.Equals(start); current = parent[current])
        {
            path.Add(current);
        }

        path.Add(start);
        path.Reverse();
        return path;
    }

    private static bool HasEdge(IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> successors, PackageId from, PackageId to) =>
        successors.TryGetValue(from, out var targets) && targets.Contains(to);

    /// <summary>Путь по рёбрам от стартовой вершины внутри компоненты, возвращающийся в неё.</summary>
    private static IReadOnlyList<PackageId> FindPath(PackageId start, HashSet<PackageId> component, IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> successors)
    {
        var path = new List<PackageId> { start };
        var visited = new HashSet<PackageId> { start };
        if (Extend(start))
        {
            return path;
        }

        return [start];

        bool Extend(PackageId current)
        {
            foreach (var next in successors.TryGetValue(current, out var found) ? found : [])
            {
                if (next.Equals(start))
                {
                    return true;
                }

                if (!component.Contains(next) || !visited.Add(next))
                {
                    continue;
                }

                path.Add(next);
                if (Extend(next))
                {
                    return true;
                }

                path.RemoveAt(path.Count - 1);
            }

            return false;
        }
    }

    private sealed class CycleOrder : IComparer<DependencyCycle>
    {
        public static CycleOrder Instance { get; } = new();

        public int Compare(DependencyCycle? left, DependencyCycle? right)
        {
            if (left is null || right is null)
            {
                return left is null ? (right is null ? 0 : -1) : 1;
            }

            // Лексикографически по членам; префикс — раньше более длинного цикла с тем же началом.
            for (var i = 0; i < Math.Min(left.Members.Count, right.Members.Count); i++)
            {
                var byMember = Comparer<PackageId>.Default.Compare(left.Members[i], right.Members[i]);
                if (byMember != 0)
                {
                    return byMember;
                }
            }

            return left.Members.Count.CompareTo(right.Members.Count);
        }
    }
}
