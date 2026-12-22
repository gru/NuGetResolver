using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Результат фазы 2 — точного поиска неподвижной точки.</summary>
internal sealed class FixedPointSearchResult
{
    /// <summary>Наименьшая по (U, C, L) неподвижная точка или <see langword="null"/>, если не найдена.</summary>
    public required ResolutionState? Best { get; init; }

    /// <summary>Число выполненных локальных проверок.</summary>
    public required int Probes { get; init; }

    /// <summary>Предел проб исчерпан до конца перебора.</summary>
    public required bool LimitHit { get; init; }
}

/// <summary>Значение natural-пакета в переборе: не достигнут, неразрешён или версия.</summary>
internal readonly record struct SearchValue(bool Reached, bool IsUnresolved, PackageVersion? Version)
{
    public static readonly SearchValue NotReached = new(false, false, null);

    public static readonly SearchValue Unresolved = new(true, true, null);

    public static SearchValue Of(PackageVersion version) => new(true, false, version);

    public PackageVersion? ToStateValue() => !Reached || IsUnresolved ? null : Version;
}

/// <summary>Цель фазы 2: (число неразрешённых, число узлов на отклоняемых циклах, лексикон).</summary>
internal readonly struct Objective : IComparable<Objective>
{
    public Objective(int unresolved, int rejectedCycleNodes, int[] lexicographic)
    {
        Unresolved = unresolved;
        RejectedCycleNodes = rejectedCycleNodes;
        Lexicographic = lexicographic;
    }

    public int Unresolved { get; }

    public int RejectedCycleNodes { get; }

    public int[] Lexicographic { get; }

    public int CompareTo(Objective other)
    {
        var byUnresolved = Unresolved.CompareTo(other.Unresolved);
        if (byUnresolved != 0)
        {
            return byUnresolved;
        }

        var byCycles = RejectedCycleNodes.CompareTo(other.RejectedCycleNodes);
        if (byCycles != 0)
        {
            return byCycles;
        }

        return Lexicographic.AsSpan().SequenceCompareTo(other.Lexicographic);
    }
}

/// <summary>
/// Фаза 2 — точный поиск неподвижной точки среди всех её кандидатов (план, раздел I). Потенциальный граф
/// разлагается на компоненты сильной связности в топологическом порядке; DAG-компоненты вычисляются однозначно по
/// предкам; для циклических перебираются значения natural-пакетов (в порядке исключения — см.
/// <see cref="EliminationOrder"/>) с локальной проверкой «для всех x компоненты F_x(S) = S(x)»; полный кандидат
/// проверяется равенством F(S*) = S*.
/// </summary>
/// <remarks>
/// <para>Цель — наименьшая по кортежу (U, C, L), где U — число неразрешённых узлов, C — число узлов на простых
/// циклах, которые restore отклонит (петли и циклы менее чем с двумя roots/pins; узел считается один раз, на скольких
/// бы отклоняемых циклах он ни лежал), L — лексикон по natural-пакетам в порядке ID («не достигнут» &lt; версии по
/// возрастанию &lt; «неразрешён»). Перебор полный с выбором минимума и отсечением по U: охватывает все комбинации,
/// как итеративное углубление по (U, C), и даёт тот же минимум, проб не больше.</para>
/// <para>Распространение и отсечение по частичному назначению: узел, все потенциальные родители которого уже
/// определены, имеет единственное допустимое значение — шаг <c>F_x</c> по этим родителям — и перебирается одним
/// значением; для остальных (<see cref="IsExtendable"/>) назначенное значение отсекается, как только оно противоречит
/// шагу, — ни одно продолжение не станет неподвижной точкой. Выводы только такие, которые никакое продолжение не
/// отменит, поэтому минимум тот же, что у полного перебора, а для колец и подобных систем проверок линейно, а не
/// произведение доменов.</para>
/// <para>Предел проб даёт <see cref="ResolutionOutcome.LimitReached"/> — неопределённость, а не отсутствие.</para>
/// </remarks>
internal sealed class FixedPointSearch
{
    private readonly ResolverContext _context;
    private readonly PotentialGraph _potential;
    private readonly IReadOnlyList<PackageId> _naturals;
    private readonly Dictionary<PackageId, List<PackageId>> _predecessors;
    private ResolutionState? _best;
    private Objective? _bestObjective;
    private int _probes;
    private bool _limitHit;

    private FixedPointSearch(ResolverContext context, PotentialGraph potential)
    {
        _context = context;
        _potential = potential;
        _naturals = [.. potential.Vertices.Where(id => !context.IsFixed(id))];
        _predecessors = [];
        foreach (var (parent, targets) in potential.Successors)
        {
            foreach (var target in targets)
            {
                if (!_predecessors.TryGetValue(target, out var parents))
                {
                    parents = [];
                    _predecessors[target] = parents;
                }

                parents.Add(parent);
            }
        }
    }

