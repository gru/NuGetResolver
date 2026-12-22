using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Эталон для циклических фикстур T14: наивный пересчёт из Hazards и полный перебор неподвижных точек. На каждом
/// шаге наивного пересчёта для каждого достигнутого пакета берётся минимальная версия, удовлетворяющая всем
/// входящим диапазонам текущего состояния (рёбра — зависимости версий этого же состояния).
/// </summary>
/// <remarks>
/// Читает систему из snapshot через контракт <see cref="IMetadataSnapshot"/>, поэтому проверяет сами фикстуры, а не
/// пересказ сценария в тесте: фикстура «расходящегося цикла» обязана не иметь неподвижной точки (наивная реализация
/// зациклилась бы), а фикстуры с осцилляцией — иметь ровно те неподвижные точки, которые называет план.
/// Все версии считаются пригодными: в фикстурах T14 доступность подтверждена умолчанием.
/// </remarks>
internal static class NaiveCycleOracle
{
    /// <summary>
    /// Пакетная система: ID, версии, зависимости «ID + версия → зависимости группы net8.0» и зависимости root.
    /// </summary>
    public sealed record System(
        IReadOnlyList<string> Packages,
        IReadOnlyDictionary<string, IReadOnlyList<PackageVersion>> Versions,
        IReadOnlyDictionary<(string Id, PackageVersion Version), IReadOnlyList<PackageDependency>> Dependencies,
        IReadOnlyList<PackageDependency> RootDependencies);

    /// <summary>
    /// Значение пакета в состоянии: версия, либо <see langword="null"/> — достигнут, но пригодной версии нет.
    /// Пакета нет в словаре — не достигнут.
    /// </summary>
    public sealed record State(IReadOnlyDictionary<string, PackageVersion?> Values)
    {
        public IReadOnlyList<(string Id, PackageVersion? Version)> Ordered =>
            [.. Values.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => (pair.Key, pair.Value))];

        public bool SameAs(State? other) =>
            other is not null && Ordered.SequenceEqual(other.Ordered);

        /// <summary>Краткая запись «A=1.0.0, B=неразрешён» — как у <see cref="Solver.StateSnapshot"/>.</summary>
        public override string ToString() =>
            string.Join(", ", Ordered.Select(static pair => pair.Version is { } version ? $"{pair.Id}={version}" : $"{pair.Id}=неразрешён"));
    }

    /// <summary>Читает систему «root → пакеты» из snapshot: версии из индекса, зависимости — группа net8.0.</summary>
    public static System Read(InMemorySnapshot snapshot, string root, PackageVersion rootVersion, params string[] packages)
    {
        var source = snapshot.Sources[0];
        var versions = packages.ToDictionary(
            id => id,
            id => snapshot.GetVersionIndex(source, PackageId.Create(id))!.Versions,
            StringComparer.Ordinal);
        var dependencies = new Dictionary<(string Id, PackageVersion Version), IReadOnlyList<PackageDependency>>();
        foreach (var id in packages.Append(root))
        {
            foreach (var version in id == root ? [rootVersion] : versions[id])
            {
                var metadata = Assert.IsType<PackageVersionMetadataState.Found>(
                    snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, PackageId.Create(id), version))).Metadata;
                var group = Assert.IsType<DependencyGroupSet.Known>(metadata.DependencyGroups).Groups
                    .SingleOrDefault(candidate => candidate.Framework.Equals(ResolutionTestHelpers.Net8));
                dependencies[(id, version)] = group?.Dependencies ?? [];
            }
        }

        return new System(packages, versions, dependencies, dependencies[(root, rootVersion)]);
    }

    /// <summary>Один шаг наивного пересчёта.</summary>
    public static State Step(System system, State state)
    {
        var edges = system.RootDependencies.ToList();
        foreach (var (id, version) in state.Values)
        {
            if (version is { } selected)
            {
                edges.AddRange(system.Dependencies[(id, selected)]);
            }
        }

        var reached = edges.Select(static dependency => dependency.Id.Value).ToHashSet(StringComparer.Ordinal);
        var next = new Dictionary<string, PackageVersion?>(StringComparer.Ordinal);
        foreach (var id in system.Packages.Order(StringComparer.Ordinal))
        {
            if (!reached.Contains(id))
            {
                continue;
            }

            var incoming = edges.Where(dependency => dependency.Id.Value == id).Select(static dependency => dependency.Range).ToList();
            next[id] = incoming.Count == 0
                ? null
                : system.Versions[id].Where(version => incoming.All(range => range.Satisfies(version))).Min();
        }

        return new State(next);
    }

    /// <summary>Состояния после каждого из <paramref name="steps"/> шагов; начальное состояние — только root.</summary>
    public static IReadOnlyList<State> Trajectory(System system, int steps)
    {
        var trajectory = new List<State>();
        State state = new(new Dictionary<string, PackageVersion?>());
        for (var i = 0; i < steps; i++)
        {
            state = Step(system, state);
            trajectory.Add(state);
        }

        return trajectory;
    }

    /// <summary>Все неподвижные точки полным перебором: каждая комбинация «не достигнут / версия / неразрешён».</summary>
    public static IReadOnlyList<State> FixedPoints(System system)
    {
        // Выбор по пакету: 0 — не достигнут; 1..n — версия; n + 1 — неразрешён.
        var sizes = system.Packages.Select(id => system.Versions[id].Count + 2).ToArray();
        var choices = new int[system.Packages.Count];
        var found = new List<State>();
        while (true)
        {
            var values = new Dictionary<string, PackageVersion?>(StringComparer.Ordinal);
            for (var i = 0; i < system.Packages.Count; i++)
            {
                if (choices[i] > 0)
                {
                    values[system.Packages[i]] = choices[i] <= sizes[i] - 2 ? system.Versions[system.Packages[i]][choices[i] - 1] : null;
                }
            }

            var candidate = new State(values);
            if (Step(system, candidate).SameAs(candidate))
            {
                found.Add(candidate);
            }

            var position = 0;
            while (position < choices.Length && ++choices[position] == sizes[position])
            {
                choices[position] = 0;
                position++;
            }

            if (position == choices.Length)
            {
                return found;
            }
        }
    }
}
