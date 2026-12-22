using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Закреплённая версия в состоянии поиска: ID пакета и версия.</summary>
internal readonly record struct PinStep(PackageId Id, PackageVersion Version);

/// <summary>
/// Нижняя оценка состояния поиска (частичное назначение версий roots, множество pins): число pins, сумма назначенных
/// рангов, вектор рангов roots (0 у неназначенных) и вектор pins (по возрастанию ID). Каждый компонент не превосходит
/// компонента любого продолжения, поэтому сравнение с действующим решением по цели §7 — безопасное отсечение:
/// ветвь отсекается только когда её оценка строго хуже (<see cref="SearchObjective.Compare"/> даёт больше нуля).
/// </summary>
internal sealed class SearchBound
{
    private readonly int[] _rootRanks;

    public SearchBound(int pinCount, int rankSum, int[] rootRanks, PinStep[] pins)
    {
        PinCount = pinCount;
        RankSum = rankSum;
        _rootRanks = rootRanks;
        Pins = pins;
    }

    /// <summary>Число дополнительных pins или его нижняя оценка.</summary>
    public int PinCount { get; }

    /// <summary>Сумма назначенных рангов roots.</summary>
    public int RankSum { get; }

    /// <summary>Ранг каждого root: назначенный либо 0, если root ещё не назначен.</summary>
    public IReadOnlyList<int> RootRanks => _rootRanks;

    /// <summary>Вектор pins — закреплённые ID с версиями, по возрастанию ID.</summary>
    public IReadOnlyList<PinStep> Pins { get; }

    /// <summary>Лексикографическое сравнение векторов рангов roots (в стабильном порядке ID).</summary>
    public int CompareRootRanks(SearchBound other) => _rootRanks.AsSpan().SequenceCompareTo(other._rootRanks);
}

/// <summary>
/// Целевая функция поиска (ТЗ §7): таблицы рангов свежести roots, полный порядок решений и их нижних оценок.
/// </summary>
/// <remarks>
/// <para>Ранг root — индекс версии в <c>Ranking(r)</c>: пригодные собственные кандидаты по убыванию версии; 0 у самого
/// свежего. Сравнение лексикографическое: <c>minimal</c> — pins, сумма рангов, вектор рангов, вектор pins;
/// <c>latest</c> — сумма рангов, pins, вектор рангов, вектор pins. Вектор рангов сравнивается по roots в стабильном
/// порядке ID (более свежий root с меньшим ID выигрывает). Вектор pins — по объединению ID обоих множеств в
/// стабильном порядке ID: «pin отсутствует» &lt; «pin есть»; если pin есть в обоих — меньше <see cref="PackageVersion.CompareTo"/>
/// (строковых сравнений версий нет).</para>
/// <para>Стабильный порядок ID — <see cref="StableIdOrder"/>, полный и согласованный с равенством <see cref="PackageId"/>.
/// Конвенция «отсутствует &lt; есть» выбрана потому, что только при ней текущий вектор pins — нижняя оценка любого
/// продолжения: продолжение лишь добавляет pins, и на первом отличающемся ID у него «есть» там, где у текущего
/// «отсутствует». При равной сумме рангов и числе pins побеждает закрепление на позднем ID.</para>
/// </remarks>
internal sealed class SearchObjective
{
    private readonly OptimizationStrategy _strategy;
    private readonly IReadOnlyList<RootDomain> _roots;
    private readonly Dictionary<PackageVersion, int>[] _ranks;

    /// <summary>
    /// Создаёт целевую функцию по доменам roots (после загрузки кандидатов: <see cref="RootDomain.Ranking"/> заполнен).
    /// </summary>
    public SearchObjective(OptimizationStrategy strategy, IReadOnlyList<RootDomain> roots)
    {
        _strategy = strategy;
        _roots = roots;
        _ranks = new Dictionary<PackageVersion, int>[roots.Count];
        for (var i = 0; i < roots.Count; i++)
        {
            var table = new Dictionary<PackageVersion, int>();
            for (var rank = 0; rank < roots[i].Ranking.Count; rank++)
            {
                table[roots[i].Ranking[rank]] = rank;
            }

            _ranks[i] = table;
        }
    }

