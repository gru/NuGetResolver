using System.Diagnostics.CodeAnalysis;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Одно ребро зависимостей текущего состояния: от какой версии родителя и какая зависимость.</summary>
internal readonly record struct StateEdge(SourcedPackageIdentity Parent, PackageDependency Dependency);

/// <summary>
/// Состояние разрешения: для каждого достигнутого ID — версия либо «неразрешён» (достижим, пригодной версии
/// нет); ID вне состояния не достигнуты. Roots всегда со своими фиксированными версиями.
/// </summary>
internal sealed class ResolutionState
{
    private readonly SortedDictionary<PackageId, PackageVersion?> _values;

    private ResolutionState(SortedDictionary<PackageId, PackageVersion?> values)
    {
        _values = values;
    }

    /// <summary>Состояние из только roots с их версиями.</summary>
    public static ResolutionState FromRoots(IReadOnlyDictionary<PackageId, PackageVersion> roots)
    {
        var values = new SortedDictionary<PackageId, PackageVersion?>();
        foreach (var (id, version) in roots)
        {
            values[id] = version;
        }

        return new ResolutionState(values);
    }

    /// <summary>Состояние из явных значений.</summary>
    public static ResolutionState Of(IEnumerable<KeyValuePair<PackageId, PackageVersion?>> values) =>
        new(new SortedDictionary<PackageId, PackageVersion?>(values.ToDictionary(static pair => pair.Key, static pair => pair.Value)));

    /// <summary>Достигнутые ID с их значениями в порядке ID.</summary>
    public IReadOnlyList<KeyValuePair<PackageId, PackageVersion?>> Assigned => [.. _values];

    /// <summary>Достигнутые ID с версиями (без неразрешённых) в порядке ID.</summary>
    public IEnumerable<KeyValuePair<PackageId, PackageVersion>> Versioned =>
        _values.Where(static pair => pair.Value is not null).Select(static pair => new KeyValuePair<PackageId, PackageVersion>(pair.Key, pair.Value!));

    /// <summary>ID достижим, но пригодной версии нет.</summary>
    public IReadOnlyList<PackageId> Unresolved => [.. _values.Where(static pair => pair.Value is null).Select(static pair => pair.Key)];

    /// <summary>Достигнут ли ID.</summary>
    public bool IsReached(PackageId id) => _values.ContainsKey(id);

    /// <summary>Версия ID, если достигнут и разрешён.</summary>
    public bool TryGetVersion(PackageId id, [NotNullWhen(true)] out PackageVersion? version)
    {
        if (_values.TryGetValue(id, out var found) && found is not null)
        {
            version = found;
            return true;
        }

        version = null;
        return false;
    }

    /// <summary>Версия ID или <see langword="null"/>, если ID не достигнут или неразрешён.</summary>
    public PackageVersion? VersionOrIdle(PackageId id) => _values.TryGetValue(id, out var found) ? found : null;

    /// <summary>Полный ключ состояния: значения всех достигнутых ID, кроме roots (их версии постоянны).</summary>
    public StateKey Key() => new([.. _values.Select(static pair => new PackageAssignment(pair.Key, pair.Value))]);

    /// <inheritdoc />
    public override string ToString() =>
        string.Join(", ", _values.Select(static pair => pair.Value is { } version ? $"{pair.Key}={version}" : $"{pair.Key}=неразрешён"));
}

/// <summary>Ключ состояния для обнаружения повторений: отсортированные значения достигнутых ID.</summary>
internal readonly struct StateKey : IEquatable<StateKey>
{
    private readonly PackageAssignment[] _assignments;

    public StateKey(PackageAssignment[] assignments)
    {
        _assignments = assignments;
    }

    public bool Equals(StateKey other) => _assignments.AsSpan().SequenceEqual(other._assignments);

    public override bool Equals(object? obj) => obj is StateKey other && Equals(other);

    public override int GetHashCode() => ValueEquality.Hash(_assignments);
}

/// <summary>Результат фазы 1 — синхронной итерации.</summary>
internal sealed class IterationResult
{
    public required ResolutionState State { get; init; }

    public required int Iterations { get; init; }

