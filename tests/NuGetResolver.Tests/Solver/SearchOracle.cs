using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Эталонный полный перебор для малых репозиториев (ТЗ §10.2: «Для небольших искусственных репозиториев
/// использовать полный перебор как эталон в тестах»; ТЗ §13 T26; задача 3, п. 6).
/// </summary>
/// <remarks>
/// <para>Перебирает все комбинации версий roots (из независимых ранговых списков) и все множества дополнительных
/// pins размера 0..<c>maxPins</c> на не-root пакетах репозитория; для каждой комбинации вызывает естественное
/// разрешение задачи 2 (<see cref="NaturalResolver.Resolve"/>) и оставляет те, где граф построен, допустим по §6.1
/// и все pins достигаются. Код поиска задачи 3 не вызывается: домены, ранги и целевая функция §7 вычислены здесь
/// заново, по тексту ТЗ, без типов поиска (<see cref="SearchResolver"/>, <see cref="SearchObjective"/> недоступны).</para>
/// <para>Применим только к полным данным: источники доступны, все индексы собраны и полны, одна версия в разных
/// источниках имеет одни и те же метаданные. Неподтверждённые версии в перебор не входят — оракул находит лучший
/// результат по подтверждённым данным; статусы <c>Feasible</c> и <c>IncompleteMetadata</c> он не предсказывает.</para>
/// </remarks>
internal static class SearchOracle
{
    /// <summary>
    /// Допустимое состояние: версии roots с рангами свежести (в стабильном порядке ID) и дополнительные pins
    /// (по возрастанию ID).
    /// </summary>
    public sealed record Candidate(IReadOnlyList<RootChoice> Roots, IReadOnlyList<PinChoice> Pins)
    {
        /// <summary>Сумма рангов roots.</summary>
        public int RankSum => Roots.Sum(static root => root.Rank);

        /// <summary>Записи «ID версия root ранг» / «ID версия pin» в стабильном порядке ID.</summary>
        public IReadOnlyList<string> Catalog =>
            [.. Roots.Select(static root => (root.Id, Line: $"{root.Id} {root.Version} root {root.Rank}"))
                .Concat(Pins.Select(static pin => (pin.Id, Line: $"{pin.Id} {pin.Version} pin")))
                .OrderBy(static entry => entry.Id, Comparer<PackageId>.Default)
                .Select(static entry => entry.Line)];
    }

    /// <summary>Версия root и её ранг свежести (0 — самый свежий пригодный кандидат).</summary>
    public sealed record RootChoice(PackageId Id, PackageVersion Version, int Rank);

    /// <summary>Дополнительный pin.</summary>
    public sealed record PinChoice(PackageId Id, PackageVersion Version);

    /// <summary>
    /// Независимые ранги свежести roots (ТЗ §7 «Метрика свежести»): для каждого root — его пригодные собственные
    /// кандидаты по убыванию NuGet-версии; индекс в списке — ранг. Пригодность — версия входит в индекс применимого
    /// источника, метаданные найдены, скачиваемость подтверждена, assets не опровергают совместимость с TFM; для root —
    /// дополнительно все его собственные диапазоны (<c>packages</c> и, если ID есть в обеих секциях, <c>constraints</c>)
    /// допускают её по правилу root-диапазона. До межпакетных конфликтов; одна версия в двух источниках — один кандидат.
    /// </summary>
    public static IReadOnlyList<PackageVersion>[] Rankings(InMemorySnapshot snapshot, Requirements requirements)
    {
        var result = new IReadOnlyList<PackageVersion>[requirements.Roots.Count];
        for (var i = 0; i < requirements.Roots.Count; i++)
        {
            var root = requirements.Roots[i];
            var own = OwnRanges(root);
            var versions = ListedVersions(snapshot, root.Id)
                .Where(version => IsEligible(snapshot, requirements.TargetFramework, root.Id, version))
                .Where(version => own.All(range => range.SatisfiesAsRoot(version, requirements.Prerelease)))
                .OrderByDescending(static version => version)
                .ToArray();
            result[i] = versions;
        }

        return result;
    }

    /// <summary>
    /// Перечисляет все допустимые состояния: комбинации версий roots из независимых рангов × множества pins размера
    /// 0..<paramref name="maxPins"/> из пар «не-root ID, пригодная версия» репозитория <paramref name="repositoryIds"/>
    /// (подмножества с повтором ID пропускаются). Для каждой комбинации выполняется естественное разрешение, проверка
    /// графа и отбор по правилу «построен, без нарушений, все pins достигаются»; <paramref name="evaluated"/> считает
    /// эти вызовы. Одно перечисление обслуживает обе стратегии.
    /// </summary>
    public static IReadOnlyList<Candidate> Enumerate(
        InMemorySnapshot snapshot,
        IReadOnlyList<PackageId> repositoryIds,
        Requirements requirements,
        int maxPins,
        ref long evaluated)
    {
        EnsureCompleteData(snapshot, [.. repositoryIds, .. requirements.Roots.Select(static root => root.Id)]);
        var resolver = new NaturalResolver(snapshot, requirements.TargetFramework, requirements.Prerelease);
        var rankings = Rankings(snapshot, requirements);
        var target = requirements.TargetFramework;

        var candidates = new List<Candidate>();
        long resolutions = 0;
        foreach (var combo in Combinations(rankings))
        {
            var rootVersions = new Dictionary<PackageId, PackageVersion>();
            var choices = new RootChoice[requirements.Roots.Count];
            for (var i = 0; i < requirements.Roots.Count; i++)
            {
                rootVersions[requirements.Roots[i].Id] = combo[i];
                choices[i] = new RootChoice(requirements.Roots[i].Id, combo[i], RankOf(rankings[i], combo[i]));
            }

            // Вселенная pins — пригодные версии не-root пакетов замыкания комбинации roots: pin вне замыкания не
            // достигается ни в каком состоянии (достижимость зависит только от рёбер пригодных версий) и допустимым
            // состоянием быть не может. По возрастанию ID и версии.
            var universe = Closure(snapshot, requirements, combo, rankings)
                .Where(id => repositoryIds.Any(repositoryId => repositoryId.Equals(id)) && !requirements.IsRoot(id))
                .SelectMany(id => ListedVersions(snapshot, id)
                    .Where(version => IsEligible(snapshot, target, id, version))
                    .Select(version => new PinChoice(id, version)))
                .OrderBy(static pin => pin.Id, Comparer<PackageId>.Default)
                .ThenBy(static pin => pin.Version)
                .ToArray();

            var chosen = new List<PinChoice>();
            Expand(0);
            void Expand(int next)
            {
                resolutions++;
                var pins = new Dictionary<PackageId, PackageVersion>();
                foreach (var pin in chosen)
                {
                    pins[pin.Id] = pin.Version;
                }

                var result = resolver.Resolve(requirements, rootVersions, pins);
                if (result.Outcome is ResolutionOutcome.Converged && result.Violations.Count == 0 && result.UnreachablePins.Count == 0)
                {
                    candidates.Add(new Candidate(choices, [.. chosen]));
                }

                if (chosen.Count == maxPins)
                {
                    return;
                }

                for (var item = next; item < universe.Length; item++)
                {
                    if (chosen.Any(pin => pin.Id.Equals(universe[item].Id)))
                    {
                        continue;
                    }

                    chosen.Add(universe[item]);
                    Expand(item + 1);
                    chosen.RemoveAt(chosen.Count - 1);
                }
            }
        }

        evaluated += resolutions;
        return candidates;
    }

    // Замыкание данных версий roots по рёбрам пригодных версий (у root — своя версия, у остальных — все пригодные):
    // ID, достижимые от roots хотя бы в одном состоянии.
    private static HashSet<PackageId> Closure(
        InMemorySnapshot snapshot,
        Requirements requirements,
        PackageVersion[] combo,
        IReadOnlyList<PackageVersion>[] rankings)
    {
        var target = requirements.TargetFramework;
        var seen = new HashSet<PackageId>();
        var queue = new Queue<PackageId>();
        var rootVersionsById = new Dictionary<PackageId, PackageVersion>();
        for (var i = 0; i < requirements.Roots.Count; i++)
        {
            rootVersionsById[requirements.Roots[i].Id] = combo[i];
            queue.Enqueue(requirements.Roots[i].Id);
        }

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!seen.Add(id))
            {
                continue;
            }

            var versions = rootVersionsById.TryGetValue(id, out var rootVersion)
                ? [rootVersion]
                : ListedVersions(snapshot, id).Where(version => IsEligible(snapshot, target, id, version)).ToArray();
            foreach (var dependency in versions.SelectMany(version => DependenciesOf(snapshot, target, id, version)))
            {
                queue.Enqueue(dependency);
            }
        }

        return seen;
    }

    // Зависимости пригодной версии для целевого TFM: применимая группа — с точным TFM, иначе ближайшая совместимая
    // по правилам NuGet; групп нет — зависимостей нет.
    private static IReadOnlyList<PackageId> DependenciesOf(InMemorySnapshot snapshot, NuGetFramework target, PackageId id, PackageVersion version)
    {
        foreach (var source in snapshot.GetSources(id))
        {
            var index = snapshot.GetVersionIndex(source, id);
            if (index is null || !index.Versions.Contains(version))
            {
                continue;
            }

            var identity = new SourcedPackageIdentity(source, id, version);
            if (snapshot.GetVersionMetadata(identity) is not PackageVersionMetadataState.Found { Metadata.DependencyGroups: DependencyGroupSet.Known known }
                || !snapshot.GetAvailability(identity).IsConfirmed)
            {
                continue;
            }

            var group = known.Groups.FirstOrDefault(candidate => candidate.Framework.Equals(target)) ?? known.Groups.GetNearest(target);
            return group is null ? [] : [.. group.Dependencies.Select(static dependency => dependency.Id)];
        }

        return [];
    }

    /// <summary>Лучшее допустимое состояние по цели §7 либо <see langword="null"/>, если допустимых нет.</summary>
    public static Candidate? Best(IReadOnlyList<Candidate> candidates, OptimizationStrategy strategy)
    {
        Candidate? best = null;
        foreach (var candidate in candidates)
        {
            if (best is null || Compare(candidate, best, strategy) < 0)
            {
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>
    /// Целевая функция ТЗ §7 по тексту раздела: <c>minimal</c> — меньше pins, затем свежее roots; <c>latest</c> —
    /// свежее roots, затем меньше pins; при прочих равных — ниже версии pins. Свежесть — сумма рангов по фиксированному
    /// набору roots. При равной сумме и числе pins — предпочтение более свежим root-версиям в стабильном порядке ID,
    /// затем минимальным pin-версиям в стабильном порядке ID. Меньше — лучше.
    /// </summary>
    public static int Compare(Candidate left, Candidate right, OptimizationStrategy strategy)
    {
        var minimal = strategy == OptimizationStrategy.Minimal;
        var primary = minimal ? left.Pins.Count.CompareTo(right.Pins.Count) : left.RankSum.CompareTo(right.RankSum);
        if (primary != 0)
        {
            return primary;
        }

        var secondary = minimal ? left.RankSum.CompareTo(right.RankSum) : left.Pins.Count.CompareTo(right.Pins.Count);
        if (secondary != 0)
        {
            return secondary;
        }

        for (var i = 0; i < left.Roots.Count; i++)
        {
            var byRoot = left.Roots[i].Rank.CompareTo(right.Roots[i].Rank);
            if (byRoot != 0)
            {
                return byRoot;
            }
        }

        return ComparePins(left.Pins, right.Pins);
    }

    /// <summary>Каталог результата поиска в тех же записях, что <see cref="Candidate.Catalog"/>.</summary>
    public static IReadOnlyList<string> CatalogOf(SearchResult result) =>
        [.. result.Catalog
            .Select(static entry => (entry.Id, Line: entry switch
            {
                CatalogEntry.Root root => $"{root.Id} {root.Version} root {root.Rank}",
                CatalogEntry.Pin pin => $"{pin.Id} {pin.Version} pin",
                _ => throw new InvalidOperationException($"Неизвестный вид записи каталога: {entry.Kind}."),
            }))
            .OrderBy(static entry => entry.Id, Comparer<PackageId>.Default)
            .Select(static entry => entry.Line)];

    // Вектор pins по объединению ID обоих множеств в стабильном порядке ID: на каждом ID «pin отсутствует» лучше,
    // чем «pin есть»; если pin есть у обоих — лучше меньшая NuGet-версия.
    private static int ComparePins(IReadOnlyList<PinChoice> left, IReadOnlyList<PinChoice> right)
    {
        var ids = left.Select(static pin => pin.Id)
            .Concat(right.Select(static pin => pin.Id))
            .Distinct()
            .Order(Comparer<PackageId>.Default);
        foreach (var id in ids)
        {
            var leftPin = left.FirstOrDefault(pin => pin.Id.Equals(id));
            var rightPin = right.FirstOrDefault(pin => pin.Id.Equals(id));
            if (leftPin is null || rightPin is null)
            {
                return leftPin is null ? -1 : 1;
            }

            var byVersion = leftPin.Version.CompareTo(rightPin.Version);
            if (byVersion != 0)
            {
                return byVersion;
            }
        }

        return 0;
    }

    private static IReadOnlyList<PackageVersionRange> OwnRanges(RootRequirement root) =>
        root.ConstraintRange is { } constraint ? [root.Range, constraint] : [root.Range];

    private static int RankOf(IReadOnlyList<PackageVersion> ranking, PackageVersion version)
    {
        for (var i = 0; i < ranking.Count; i++)
        {
            if (ranking[i].Equals(version))
            {
                return i;
            }
        }

        throw new InvalidOperationException($"Версия {version} не входит в ранговый список.");
    }

    private static IEnumerable<PackageVersion[]> Combinations(IReadOnlyList<PackageVersion>[] rankings)
    {
        var index = new int[rankings.Length];
        if (rankings.Any(static ranking => ranking.Count == 0))
        {
            yield break;
        }

        while (true)
        {
            var current = new PackageVersion[rankings.Length];
            for (var i = 0; i < rankings.Length; i++)
            {
                current[i] = rankings[i][index[i]];
            }

            yield return current;

            var position = 0;
            while (position < index.Length && ++index[position] == rankings[position].Count)
            {
                index[position] = 0;
                position++;
            }

            if (position == index.Length)
            {
                yield break;
            }
        }
    }

    // Все версии ID в индексах применимых источников, по возрастанию; одна версия в двух источниках — один раз.
    private static IReadOnlyList<PackageVersion> ListedVersions(InMemorySnapshot snapshot, PackageId id) =>
        [.. snapshot.GetSources(id)
            .Select(source => snapshot.GetVersionIndex(source, id))
            .Where(static index => index is not null)
            .SelectMany(static index => index!.Versions)
            .Distinct()
            .Order(Comparer<PackageVersion>.Default)];

    // Независимая пригодность версии (ТЗ §6.1 п. 5, §7, §10.2 п. 2): входит в индекс применимого источника;
    // метаданные найдены и зависимости известны; скачиваемость из этого источника подтверждена; assets неизвестны
    // (совместимость не опровергнута), либо lib/ref папок нет (meta-пакет), либо ближайшая папка совместима с TFM.
    private static bool IsEligible(InMemorySnapshot snapshot, NuGetFramework target, PackageId id, PackageVersion version)
    {
        foreach (var source in snapshot.GetSources(id))
        {
            var index = snapshot.GetVersionIndex(source, id);
            if (index is null || !index.Versions.Contains(version))
            {
                continue;
            }

            var identity = new SourcedPackageIdentity(source, id, version);
            if (snapshot.GetVersionMetadata(identity) is not PackageVersionMetadataState.Found { Metadata.DependencyGroups: DependencyGroupSet.Known } found)
            {
                continue;
            }

            if (!snapshot.GetAvailability(identity).IsConfirmed)
            {
                continue;
            }

            var assets = (PackageAssets.Known)found.Metadata.Assets;
            var lib = FrameworksOf(assets, PackageAssetFolder.Lib);
            var reference = FrameworksOf(assets, PackageAssetFolder.Ref);
            if (lib.Count == 0 && reference.Count == 0)
            {
                return true;
            }

            var reducer = new FrameworkReducer();
            return (lib.Count > 0 && reducer.GetNearest(target, lib) is not null)
                || (reference.Count > 0 && reducer.GetNearest(target, reference) is not null);
        }

        return false;
    }

    private static IReadOnlyList<NuGetFramework> FrameworksOf(PackageAssets.Known assets, string folder) =>
        [.. assets.Folders.Where(candidate => candidate.Folder == folder).SelectMany(static candidate => candidate.Frameworks)];

    // Оракул применим только к полным данным: все источники доступны, индексы собраны и полны, а одна версия в
    // разных источниках имеет одни и те же метаданные.
    private static void EnsureCompleteData(InMemorySnapshot snapshot, IEnumerable<PackageId> ids)
    {
        foreach (var id in ids)
        {
            var sources = snapshot.GetSources(id);
            foreach (var source in sources)
            {
                if (snapshot.GetSourceState(source) is not SourceState.Available)
                {
                    throw new InvalidOperationException($"Оракул применим только к доступным источникам: {source.Name} недоступен для {id}.");
                }

                var index = snapshot.GetVersionIndex(source, id);
                if (index is null || !index.Completeness.IsComplete)
                {
                    throw new InvalidOperationException($"Оракул применим только к собранным и полным индексам: {id} в {source.Name}.");
                }
            }

            foreach (var version in ListedVersions(snapshot, id))
            {
                var live = sources
                    .Where(source => snapshot.GetVersionIndex(source, id)!.Versions.Contains(version))
                    .Select(source => new SourcedPackageIdentity(source, id, version))
                    .Where(identity => snapshot.GetAvailability(identity).IsConfirmed)
                    .Select(identity => snapshot.GetVersionMetadata(identity))
                    .OfType<PackageVersionMetadataState.Found>()
                    .Select(static found => found.Metadata)
                    .ToArray();
                for (var i = 1; i < live.Length; i++)
                {
                    if (!SameMetadata(live[0], live[i]))
                    {
                        throw new InvalidOperationException($"Оракул неприменим: метаданные {id} {version} в разных источниках расходятся.");
                    }
                }
            }
        }
    }

    private static bool SameMetadata(PackageVersionMetadata left, PackageVersionMetadata right) =>
        left.DependencyGroups is DependencyGroupSet.Known leftGroups
        && right.DependencyGroups is DependencyGroupSet.Known rightGroups
        && leftGroups.Groups.Count == rightGroups.Groups.Count
        && leftGroups.Groups.All(group => rightGroups.Groups.Any(other => other.Framework.Equals(group.Framework) && other.Dependencies.SequenceEqual(group.Dependencies)))
        && left.Assets.Equals(right.Assets);
}