    /// <summary>Стабильный порядок ID: ординально без учёта регистра, как <see cref="PackageId.CompareTo"/>.</summary>
    public static IComparer<PackageId> StableIdOrder => Comparer<PackageId>.Default;

    /// <summary>Число roots.</summary>
    public int RootCount => _roots.Count;

    /// <summary>Ранг версии root (0 — самый свежий пригодный кандидат).</summary>
    public int Rank(int position, PackageVersion version) => _ranks[position][version];

    /// <summary>Число пригодных версий root старше данной — ранг, который получила бы непроверенная версия.</summary>
    public int RankOfUnverified(int position, PackageVersion version) =>
        _roots[position].Ranking.Count(candidate => candidate.CompareTo(version) > 0);

    /// <summary>Оценка состояния: число pins, назначенные ранги и сам вектор pins.</summary>
    public SearchBound Bound(IReadOnlyList<PackageVersion?> rootVersions, IReadOnlyList<PinStep> pins) =>
        BoundWithPinCount(rootVersions, pins, pins.Count);

    /// <summary>Оценка состояния с заданным числом pins (не меньше длины вектора) — нижняя оценка его продолжений.</summary>
    public SearchBound BoundWithPinCount(IReadOnlyList<PackageVersion?> rootVersions, IReadOnlyList<PinStep> pins, int pinCount)
    {
        var ranks = new int[_roots.Count];
        var sum = 0;
        for (var i = 0; i < ranks.Length; i++)
        {
            if (i < rootVersions.Count && rootVersions[i] is { } version)
            {
                ranks[i] = Rank(i, version);
                sum += ranks[i];
            }
        }

        return new SearchBound(pinCount, sum, ranks, [.. pins]);
    }

    /// <summary>Оценка продолжений комбинации roots с данным числом pins: вектор pins пуст.</summary>
    public SearchBound ComboBound(IReadOnlyList<PackageVersion?> rootVersions, int pinCount) =>
        BoundWithPinCount(rootVersions, [], pinCount);

    /// <summary>Оценка элемента неполноты домена root: 0 pins, только этот root назначен на данную версию.</summary>
    public SearchBound RootItemBound(int position, PackageVersion? version)
    {
        var ranks = new int[_roots.Count];
        ranks[position] = version is null ? 0 : RankOfUnverified(position, version);
        return new SearchBound(0, ranks[position], ranks, []);
    }

    /// <summary>
    /// Сравнивает две оценки (или оценку с целью решения) по порядку §7: меньше — лучше. Для нижней оценки и
    /// действующего решения результат больше нуля означает, что ветвь не может дать решение лучше действующего.
    /// </summary>
    public int Compare(SearchBound left, SearchBound right)
    {
        var first = _strategy == OptimizationStrategy.Minimal ? left.PinCount.CompareTo(right.PinCount) : left.RankSum.CompareTo(right.RankSum);
        if (first != 0)
        {
            return first;
        }

        var second = _strategy == OptimizationStrategy.Minimal ? left.RankSum.CompareTo(right.RankSum) : left.PinCount.CompareTo(right.PinCount);
        if (second != 0)
        {
            return second;
        }

        var byRoots = left.CompareRootRanks(right);
        return byRoots != 0 ? byRoots : ComparePins(left.Pins, right.Pins);
    }

    // Вектор pins по объединению ID в стабильном порядке: «отсутствует» < «есть»; в обоих — меньшая версия лучше.
    private static int ComparePins(IReadOnlyList<PinStep> left, IReadOnlyList<PinStep> right)
    {
        int i = 0, j = 0;
        while (i < left.Count || j < right.Count)
        {
            if (j >= right.Count)
            {
                return 1;
            }

            if (i >= left.Count)
            {
                return -1;
            }

            var byId = StableIdOrder.Compare(left[i].Id, right[j].Id);
            if (byId != 0)
            {
                // Меньший ID есть только у одного множества: где он есть — то множество больше.
                return byId < 0 ? 1 : -1;
            }

            var byVersion = left[i].Version.CompareTo(right[j].Version);
            if (byVersion != 0)
            {
                return byVersion;
            }

            i++;
            j++;
        }

        return 0;
    }
}
