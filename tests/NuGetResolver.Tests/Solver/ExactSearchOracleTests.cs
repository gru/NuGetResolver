using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Точный поиск неподвижной точки (фаза 2 естественного разрешения, ТЗ §6.2; ТЗ §13 T14, T26) против независимого
/// оракула на случайных малых системах с фиксированными seed: оракул перебирает все значения natural-пакетов и pins,
/// отбирает неподвижные точки шага «минимум пересечения входящих диапазонов», считает отклоняемые узлы прямым
/// перебором простых циклов и берёт наименьшую точку по цели (число неразрешённых, число узлов на отклоняемых простых
/// циклах, лексикон). Системы включают циклы, самозависимости, второй root и pin — всё то, на чём отсечение поиска
/// и структурный подсчёт отклоняемых узлов могли бы разойтись с полным перебором.
/// </summary>
public sealed class ExactSearchOracleTests
{
    private static readonly string[] Ranges = ["[1.0.0,)", "[2.0.0,)", "[1.0.0,2.0.0)", "[3.0.0,)", "[2.0.0,3.0.0)", "*", "[1.0.0,)", "[2.0.0,)"];
    private static readonly string[] Versions = ["1.0.0", "2.0.0", "3.0.0"];

    private sealed record Dep(string Target, string Range);

    private sealed record VersionSpec(string Version, Dep[] Deps);

    private sealed record PackageSpec(string Id, VersionSpec[] Versions);

    private sealed class Spec
    {
        public List<PackageSpec> Naturals = [];
        public Dep[] X = [];
        public Dep[]? Y;
        public (string Id, string Version)? Pin;
    }

    [Theory]
    [InlineData(20261222, 1500, 2)]
    [InlineData(20261223, 1500, 3)]
    [InlineData(20261224, 1000, 4)]
    [InlineData(20261225, 300, 5)]
    public void T14_Exact_search_matches_the_exhaustive_oracle(int seed, int count, int naturals)
    {
        var random = new Random(seed);
        var mismatches = new List<string>();
        var bestRejectedCount = 0;
        for (var system = 0; system < count; system++)
        {
            var spec = Generate(random, naturals);
            var snapshot = Build(spec);
            var rootsList = spec.Y is null ? new[] { ("X", "*") } : new[] { ("X", "*"), ("Y", "*") };
            var requirements = TestRequirements.Roots(rootsList).Build();
            var roots = spec.Y is null ? Fixed.Roots(("X", "1.0.0")) : Fixed.Roots(("X", "1.0.0"), ("Y", "1.0.0"));
            var pins = spec.Pin is { } pin ? Fixed.Pins((pin.Id, pin.Version)) : null;

            var result = ResolutionTestHelpers.Resolve(snapshot, requirements, roots, pins);
            var oracle = Oracle(snapshot, spec);

            if (oracle.BestRejected > 0) bestRejectedCount++;

            var expected = oracle.Best is null
                ? "NoFixedPoint"
                : "graph=[" + string.Join(", ", oracle.Best.Where(pair => pair.Value is not null).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}")) + "]";
            var actual = result.Graph is null
                ? result.Outcome.GetType().Name
                : "graph=[" + string.Join(", ", result.Graph.Packages.Select(package => $"{package.Id.Value}={package.Version}")) + "]";

            var differs = (oracle.Best is null) != (result.Graph is null);
            if (!differs && result.Graph is not null)
            {
                string[] rootIds = spec.Y is null ? ["X"] : ["X", "Y"];
                var actualMap = result.Graph.Packages.Where(package => !rootIds.Contains(package.Id.Value)).ToDictionary(package => package.Id.Value, package => package.Version.ToString(), StringComparer.Ordinal);
                var expectedMap = oracle.Best!.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!.ToString(), StringComparer.Ordinal);
                differs = actualMap.Count != expectedMap.Count || expectedMap.Any(pair => !actualMap.TryGetValue(pair.Key, out var v) || v != pair.Value);

                if (!differs)
                {
                    var isValid = Resolver(snapshot).Validate(result.Graph, requirements, roots, pins).IsValid;
                    var expectedValid = oracle.BestRejected == 0 && oracle.Best!.Values.All(static value => value is not null) && oracle.BestRangesHold;
                    if (isValid != expectedValid)
                    {
                        mismatches.Add($"#{system}: validity: oracle rejected={oracle.BestRejected}, unresolved={oracle.Best!.Values.Count(static value => value is null)}, solver IsValid={isValid}\n{Describe(spec)}\n{actual}");
                        continue;
                    }
                }
            }