    /// <summary>Ищет наименьшую неподвижную точку в потенциальном графе.</summary>
    public static FixedPointSearchResult Run(ResolverContext context, PotentialGraph potential)
    {
        var search = new FixedPointSearch(context, potential);
        search.SearchComponent(0, context.RootVersions.ToDictionary(static pair => pair.Key, static pair => (PackageVersion?)pair.Value));
        return new FixedPointSearchResult { Best = search._best, Probes = search._probes, LimitHit = search._limitHit };
    }

    private void SearchComponent(int componentIndex, Dictionary<PackageId, PackageVersion?> state)
    {
        if (_limitHit)
        {
            return;
        }

        _context.CancellationToken.ThrowIfCancellationRequested();

        var components = _potential.Components;
        if (componentIndex == components.Count)
        {
            var candidate = ResolutionState.Of(state);
            var next = NaturalIteration.Step(_context, candidate);
            if (next.Key().Equals(candidate.Key()))
            {
                Consider(candidate);
            }

            return;
        }

        var component = components[componentIndex];
        if (!_potential.IsCyclic(component))
        {
            var deterministic = new Dictionary<PackageId, PackageVersion?>(state);
            AssignDeterministically(deterministic, component[0]);
            SearchComponent(componentIndex + 1, deterministic);
            return;
        }

        var naturals = EliminationOrder(component);
        var domains = naturals.Select(DomainOf).ToList();
        var combination = new SearchValue[naturals.Count];
        Enumerate(componentIndex, component, naturals, naturals.Select((id, index) => (id, index)).ToDictionary(), domains, combination, 0, state);
    }

    /// <summary>
    /// Порядок перебора natural-пакетов циклической компоненты: первым — узел с наибольшим числом уже определённых
    /// потенциальных родителей (закреплённые члены и узлы вне компоненты определены всегда, назначенные — тоже), затем
    /// так же; ничья — по ID. Так большинство узлов получает полностью определённый шаг и перебирается одним значением
    /// вместо домена. На результат порядок не влияет: цель упорядочивает неподвижные точки однозначно.
    /// </summary>
    private List<PackageId> EliminationOrder(IReadOnlyList<PackageId> component)
    {
        var remaining = component.Where(id => !_context.IsFixed(id)).ToHashSet();
        var order = new List<PackageId>(remaining.Count);
        while (remaining.Count > 0)
        {
            var next = remaining
                .Select(id => (Id: id, Ready: (_predecessors.GetValueOrDefault(id) ?? []).Count(parent => !remaining.Contains(parent))))
                .OrderByDescending(static item => item.Ready)
                .ThenBy(static item => item.Id, Comparer<PackageId>.Default)
                .First()
                .Id;
            order.Add(next);
            remaining.Remove(next);
        }

        return order;
    }

    private void Enumerate(
        int componentIndex,
        IReadOnlyList<PackageId> component,
        List<PackageId> naturals,
        Dictionary<PackageId, int> positions,
        List<SearchValue[]> domains,
        SearchValue[] combination,
        int position,
        Dictionary<PackageId, PackageVersion?> state)
    {
        if (_limitHit)
        {
            return;
        }

        if (position == naturals.Count)
        {
            var candidate = new Dictionary<PackageId, PackageVersion?>(state);
            for (var i = 0; i < naturals.Count; i++)
            {
                var value = combination[i].ToStateValue();
                if (combination[i].Reached)
                {
                    candidate[naturals[i]] = value;
                }
            }

            if (!TrySettleComponent(component, candidate))
            {
                return;
            }

            // Отсечение по U: неразрешённых уже больше, чем у лучшего кандидата — лучше не станет.
            if (_best is not null && CountUnresolved(candidate) > _bestObjective!.Value.Unresolved)
            {
                return;
            }

            SearchComponent(componentIndex + 1, candidate);
            return;
        }

        // Все потенциальные родители узла определены — его шаг известен, и допустимое значение одно; иначе перебирается
        // домен с отсечением по частичному назначению.
        var (known, pending) = Incoming(naturals[position], positions, combination, position, state);
        var values = pending ? domains[position] : [Expected(naturals[position], known)];
        foreach (var value in values)
        {
            combination[position] = value;

            // Предел считается до проверки: Probes никогда не превышает предел. Каждое назначенное значение — одна
            // проверка (частичная по назначенным значениям, а в листе — вместо неё полная).
            if (_probes >= _context.Options.MaxFixedPointProbes)
            {
                _limitHit = true;
                return;
            }

            _probes++;

            if (pending && !IsExtendable(naturals, positions, combination, position + 1, state))
            {
                continue;
            }

            Enumerate(componentIndex, component, naturals, positions, domains, combination, position + 1, state);
            if (_limitHit)
            {
                return;
            }
        }
    }