    /// <summary>Повторное состояние, если траектория зациклилась; иначе <see langword="null"/>.</summary>
    public required Oscillation? Oscillation { get; init; }

    /// <summary>Предел итераций достигнут до сходимости и до повторения.</summary>
    public required bool LimitReached { get; init; }

    /// <summary>Все состояния траектории по порядку (включая начальное).</summary>
    public required IReadOnlyList<ResolutionState> Trajectory { get; init; }
}

/// <summary>
/// Фаза 1 — синхронная итерация полных состояний (ТЗ §6.2; план, раздел H). Шаг F(S): рёбра — зависимости
/// применимых групп выбранных версий; достижимость — roots плюс замыкание по рёбрам; новое значение каждого
/// достигнутого ID — фиксированная версия root/pin либо минимальная пригодная версия пересечения входящих
/// диапазонов (иначе «неразрешён»). Пустой домен в переходном состоянии не прерывает итерацию: конфликты
/// оцениваются только в неподвижной точке.
/// </summary>
internal static class NaturalIteration
{
    public static IterationResult Run(ResolverContext context)
    {
        var state = ResolutionState.FromRoots(context.RootVersions);
        var trajectory = new List<ResolutionState> { state };
        var visited = new HashSet<StateKey> { state.Key() };
        var iterations = 0;

        while (true)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var next = Step(context, state);
            iterations++;

            // Достигнутые ID прочитаны (их факты спрашивались) и входят в затронутые — в том числе при остановке по
            // пределу итераций, когда потенциальный граф не строится.
            foreach (var pair in next.Assigned)
            {
                context.Touch(pair.Key);
            }

            var key = next.Key();
            if (key.Equals(state.Key()))
            {
                return new IterationResult { State = next, Iterations = iterations, Oscillation = null, LimitReached = false, Trajectory = trajectory };
            }

            if (!visited.Add(key))
            {
                var start = trajectory.FindIndex(candidate => candidate.Key().Equals(key));
                var cycle = trajectory.GetRange(start, trajectory.Count - start);
                // Цикл зависимостей называется, только если он действительно есть среди менявшихся пакетов; повтор без
                // цикла (пакет появляется и исчезает) описывают одни состояния.
                var oscillation = new Oscillation(
                    CycleDetector.FindCycleAmong(context, next, [.. cycle.SelectMany(static candidate => candidate.Assigned).Select(static pair => pair.Key).Distinct()]) ?? [],
                    [.. cycle.Select(candidate => SnapshotOf(candidate, cycle))]);
                return new IterationResult { State = next, Iterations = iterations, Oscillation = oscillation, LimitReached = false, Trajectory = trajectory };
            }

            trajectory.Add(next);
            state = next;

            if (iterations >= context.Options.MaxIterations)
            {
                return new IterationResult { State = state, Iterations = iterations, Oscillation = null, LimitReached = true, Trajectory = trajectory };
            }
        }
    }

    /// <summary>
    /// Рёбра текущего состояния: по зависимостям применимых групп версий выбранных пакетов. ID цели — в написании, в
    /// котором пакет уже достигнут в состоянии, а для достигаемого теперь — в написании его индекса: регистр, которым
    /// зависимость записана у родителя, в состояние, ограничения и диагностики не попадает.
    /// </summary>
    public static IReadOnlyList<StateEdge> EdgesOf(ResolverContext context, ResolutionState state)
    {
        var edges = new List<StateEdge>();
        Dictionary<PackageId, PackageId>? reached = null;
        foreach (var (id, version) in state.Versioned)
        {
            var facts = context.Catalog.Version(id, version);
            var parent = facts.Representative?.Identity;
            if (parent is null)
            {
                continue;
            }

            foreach (var dependency in facts.Dependencies)
            {
                // Цель ребра достигнута (или достигается этим же шагом): её факты читаются и при выборе версии, так что
                // написание индекса не стоит ни одного лишнего обращения к snapshot.
                reached ??= state.Assigned.ToDictionary(static pair => pair.Key, static pair => pair.Key);
                var target = reached.TryGetValue(dependency.Id, out var known) ? known : context.Catalog.CanonicalId(dependency.Id);
                edges.Add(new StateEdge(parent, string.Equals(target.Value, dependency.Id.Value, StringComparison.Ordinal) ? dependency : new PackageDependency(target, dependency.Range, dependency.Framework)));
            }
        }

        return edges;
    }

    /// <summary>Шаг F(S).</summary>
    public static ResolutionState Step(ResolverContext context, ResolutionState state)
    {
        var edges = EdgesOf(context, state);
        var reached = Reach(context, state, edges);
        var incoming = edges.GroupBy(static edge => edge.Dependency.Id).ToDictionary(static group => group.Key, static group => (IReadOnlyList<StateEdge>)[.. group]);

        var values = new List<KeyValuePair<PackageId, PackageVersion?>>();
        foreach (var id in reached)
        {
            if (context.RootVersions.TryGetValue(id, out var rootVersion))
            {
                values.Add(new(id, rootVersion));
                continue;
            }

            if (context.Pins.TryGetValue(id, out var pinVersion))
            {
                values.Add(new(id, pinVersion));
                continue;
            }

            var incomingConstraints = IncomingConstraints(incoming, id);
            values.Add(new(id, incomingConstraints.Count == 0 ? null : context.Selection.PickMinimum(id, incomingConstraints, context.CancellationToken)));
        }

        return ResolutionState.Of(values);
    }

    /// <summary>Ограничения входящих рёбер ID с источниками.</summary>
    public static IReadOnlyList<VersionConstraint> IncomingConstraints(IReadOnlyDictionary<PackageId, IReadOnlyList<StateEdge>> incoming, PackageId id) =>
        incoming.TryGetValue(id, out var edges)
            ? [.. edges.Select(static edge => new VersionConstraint(edge.Dependency.Id, edge.Dependency.Range, new ConstraintSource.FromDependency(edge.Parent)))]
            : [];

    /// <summary>Достижимость: roots плюс замыкание по рёбрам разрешённых узлов.</summary>
    public static IReadOnlyList<PackageId> Reach(ResolverContext context, ResolutionState state, IReadOnlyList<StateEdge> edges)
    {
        var reached = new SortedSet<PackageId>(context.RootVersions.Keys);
        var queue = new Queue<PackageId>(reached);
        var outgoing = edges.ToLookup(static edge => edge.Parent.Id);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var edge in outgoing[current])
            {
                if (reached.Add(edge.Dependency.Id))
                {
                    queue.Enqueue(edge.Dependency.Id);
                }
            }
        }

        return [.. reached];
    }

    /// <summary>
    /// Для каждого достигнутого по рёбрам ID — roots, от которых он достижим (root — из самого себя), в порядке ID roots.
    /// </summary>
    public static IReadOnlyDictionary<PackageId, IReadOnlyList<PackageId>> RootsReaching(ResolverContext context, IReadOnlyList<StateEdge> edges)
    {
        var outgoing = edges.ToLookup(static edge => edge.Parent.Id);
        var reaching = new Dictionary<PackageId, List<PackageId>>();
        foreach (var root in context.RootVersions.Keys.Order(Comparer<PackageId>.Default))
        {
            var seen = new HashSet<PackageId>();
            var queue = new Queue<PackageId>();
            queue.Enqueue(root);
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
                    list.Add(root);
                }
                else
                {
                    reaching[reached] = [root];
                }
            }
        }

        return reaching.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<PackageId>)pair.Value);
    }

    /// <summary>
    /// Снимок состояния относительно цикла: только пакеты, чьё значение менялось внутри цикла. Появление и
    /// исчезновение пакета (переход «не достигнут ↔ версия») — тоже изменение: иначе два разных состояния
    /// печатались бы одинаково.
    /// </summary>
    private static StateSnapshot SnapshotOf(ResolutionState state, List<ResolutionState> cycle)
    {
        var changing = cycle
            .SelectMany(static candidate => candidate.Assigned)
            .Select(static pair => pair.Key)
            .Distinct()
            .Where(id => cycle.Any(candidate => !candidate.IsReached(id))
                || cycle.Select(candidate => candidate.VersionOrIdle(id)).Distinct().Count() > 1);
        return new StateSnapshot([.. state.Assigned.Where(pair => changing.Contains(pair.Key)).Select(static pair => new PackageAssignment(pair.Key, pair.Value))]);
    }
}