            if (differs)
            {
                mismatches.Add($"#{system}: oracle: {expected}; solver: {actual}\n{Describe(spec)}");
            }
        }

        // Системы с неподвижной точкой на отклоняемом цикле должны встретиться — иначе оракул не проверяет подсчёт C.
        Assert.True(bestRejectedCount > 0, $"seed={seed}: ни одна система не выбрала точку с отклоняемым циклом");
        Assert.True(mismatches.Count == 0, $"seed={seed}, naturals={naturals}: расхождений {mismatches.Count} из {count}; первые:\n{string.Join("\n", mismatches.Take(5))}");
    }

    private static Spec Generate(Random random, int naturals)
    {
        var spec = new Spec();
        var ids = Enumerable.Range(0, naturals).Select(i => $"P{i}").ToArray();
        Dep[] Deps(int min, int max)
        {
            var targets = ids.OrderBy(_ => random.Next()).Take(random.Next(min, max + 1));
            return [.. targets.Select(target => new Dep(target, Ranges[random.Next(Ranges.Length)]))];
        }

        spec.X = Deps(1, ids.Length);
        if (random.Next(4) == 0) spec.Y = Deps(0, ids.Length);
        foreach (var id in ids)
        {
            var versions = Versions.OrderBy(_ => random.Next()).Take(random.Next(1, 4)).Order(StringComparer.Ordinal);
            spec.Naturals.Add(new PackageSpec(id, [.. versions.Select(version => new VersionSpec(version, Deps(0, 2)))]));
        }

        if (random.Next(3) == 0)
        {
            // Pin — только на существующую версию: непредставимая фиксированная версия — отдельная тема.
            (string Id, string Version)[] candidates = [.. spec.Naturals.SelectMany(package => package.Versions.Select(version => (package.Id, version.Version)))];
            spec.Pin = candidates[random.Next(candidates.Length)];
        }

        return spec;
    }

    private static InMemorySnapshot Build(Spec spec)
    {
        var builder = new SnapshotBuilder("net8.0")
            .Package("X", p => p.Version("1.0.0", v => { foreach (var dep in spec.X) v.DependsOn(dep.Target, dep.Range); }));
        if (spec.Y is { } y)
        {
            builder.Package("Y", p => p.Version("1.0.0", v => { foreach (var dep in y) v.DependsOn(dep.Target, dep.Range); }));
        }

        foreach (var package in spec.Naturals)
        {
            builder.Package(package.Id, p =>
            {
                foreach (var version in package.Versions)
                {
                    p.Version(version.Version, v => { foreach (var dep in version.Deps) v.DependsOn(dep.Target, dep.Range); });
                }
            });
        }

        return builder.Build();
    }

    private static string Describe(Spec spec) =>
        "X->" + string.Join(",", spec.X.Select(d => $"{d.Target} {d.Range}"))
        + (spec.Y is null ? string.Empty : "; Y->" + string.Join(",", spec.Y.Select(d => $"{d.Target} {d.Range}")))
        + (spec.Pin is null ? string.Empty : $"; pin {spec.Pin.Value.Id}={spec.Pin.Value.Version}")
        + "; " + string.Join("; ", spec.Naturals.Select(p => p.Id + ": " + string.Join(", ", p.Versions.Select(v => $"{v.Version}->" + string.Join(",", v.Deps.Select(d => $"{d.Target} {d.Range}"))))));

    private sealed record OracleResult(Dictionary<string, PackageVersion?>? Best, int BestRejected, bool BestRangesHold);

    // Система в терминах оракула: roots с зависимостями, natural-пакеты с пригодными версиями и зависимостями, pins.
    private sealed class Model
    {
        public Dictionary<string, PackageVersion> Roots = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<PackageDependency>> RootDeps = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<PackageVersion>> Versions = new(StringComparer.Ordinal);
        public Dictionary<(string, PackageVersion), IReadOnlyList<PackageDependency>> Deps = [];
        public Dictionary<string, PackageVersion> Pins = new(StringComparer.Ordinal);
        public string[] Naturals = [];
    }

    private static IReadOnlyList<PackageDependency> DepsOf(Model model, InMemorySnapshot snapshot, PackageSource source, string id, PackageVersion version)
    {
        if (!model.Deps.TryGetValue((id, version), out var deps))
        {
            var metadata = Assert.IsType<PackageVersionMetadataState.Found>(snapshot.GetVersionMetadata(new SourcedPackageIdentity(source, PackageId.Create(id), version))).Metadata;
            var group = Assert.IsType<DependencyGroupSet.Known>(metadata.DependencyGroups).Groups.SingleOrDefault(candidate => candidate.Framework.Equals(Net8));
            deps = group?.Dependencies ?? [];
            model.Deps[(id, version)] = deps;
        }

        return deps;
    }

    private static OracleResult Oracle(InMemorySnapshot snapshot, Spec spec)
    {
        var source = snapshot.Sources[0];
        var model = new Model { Naturals = [.. spec.Naturals.Select(p => p.Id).Order(StringComparer.Ordinal)] };
        foreach (var root in spec.Y is null ? new[] { "X" } : new[] { "X", "Y" })
        {
            model.Roots[root] = PackageVersion.Parse("1.0.0");
            model.RootDeps[root] = DepsOf(model, snapshot, source, root, PackageVersion.Parse("1.0.0"));
        }

        foreach (var package in spec.Naturals)
        {
            model.Versions[package.Id] = [.. package.Versions.Select(v => PackageVersion.Parse(v.Version))];
            foreach (var version in package.Versions)
            {
                DepsOf(model, snapshot, source, package.Id, PackageVersion.Parse(version.Version));
            }
        }

        if (spec.Pin is { } pin)
        {
            model.Pins[pin.Id] = PackageVersion.Parse(pin.Version);
        }

        // Рёбра состояния — только для версий, которые выбор может дать узлу: root — своя версия, pin — своя.
        List<(string Parent, PackageDependency Dependency)> Edges(Dictionary<string, PackageVersion?> state)
        {
            var edges = new List<(string, PackageDependency)>();
            foreach (var root in model.RootDeps)
            {
                edges.AddRange(root.Value.Select(dependency => (root.Key, dependency)));
            }

            foreach (var (id, version) in state)
            {
                if (version is { } v && (!model.Pins.TryGetValue(id, out var pin) || pin.Equals(v)))
                {
                    edges.AddRange(DepsOf(model, snapshot, source, id, v).Select(dependency => (id, dependency)));
                }
            }

            return edges;
        }

        Dictionary<string, PackageVersion?> Step(Dictionary<string, PackageVersion?> state)
        {
            var edges = Edges(state);
            var reached = new HashSet<string>(model.Roots.Keys, StringComparer.Ordinal);
            var queue = new Queue<string>(model.Roots.Keys);
            var outgoing = edges.ToLookup(edge => edge.Parent, StringComparer.Ordinal);
            while (queue.Count > 0)
            {
                foreach (var edge in outgoing[queue.Dequeue()])
                {
                    if (reached.Add(edge.Dependency.Id.Value))
                    {
                        queue.Enqueue(edge.Dependency.Id.Value);
                    }
                }
            }

            var next = new Dictionary<string, PackageVersion?>(StringComparer.Ordinal);
            foreach (var id in reached)
            {
                if (model.Roots.ContainsKey(id))
                {
                    // roots в состоянии не перечисляются: их версии постоянны.
                    continue;
                }

                if (model.Pins.TryGetValue(id, out var pinVersion))
                {
                    next[id] = pinVersion;
                    continue;
                }

                var incoming = edges.Where(edge => edge.Dependency.Id.Value == id).Select(edge => edge.Dependency.Range).ToList();
                next[id] = incoming.Count == 0 ? null : model.Versions[id].Where(v => incoming.All(range => range.Satisfies(v))).Min();
            }

            return next;
        }

        static bool Same(Dictionary<string, PackageVersion?> left, Dictionary<string, PackageVersion?> right) =>
            left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && Equals(value, pair.Value));

        // Перебор неподвижных точек: natural — не достигнут | версия | неразрешён; pin — не достигнут | своя версия.
        string[] all = [.. model.Naturals.Concat(model.Pins.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var choices = all.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var sizes = all.ToDictionary(id => id, id => model.Pins.ContainsKey(id) ? 2 : model.Versions[id].Count + 2, StringComparer.Ordinal);
        var fixedPoints = new List<Dictionary<string, PackageVersion?>>();
        while (true)
        {
            var state = new Dictionary<string, PackageVersion?>(StringComparer.Ordinal);
            foreach (var id in all)
            {
                if (choices[id] > 0)
                {
                    state[id] = model.Pins.TryGetValue(id, out var pinned) ? pinned : choices[id] <= model.Versions[id].Count ? model.Versions[id][choices[id] - 1] : null;
                }
            }

            var next = Step(state);
            if (Same(next, state))
            {
                fixedPoints.Add(state);
            }

            var position = 0;
            while (position < all.Length && ++choices[all[position]] == sizes[all[position]])
            {
                choices[all[position]] = 0;
                position++;
            }

            if (position == all.Length)
            {
                break;
            }
        }

        // Отклоняемые узлы: перебор простых циклов (каждый — от наименьшего узла), петля или менее двух roots/pins.
        HashSet<string> Rejected(Dictionary<string, PackageVersion?> state)
        {
            var nodes = new Dictionary<string, IReadOnlyList<PackageDependency>>(StringComparer.Ordinal);
            foreach (var root in model.RootDeps)
            {
                nodes[root.Key] = root.Value;
            }

            foreach (var (id, version) in state)
            {
                if (version is { } v && !model.Roots.ContainsKey(id))
                {
                    nodes[id] = DepsOf(model, snapshot, source, id, v);
                }
            }

            string[] order = [.. nodes.Keys.Order(StringComparer.Ordinal)];
            var index = order.Select((id, i) => (id, i)).ToDictionary(pair => pair.id, pair => pair.i, StringComparer.Ordinal);
            var successors = order.ToDictionary(
                id => id,
                id => nodes[id].Where(dependency => nodes.ContainsKey(dependency.Id.Value)).Select(dependency => index[dependency.Id.Value]).Distinct().ToArray(),
                StringComparer.Ordinal);
            var rejected = new HashSet<string>(StringComparer.Ordinal);
            for (var start = 0; start < order.Length; start++)
            {
                var visited = new bool[order.Length];
                visited[start] = true;
                Walk(start, start, [start]);
                void Walk(int start, int current, List<int> path)
                {
                    foreach (var next in successors[order[current]])
                    {
                        if (next == start)
                        {
                            if (path.Count == 1 || path.Count(i => model.Roots.ContainsKey(order[i]) || model.Pins.ContainsKey(order[i])) < 2)
                            {
                                foreach (var i in path)
                                {
                                    rejected.Add(order[i]);
                                }
                            }

                            continue;
                        }

                        if (next > start && !visited[next])
                        {
                            visited[next] = true;
                            path.Add(next);
                            Walk(start, next, path);
                            path.RemoveAt(path.Count - 1);
                            visited[next] = false;
                        }
                    }
                }
            }

            return rejected;
        }

        // Версия каждого достигнутого pin обязана удовлетворять всем входящим диапазонам (правило 4).
        bool RangesHold(Dictionary<string, PackageVersion?> state)
        {
            var edges = Edges(state);
            return model.Pins.All(pin => !state.TryGetValue(pin.Key, out var version) || version is null
                || edges.Where(edge => edge.Dependency.Id.Value == pin.Key).All(edge => edge.Dependency.Range.Satisfies(version)));
        }

        Dictionary<string, PackageVersion?>? best = null;
        (int U, int C, int[] L)? bestObjective = null;
        var bestRejected = 0;
        var bestRangesHold = false;
        foreach (var state in fixedPoints)
        {
            var rejected = Rejected(state);
            // Лексикон — только по natural-пакетам (pins не natural-пакеты), в порядке ID.
            int[] lexicographic = [.. model.Naturals.Where(id => !model.Pins.ContainsKey(id)).Select(id => !state.TryGetValue(id, out var value) ? -1 : value is null ? int.MaxValue : model.Versions[id].ToList().IndexOf(value))];
            var objective = (U: state.Values.Count(static value => value is null), C: rejected.Count, L: lexicographic);
            var better = true;
            if (bestObjective is { } current)
            {
                better = objective.U != current.U
                    ? objective.U < current.U
                    : objective.C != current.C ? objective.C < current.C : objective.L.AsSpan().SequenceCompareTo(current.L) < 0;
            }
            if (better)
            {
                best = state;
                bestObjective = objective;
                bestRejected = rejected.Count;
                bestRangesHold = RangesHold(state);
            }
        }

        return new OracleResult(best, bestRejected, bestRangesHold);
    }
}