    // Единственное значение узла с полностью определёнными родителями: его шаг по ним.
    private SearchValue Expected(PackageId id, IReadOnlyList<VersionConstraint> known) =>
        known.Count == 0
            ? SearchValue.NotReached
            : _context.Selection.PickMinimum(id, known, _context.CancellationToken) is { } minimum ? SearchValue.Of(minimum) : SearchValue.Unresolved;

    // Что известно о входящих рёбрах узла: рёбра определённых достигнутых родителей и есть ли ожидаемые родители.
    private (IReadOnlyList<VersionConstraint> Known, bool Pending) Incoming(
        PackageId id,
        Dictionary<PackageId, int> positions,
        SearchValue[] combination,
        int assignedCount,
        Dictionary<PackageId, PackageVersion?> state)
    {
        var known = new List<VersionConstraint>();
        var pending = false;
        foreach (var parent in _predecessors.GetValueOrDefault(id) ?? [])
        {
            if (positions.TryGetValue(parent, out var index))
            {
                // Natural-пакет этой компоненты: назначенный — определён (неразрешённый и не достигнут рёбер не дают).
                if (index >= assignedCount)
                {
                    pending = true;
                    continue;
                }

                if (combination[index] is { Reached: true, IsUnresolved: false, Version: { } parentVersion })
                {
                    AddKnownEdges(parent, parentVersion, id, known);
                }

                continue;
            }

            if (_context.Pins.ContainsKey(parent))
            {
                pending = true;
                continue;
            }

            if (state.TryGetValue(parent, out var reached) && reached is not null)
            {
                AddKnownEdges(parent, reached, id, known);
            }
        }

        return (known, pending);
    }

    /// <summary>
    /// Частичная проверка назначенных значений natural-пакетов компоненты. Для назначенного узла <c>x</c> известны
    /// рёбра из определённых узлов — roots, узлов earlier components и уже назначенных natural-пакетов этой компоненты;
    /// остальные потенциальные родители (неназначенные natural-пакеты, pins — их достижимость выясняет полная
    /// проверка) остаются «ожидаемыми». Выводы только те, которые никакое продолжение не отменит:
    /// <list type="bullet">
    /// <item><c>x</c> не достигнут, а определённый узел уже объявляет ребро в <c>x</c> — <c>x</c> обязан быть достигнут;</item>
    /// <item><c>x</c> достигнут, все потенциальные родители определены и никто не объявляет ребра в <c>x</c> — <c>x</c> обязан
    /// быть не достигнут;</item>
    /// <item><c>x</c> имеет версию <c>v</c>, а среди известных рёбер нет пригодной версии или их минимум выше <c>v</c>:
    /// шаг <c>x</c> — минимум пересечения всех входящих диапазонов — не ниже минимума известных (ожидаемые родители только
    /// сужают пересечение) и не равен <c>v</c>;</item>
    /// <item>ожидаемых родителей нет — шаг <c>x</c> известен полностью, и значение обязано ему равняться (для неразрешённого —
    /// чтобы в пересечении не осталось пригодной версии).</item>
    /// </list>
    /// Неразрешённый <c>x</c> и «не достигнут» без известных рёбер при наличии ожидаемых родителей не проверяются: те могут
    /// изменить ответ.
    /// </summary>
    private bool IsExtendable(
        IReadOnlyList<PackageId> naturals,
        Dictionary<PackageId, int> positions,
        SearchValue[] combination,
        int assignedCount,
        Dictionary<PackageId, PackageVersion?> state)
    {
        for (var i = 0; i < assignedCount; i++)
        {
            var id = naturals[i];
            var value = combination[i];
            var (known, pending) = Incoming(id, positions, combination, assignedCount, state);
            if (!value.Reached)
            {
                if (known.Count > 0)
                {
                    return false;
                }

                continue;
            }

            if (known.Count == 0)
            {
                if (!pending)
                {
                    return false;
                }

                continue;
            }

            if (pending)
            {
                // Известна лишь часть входящих диапазонов: сужение пересечения только поднимает минимум или опустошает его.
                if (!value.IsUnresolved)
                {
                    var lowerBound = _context.Selection.PickMinimum(id, known, _context.CancellationToken);
                    if (lowerBound is null || lowerBound.CompareTo(value.Version) > 0)
                    {
                        return false;
                    }
                }

                continue;
            }

            // Все потенциальные родители определены: шаг x известен полностью — как в полной проверке компоненты.
            var expected = _context.Selection.PickMinimum(id, known, _context.CancellationToken);
            if (!Equals(expected, value.ToStateValue()))
            {
                return false;
            }
        }

        return true;
    }

    private void AddKnownEdges(PackageId parent, PackageVersion version, PackageId target, List<VersionConstraint> known)
    {
        var facts = _context.Catalog.Version(parent, version);
        foreach (var dependency in facts.Dependencies)
        {
            if (dependency.Id.Equals(target))
            {
                known.Add(new VersionConstraint(target, dependency.Range, new ConstraintSource.FromDependency(facts.Representative!.Identity)));
            }
        }
    }

    /// <summary>Значения natural-пакета в лексикографическом порядке: не достигнут, пригодные версии, неразрешён.</summary>
    private SearchValue[] DomainOf(PackageId id) =>
        [SearchValue.NotReached, .. _context.Catalog.EligibleVersions(id).Select(SearchValue.Of), SearchValue.Unresolved];

    /// <summary>Однозначное значение узла DAG-компоненты по уже фиксированным предкам.</summary>
    private void AssignDeterministically(Dictionary<PackageId, PackageVersion?> state, PackageId node)
    {
        if (_context.RootVersions.ContainsKey(node))
        {
            return;
        }

        var incoming = Incoming(state, node);
        if (incoming.Count == 0)
        {
            return;
        }

        state[node] = _context.Pins.TryGetValue(node, out var pin) ? pin : _context.Selection.PickMinimum(node, incoming, _context.CancellationToken);
    }

    /// <summary>
    /// Локальная проверка компоненты: pins компоненты достигаются по рёбрам (до неподвижности), каждый natural-пакет
    /// равен F_x при фиксированных предках.
    /// </summary>
    private bool TrySettleComponent(IReadOnlyList<PackageId> component, Dictionary<PackageId, PackageVersion?> state)
    {
        var pins = component.Where(id => _context.Pins.ContainsKey(id)).ToList();
        if (pins.Count > 0)
        {
            var changed = true;
            while (changed)
            {
                changed = false;
                var targets = Targets(state);
                foreach (var pin in pins)
                {
                    if (!state.ContainsKey(pin) && targets.Contains(pin))
                    {
                        state[pin] = _context.Pins[pin];
                        changed = true;
                    }
                }
            }
        }

        var edges = NaturalIteration.EdgesOf(_context, ResolutionState.Of(state));
        foreach (var id in component.Where(id => !_context.IsFixed(id)))
        {
            var incoming = NaturalIteration.IncomingConstraints(
                edges.GroupBy(static edge => edge.Dependency.Id).ToDictionary(static group => group.Key, static group => (IReadOnlyList<StateEdge>)[.. group]), id);
            if (!state.TryGetValue(id, out var value))
            {
                if (incoming.Count > 0)
                {
                    return false;
                }

                continue;
            }

            if (incoming.Count == 0)
            {
                return false;
            }

            var expected = _context.Selection.PickMinimum(id, incoming, _context.CancellationToken);
            if (!Equals(expected, value))
            {
                return false;
            }
        }

        return true;
    }

    private IReadOnlyList<VersionConstraint> Incoming(Dictionary<PackageId, PackageVersion?> state, PackageId id) =>
        NaturalIteration.IncomingConstraints(
            NaturalIteration.EdgesOf(_context, ResolutionState.Of(state))
                .GroupBy(static edge => edge.Dependency.Id)
                .ToDictionary(static group => group.Key, static group => (IReadOnlyList<StateEdge>)[.. group]),
            id);

    private HashSet<PackageId> Targets(Dictionary<PackageId, PackageVersion?> state) =>
        [.. NaturalIteration.EdgesOf(_context, ResolutionState.Of(state)).Select(static edge => edge.Dependency.Id)];

    private static int CountUnresolved(Dictionary<PackageId, PackageVersion?> state) => state.Values.Count(static value => value is null);

    private void Consider(ResolutionState candidate)
    {
        var objective = ObjectiveOf(candidate);
        if (_best is null || objective.CompareTo(_bestObjective!.Value) < 0)
        {
            _best = candidate;
            _bestObjective = objective;
        }
    }

    private Objective ObjectiveOf(ResolutionState state)
    {
        var rejected = CycleDetector.CountRejectedNodes(_context, state);
        var lexicographic = _naturals.Select(id => Rank(state, id)).ToArray();
        return new Objective(state.Unresolved.Count, rejected, lexicographic);
    }

    private int Rank(ResolutionState state, PackageId id)
    {
        if (!state.IsReached(id))
        {
            return -1;
        }

        if (!state.TryGetVersion(id, out var version))
        {
            return int.MaxValue;
        }

        IReadOnlyList<PackageVersion> versions = [.. _context.Catalog.EligibleVersions(id)];
        return versions.ToList().IndexOf(version);
    }

}
