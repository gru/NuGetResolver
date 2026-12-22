using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Ключ состояния поиска: версии всех roots (в стабильном порядке ID) и pins (по возрастанию ID).</summary>
internal sealed class SearchStateKey : IEquatable<SearchStateKey>
{
    public SearchStateKey(PackageVersion[] roots, PinStep[] pins)
    {
        Roots = roots;
        Pins = pins;
    }

    /// <summary>Версии roots — по одному на root, в порядке <see cref="Requirements.Roots"/>.</summary>
    public PackageVersion[] Roots { get; }

    /// <summary>Pins на не-root пакеты, по возрастанию ID.</summary>
    public PinStep[] Pins { get; }

    /// <inheritdoc />
    public bool Equals(SearchStateKey? other) =>
        other is not null && Roots.AsSpan().SequenceEqual(other.Roots) && Pins.AsSpan().SequenceEqual(other.Pins);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SearchStateKey other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(ValueEquality.Hash(Roots), ValueEquality.Hash(Pins));
}

/// <summary>Классификация состояния.</summary>
internal enum StateKind
{
    /// <summary>Допустимое состояние — кандидат в лучшее решение; не расширяется.</summary>
    Valid = 0,

    /// <summary>Граф без нарушений, но есть недостижимые pins: не цель и не расширяется.</summary>
    NoTarget = 1,

    /// <summary>Есть дети — расширяется добавлением одного pin-а.</summary>
    Expandable = 2,

    /// <summary>Детей нет — тупик.</summary>
    DeadEnd = 3,
}

/// <summary>
/// Запись кеша состояний: допустимость, список детей (или признак «не расширять»); полный
/// <see cref="ResolutionResult"/> держится только у лучшего решения и у допустимого состояния до первого рассмотрения.
/// </summary>
internal sealed class StateEntry
{
    public static readonly StateEntry NoTarget = new(StateKind.NoTarget, []);

    public static readonly StateEntry DeadEnd = new(StateKind.DeadEnd, []);

    private StateEntry(StateKind kind, IReadOnlyList<PinStep> children, ResolutionResult? result = null)
    {
        Kind = kind;
        Children = children;
        Result = result;
    }

    /// <summary>Классификация состояния.</summary>
    public StateKind Kind { get; }

    /// <summary>Дети: пакет и версия pin-а, в порядке перебора.</summary>
    public IReadOnlyList<PinStep> Children { get; }

    /// <summary>Результат допустимого состояния — до первого рассмотрения, затем <see langword="null"/>.</summary>
    public ResolutionResult? Result { get; set; }

    public static StateEntry Valid(ResolutionResult result) => new(StateKind.Valid, [], result);

    public static StateEntry Expandable(IReadOnlyList<PinStep> children) => new(StateKind.Expandable, children);
}

/// <summary>Элемент блокирующей неполноты с его нижней оценкой: неполнота, которая могла бы изменить результат.</summary>
internal sealed class BlockingEntry
{
    public BlockingEntry(IncompletenessItem item, SearchBound bound, bool keepIfEqual, IReadOnlyList<VersionConstraint> constraints)
    {
        Item = item;
        Bound = bound;
        KeepIfEqual = keepIfEqual;
        Constraints = constraints;
    }

    /// <summary>Элемент неполноты — вид и диагностика с адресом.</summary>
    public IncompletenessItem Item { get; }

    /// <summary>Нижняя оценка решений, на которые элемент мог бы повлиять.</summary>
    public SearchBound Bound { get; }

    /// <summary>
    /// Блокирует и при оценке, равной лучшему решению: только у элементов доменов roots и результатов состояний —
    /// у root равные числа означают другое, более свежее решение, у состояния — само лучшее решение.
    /// </summary>
    public bool KeepIfEqual { get; set; }

    /// <summary>Диапазоны, действующие на пакет элемента, с источниками.</summary>
    public IReadOnlyList<VersionConstraint> Constraints { get; }
}

/// <summary>
/// Блокирующая неполнота трёх источников (домены roots, результаты состояний, кандидаты в pins): по одному элементу
/// на вид неполноты с наименьшей нижней оценкой, с которой он встречался.
/// </summary>
internal sealed class BlockingTracker
{
    private readonly SearchObjective _objective;
    private readonly Dictionary<IncompletenessItem, BlockingEntry> _entries = [];

    public BlockingTracker(SearchObjective objective)
    {
        _objective = objective;
    }

    /// <summary>Все элементы; порядок не определён — сборка результата упорядочивает их по диагностике.</summary>
    public IReadOnlyList<BlockingEntry> Entries => [.. _entries.Values];

    public void Add(IncompletenessItem item, SearchBound bound, bool keepIfEqual, IReadOnlyList<VersionConstraint> constraints)
    {
        if (_entries.TryGetValue(item, out var existing))
        {
            var comparison = _objective.Compare(bound, existing.Bound);
            if (comparison < 0)
            {
                _entries[item] = new BlockingEntry(item, bound, keepIfEqual, constraints);
            }
            else if (comparison == 0)
            {
                existing.KeepIfEqual |= keepIfEqual;
            }

            return;
        }

        _entries[item] = new BlockingEntry(item, bound, keepIfEqual, constraints);
    }
}

/// <summary>Состояние, нарушения которого входят в конфликты результата: первичное (без pins) или тупик.</summary>
internal sealed class StateConflict
{
    public StateConflict(SearchStateKey key, IReadOnlyList<RuleViolation> violations, bool hasBlockingGaps)
    {
        Key = key;
        Violations = violations;
        HasBlockingGaps = hasBlockingGaps;
    }

    /// <summary>Состояние.</summary>
    public SearchStateKey Key { get; }

    /// <summary>Нарушения, как их построило естественное разрешение: итог каждого — по собственной неполноте результата.</summary>
    public IReadOnlyList<RuleViolation> Violations { get; }

    /// <summary>
    /// Есть ли у результата состояния блокирующая неполнота — хотя бы о пакете вне состояния: тогда итог нарушений
    /// «не подтверждено», и при доказанном отсутствии решения поиск перерисовывает их доказанными (<see cref="SearchEngine.RenderProven"/>).
    /// </summary>
    public bool HasBlockingGaps { get; }
}

/// <summary>Найденное допустимое решение: версии roots, pins, результат естественного разрешения и оценка.</summary>
internal sealed class Solution
{
    public required PackageVersion[] Roots { get; init; }

    public required PinStep[] Pins { get; init; }

    public required ResolutionResult Result { get; init; }

    public required SearchBound Bound { get; init; }

    /// <summary>Ключ состояния.</summary>
    public SearchStateKey Key => new(Roots, Pins);
}

/// <summary>Итог перебора до сборки результата.</summary>
internal sealed class SearchRun
{
    public required Solution? Best { get; init; }

    public required SearchStopReason StopReason { get; init; }

    public required int StatesEvaluated { get; init; }

    public required int ValidFound { get; init; }

    public required IReadOnlyList<BlockingEntry> Blocking { get; init; }

    public required IReadOnlyList<StateConflict> Conflicts { get; init; }

    /// <summary>Встречался ли предел применений шага итерации естественного разрешения.</summary>
    public required bool IterationLimitHit { get; init; }

    /// <summary>Встречался ли предел локальных проверок точного поиска.</summary>
    public required bool ProbeLimitHit { get; init; }
}

/// <summary>
/// Движок поиска задачи 3: перебор комбинаций версий roots с распространением ограничений (MRV, свежие версии первыми)
/// и итеративное углубление по числу pins внутри комбинации. Каждое состояние оценивается одним вызовом
/// <see cref="NaturalResolver"/>, мемоизируется по ключу (ρ, π) и отсекается по нижней оценке (<see cref="SearchObjective"/>):
/// ветвь отсекается, только когда её оценка строго хуже действующего решения.
/// </summary>
/// <remarks>
/// <para>Пространство конечно и полно: версии roots — из конечных <c>Ranking(r)</c>; pins — на не-root вершинах
/// потенциального графа в пригодных версиях; каждый шаг вниз либо назначает ещё не назначенный root, либо добавляет
/// ровно один pin на новый ID, поэтому каждый путь конечен. Уровень k комбинации прекращается: найдено решение;
/// <c>ComboBound(ρ, k)</c> хуже действующего решения; на уровне нет новых расширяемых состояний (пространство
/// исчерпано); предел.</para>
/// <para>Завершимость обхода: перебор идёт по множествам pins, а не по порядкам их добавления. Уровень k расширяет
/// ровно состояния с k−1 pins, впервые оценённые на уровне k−1 (<see cref="Levels"/>); состояние с k pins на уровне
/// k оценивается один раз, сколько бы родителей ни вело к нему. Поэтому число посещений-потомков за вызов не
/// превосходит суммы чисел детей оценённых состояний, а не числа упорядоченных последовательностей pins, и
/// <see cref="SearchOptions.MaxStates"/> ограничивает работу перебора целиком. Отмена — не предел:
/// <see cref="OperationCanceledException"/>, результат не выдаётся.</para>
/// <para>Не потокобезопасен: один экземпляр на вызов поиска; статического состояния нет.</para>
/// </remarks>
internal sealed class SearchEngine
{
    private readonly Requirements _requirements;
    private readonly NaturalResolver _resolver;
    private readonly CandidateCatalog _catalog;
    private readonly SearchObjective _objective;
    private readonly SearchDomains _domains;
    private readonly SearchOptions _options;
    private readonly CancellationToken _token;
    private readonly Dictionary<PackageId, int> _positions;
    private readonly Dictionary<SearchStateKey, StateEntry> _cache = [];
    private readonly Dictionary<SearchStateKey, StateConflict> _conflicts = [];
    private readonly BlockingTracker _blocking;

    private Solution? _best;
    private int _statesEvaluated;
    private int _validFound;
    private SearchStopReason _halt = SearchStopReason.Exhausted;
    private bool _naturalLimitHit;
    private bool _iterationLimitHit;
    private bool _probeLimitHit;

    public SearchEngine(
        Requirements requirements,
        NaturalResolver resolver,
        CandidateCatalog catalog,
        SearchObjective objective,
        SearchDomains domains,
        SearchOptions options,
        CancellationToken cancellationToken)
    {
        _requirements = requirements;
        _resolver = resolver;
        _catalog = catalog;
        _objective = objective;
        _domains = domains;
        _options = options;
        _token = cancellationToken;
        _blocking = new BlockingTracker(objective);
        _positions = [];
        for (var i = 0; i < requirements.Roots.Count; i++)
        {
            _positions[requirements.Roots[i].Id] = i;
        }
    }

    /// <summary>Лучшее найденное решение на данный момент.</summary>
    public Solution? Best => _best;

    private bool Stopped => _halt != SearchStopReason.Exhausted;

    /// <summary>
    /// Блокирующая неполнота доменов roots: каждый элемент <c>D(r).Incompleteness</c> с оценкой «0 pins, r := эта версия
    /// (её ранг — число пригодных версий старше неё), остальные roots не назначены».
    /// </summary>
    public void RecordRootIncompleteness()
    {
        for (var i = 0; i < _domains.Roots.Count; i++)
        {
            var root = _domains.Roots[i];
            var constraints = SolverText.OrderConstraints(_requirements.GetUserConstraints(root.Requirement.Id));
            foreach (var item in root.Candidates.Incompleteness)
            {
                if (item.BlocksProof)
                {
                    _blocking.Add(item, _objective.RootItemBound(i, item.Diagnostic.Version?.Version), keepIfEqual: true, constraints);
                }
            }
        }
    }

    /// <summary>Перебирает всё пространство, что не отсечено оценкой; останавливается по пределам или отмене.</summary>
    public SearchRun Run()
    {
        var roots = new PackageVersion?[_requirements.Roots.Count];
        var domains = _domains.Roots.Select(static root => root.Ranking.ToList()).ToArray();
        Combos(roots, domains);
        return new SearchRun
        {
            Best = _best,
            StopReason = SearchStopReasons.Combine(_halt, _naturalLimitHit ? SearchStopReason.NaturalResolutionLimit : SearchStopReason.Exhausted),
            StatesEvaluated = _statesEvaluated,
            ValidFound = _validFound,
            Blocking = _blocking.Entries,
            Conflicts = [.. _conflicts.Values],
            IterationLimitHit = _iterationLimitHit,
            ProbeLimitHit = _probeLimitHit,
        };
    }

    /// <summary>
    /// Естественное разрешение состояния вне счётчика <see cref="SearchOptions.MaxStates"/> — для проверки удаления pin-а.
    /// </summary>
    public ResolutionResult ResolveUncounted(PackageVersion[] roots, PinStep[] pins)
    {
        var result = _resolver.Resolve(Context(new SearchStateKey(roots, pins)), provenConflicts: true);
        NoteOutcome(result);
        return result;
    }

    /// <summary>
    /// Есть ли у результата состояния блокирующая неполнота, относящаяся к состоянию (<see cref="StateDescription.Covers"/>):
    /// только такая мешает доказать необходимость pin-а — нарушения без него в возможном мире с недостающими данными
    /// могли бы исчезнуть.
    /// </summary>
    public bool BlocksPinNecessity(ResolutionResult result, PackageVersion[] roots, PinStep[] pins) =>
        _domains.Describe(Context(new SearchStateKey(roots, pins)), result, _token).Covers(result);

    /// <summary>
    /// Нарушения состояния, отрисованные с доказанным итогом и при собственной неполноте результата: вся она относится
    /// к пакетам, не способным изменить граф состояния (<see cref="StateDescription.Covers"/>) — для
    /// <see cref="SearchStatus.Unsatisfiable"/> и обоснования pin-а. Без графа исход и его нарушения те же.
    /// </summary>
    public ResolutionResult ResolveProven(PackageVersion[] roots, PinStep[] pins)
    {
        var result = _resolver.Resolve(Context(new SearchStateKey(roots, pins)), provenConflicts: true, forceProven: true);
        NoteOutcome(result);
        return result;
    }

    /// <summary>Нарушения состояния, отрисованные с недоказанным итогом — для <see cref="SearchStatus.IncompleteMetadata"/>.</summary>
    public IReadOnlyList<RuleViolation> RenderUnproven(SearchStateKey key) =>
        OutcomeViolations(_resolver.Resolve(Context(key), provenConflicts: false));

    /// <summary>
    /// Нарушения состояния для конфликта доказанного отсутствия решения: как их построило разрешение, а если у
    /// результата была блокирующая неполнота (итог «не подтверждено») — заново с доказанным итогом: поиск установил,
    /// что вся она к состоянию не относится.
    /// </summary>
    public IReadOnlyList<RuleViolation> RenderProven(StateConflict conflict) =>
        conflict.HasBlockingGaps ? OutcomeViolations(ResolveProven(conflict.Key.Roots, conflict.Key.Pins)) : conflict.Violations;

    /// <summary>
    /// Нарушения состояния для конфликтов: нарушения графа; для исхода без графа (<see cref="ResolutionOutcome.NoFixedPoint"/>,
    /// <see cref="ResolutionOutcome.Inconclusive"/>) — его итоговая диагностика как нарушение правила 7, чтобы
    /// доказанный отказ объяснялся конфликтом, а не пустым списком.
    /// </summary>
    internal static IReadOnlyList<RuleViolation> OutcomeViolations(ResolutionResult result) =>
        result.Violations.Count > 0 || result.Outcome is not (ResolutionOutcome.NoFixedPoint or ResolutionOutcome.Inconclusive)
            ? result.Violations
            : [.. result.Diagnostics
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(static diagnostic => new RuleViolation(
                    GraphRule.NoSilentConflictBypass,
                    ViolationKind.DependencyCycleDetected,
                    diagnostic.Constraints,
                    diagnostic.Package,
                    diagnostic,
                    diagnostic.Message))];

    // Комбинации roots: пока есть неназначенные roots — root с наименьшим текущим доменом (MRV; ничья — стабильный
    // порядок ID), значения от самых свежих. После r := v из доменов остальных roots вычёркиваются версии, не
    // удовлетворяющие прямым рёбрам v на эти roots; пустой домен — возврат. Перед рекурсией: ComboBound(ρ′, 0) хуже
    // best — значение v и все следующие отсекаются (ранг назначаемого root от свежих к старым только растёт).
    // Отсечение везде строгое (Compare > 0): при равной оценке ветвь не отсекается. Равенство оценки действующему
    // решению возможно лишь у самого этого решения, достигнутого другим порядком добавления pins, — цель §7 полный
    // (два разных состояния комбинации различаются вектором pins, две комбинации — вектором рангов), — и такое
    // посещение ложится в кеш, ничего не оценивая.
    private void Combos(PackageVersion?[] roots, List<PackageVersion>[] domains)
    {
        if (CheckLimits())
        {
            return;
        }

        var position = -1;
        for (var i = 0; i < domains.Length; i++)
        {
            if (roots[i] is null && (position < 0 || domains[i].Count < domains[position].Count))
            {
                position = i;
            }
        }

        if (position < 0)
        {
            Levels(roots);
            return;
        }

        foreach (var version in domains[position])
        {
            roots[position] = version;
            var pruned = _best is not null && _objective.Compare(_objective.ComboBound(roots, 0), _best.Bound) > 0;
            if (!pruned)
            {
                var next = ForwardCheck(domains, position, version, roots);
                if (next is not null)
                {
                    Combos(roots, next);
                }
            }

            roots[position] = null;
            if (pruned || Stopped)
            {
                return;
            }
        }
    }

    // Распространение ограничений после roots[position] := version: рёбра выбранной версии на прочие roots. Уже
    // назначенный root обязан удовлетворять ребру (фиксированный пакет удовлетворяет каждому ребру — как проверяет
    // валидатор), неназначенному — из его домена вычёркиваются версии, ребро не удовлетворяющие. Возвращает те же
    // домены, если менять ничего не нужно, и null при противоречии.
    private List<PackageVersion>[]? ForwardCheck(List<PackageVersion>[] domains, int position, PackageVersion version, PackageVersion?[] roots)
    {
        List<PackageVersion>[]? next = null;
        var facts = _catalog.Version(_requirements.Roots[position].Id, version);
        foreach (var dependency in facts.Dependencies)
        {
            if (!_positions.TryGetValue(dependency.Id, out var other) || other == position)
            {
                continue;
            }

            if (roots[other] is { } assigned)
            {
                if (!dependency.Range.Satisfies(assigned))
                {
                    return null;
                }

                continue;
            }

            next ??= [.. domains.Select(static domain => domain.ToList())];
            next[other].RemoveAll(candidate => !dependency.Range.Satisfies(candidate));
            if (next[other].Count == 0)
            {
                return null;
            }
        }

        return next ?? domains;
    }

    // Уровни pins комбинации — итеративное углубление по числу pins, без повторного обхода. Уровень 0 оценивает (ρ, ∅);
    // уровень k ≥ 1 расширяет ровно фронт уровня k−1 — состояния ровно с k−1 pins, впервые оценённые на уровне k−1:
    // каждый ребёнок впервые встречается на уровне своего числа pins (любой путь к нему проходит только через
    // состояния с меньшим числом pins, а каждое из них расширено своим уровнем), поэтому каждое состояние расширяется
    // не более одного раза за вызов, а состояние, достигнутое с разных родителей разными порядками добавления pins,
    // на уровне своего числа pins оценивается один раз — остальные посещения ложатся в кеш. Число посещений не
    // превосходит суммы чисел детей оценённых состояний: предел MaxStates ограничивает и обход, а не только оценки.
    // Стоп: предел; ComboBound(ρ, k) > best; найдено решение (большие k дают тот же rank и больше pins); фронт пуст —
    // пространство исчерпано.
    private void Levels(PackageVersion?[] roots)
    {
        var rootVersions = roots.Select(static version => version!).ToArray();
        List<SearchStateKey> frontier = [];
        for (var level = 0; ; level++)
        {
            if (CheckLimits())
            {
                return;
            }

            if (_best is not null && _objective.Compare(_objective.ComboBound(roots, level), _best.Bound) > 0)
            {
                return;
            }

            var next = new List<SearchStateKey>();
            var found = false;
            if (level == 0)
            {
                if (!Visit(new SearchStateKey(rootVersions, []), _objective.Bound(roots, []), next, ref found))
                {
                    return;
                }
            }
            else
            {
                // Родитель расширяемого состояния после своей оценки мог стать хуже best (best найден позже): все его
                // дети тоже хуже, и их перебор пропускается.
                foreach (var parent in frontier.Where(parent => !WorseThanBest(roots, parent.Pins)))
                {
                    foreach (var step in _cache[parent].Children)
                    {
                        var pins = Insert(parent.Pins, step);
                        if (!Visit(new SearchStateKey(rootVersions, pins), _objective.Bound(roots, pins), next, ref found))
                        {
                            return;
                        }
                    }
                }
            }

            if (Stopped || found || next.Count == 0)
            {
                return;
            }

            frontier = next;
        }
    }

    private bool WorseThanBest(PackageVersion?[] roots, PinStep[] pins) =>
        _best is not null && _objective.Compare(_objective.Bound(roots, pins), _best.Bound) > 0;

    // Посещение состояния: отмена; время; Bound > best — отсечь; кеш — состояние уже оценено на этом уровне с
    // другого родителя, повторно не рассматривается. При промахе — предел состояний, одно естественное разрешение,
    // неполнота состояния, классификация и дети — один раз, в кеш. Допустимое состояние рассматривается единственный
    // раз, расширяемое попадает во фронт своего уровня. Возвращает <see langword="false"/>, когда поиск остановлен.
    private bool Visit(SearchStateKey key, SearchBound bound, List<SearchStateKey> frontier, ref bool found)
    {
        if (CheckLimits())
        {
            return false;
        }

        if (_best is not null && _objective.Compare(bound, _best.Bound) > 0)
        {
            return true;
        }

        if (_cache.ContainsKey(key))
        {
            return true;
        }

        if (_statesEvaluated == _options.MaxStates)
        {
            Stop(SearchStopReason.StateLimit);
            return false;
        }

        var entry = Evaluate(key, bound);
        _cache[key] = entry;
        switch (entry.Kind)
        {
            case StateKind.Valid:
                if (entry.Result is { } result)
                {
                    entry.Result = null;
                    Consider(key, result);
                }

                found = true;
                break;

            case StateKind.Expandable:
                frontier.Add(key);
                break;

            // NoTarget: тот же граф без недостижимых pins — предок с меньшим числом pins — уже рассмотрен.
            // DeadEnd: детей нет.
        }

        return true;
    }

    private StateEntry Evaluate(SearchStateKey key, SearchBound bound)
    {
        var context = Context(key);
        var result = _resolver.Resolve(context, provenConflicts: true);
        _statesEvaluated++;
        NoteOutcome(result);

        var description = _domains.Describe(context, result, _token);

        // (ii) Неполнота, способная изменить естественный выбор и допустимость самого состояния: только относящаяся
        // к состоянию (<see cref="StateDescription.Covers(PackageId?)"/>) — о достигнутых пакетах и о пакетах, чьи
        // данные могли бы изменить естественный выбор здесь (под циклом или под пакетом с собственной неполнотой).
        // Неполнота прочих пакетов (объясняющий проход задачи 2 затрагивает и вершины своего потенциального графа —
        // все пригодные версии) могла бы повлиять лишь на продолжение с новыми pins, где пакет достигнут, — и
        // записывается в том состоянии с его оценкой, как и (iii).
        foreach (var item in result.Incompleteness)
        {
            if (item.BlocksProof && description.Covers(item.Diagnostic.Package))
            {
                _blocking.Add(item, bound, keepIfEqual: true, ActiveOn(result, item.Diagnostic.Package));
            }
        }

        RecordPinCandidates(key, description, bound);

        if (result.Outcome is ResolutionOutcome.Converged)
        {
            if (result.Violations.Count == 0)
            {
                return result.UnreachablePins.Count == 0 ? StateEntry.Valid(result) : StateEntry.NoTarget;
            }

            // Дети — по ответственным пакетам нарушений; (ρ, ∅) и тупик — источники конфликтов.
            var children = description.Children(description.Responsible(result.Violations));
            if (key.Pins.Length == 0 || children.Count == 0)
            {
                RecordConflicts(key, result.Violations, result);
            }

            return children.Count == 0 ? StateEntry.DeadEnd : StateEntry.Expandable(children);
        }

        // NoFixedPoint / Inconclusive / LimitReached: дети — все потенциальные не-root и не закреплённые вершины;
        // исход без графа — не «решения нет», поиск продолжается (pin может разорвать цикл).
        var all = description.Children(description.Vertices);
        var claimsAbsence = result.Outcome is ResolutionOutcome.NoFixedPoint or ResolutionOutcome.Inconclusive;
        if (claimsAbsence && (key.Pins.Length == 0 || all.Count == 0))
        {
            RecordConflicts(key, OutcomeViolations(result), result);
        }

        return all.Count == 0 ? StateEntry.DeadEnd : StateEntry.Expandable(all);
    }

    // (iii) Кандидаты в pins: для каждого достигнутого в состоянии пакета потенциального графа, не root и не
    // закреплённого, — каждый BlocksProof-элемент A(p).Incompleteness. Версия u — только если проходит фильтры (а)–(в);
    // оценка — Bound состояния с добавленным pin-ом (p, u). Пробел источника — |π| + 1: любой кандидат из несобранных
    // данных потребовал бы pin на p. Пакет, не достигнутый в состоянии, пропускается: pin на него недостижим (не цель),
    // а в граф он попадает только через продолжение с новыми pins — и его неполнота записывается в том состоянии, где
    // он достигнут, с оценкой уже этого состояния. Продолжение, отсечённое оценкой, хуже best — и элемент с его оценкой
    // был бы отброшен; продолжение за уровнем найденного решения хуже решения по числу pins. Без графа достижимость
    // неизвестна — все кандидаты считаются достигнутыми: оценка слабее, но остаётся оценкой снизу.
    private void RecordPinCandidates(SearchStateKey key, StateDescription description, SearchBound bound)
    {
        foreach (var candidate in description.Candidates)
        {
            var package = candidate.Package;
            if (!description.IsReached(package))
            {
                continue;
            }

            var constraints = description.PinConstraints(package);
            foreach (var item in candidate.Domain.Incompleteness)
            {
                if (!item.BlocksProof)
                {
                    continue;
                }

                SearchBound itemBound;
                if (item.Diagnostic.Version is { } version)
                {
                    if (!description.PassesRequiredEdges(package, version.Version))
                    {
                        continue;
                    }

                    itemBound = _objective.Bound(key.Roots, Insert(key.Pins, new PinStep(package, version.Version)));
                }
                else
                {
                    itemBound = _objective.BoundWithPinCount(key.Roots, key.Pins, key.Pins.Length + 1);
                }

                _blocking.Add(item, itemBound, keepIfEqual: false, constraints);
            }
        }
    }

    // Найденное решение: очистка от лишних pins (по одному в стабильном порядке ID, с повторным разрешением вне
    // счётчика состояний), затем сравнение с best по цели §7 — строго лучше замена.
    //
    // Проверка удаления выполняется для каждого pin-а каждого найденного решения, но при переборе по уровням не может
    // закончиться удалением: состояние (ρ, π − q) с меньшим числом pins оценено своим уровнем раньше; будь оно
    // допустимой целью без недостижимых pins — решение нашлось бы раньше и с меньшим числом pins, а если оно было
    // отсечено оценкой, то и (ρ, π) хуже действующего решения. Ветка удаления — страховка инварианта «найденное
    // решение не содержит лишнего pin-а» (ТЗ §6.4) на случай изменения порядка перебора; обоснование pin-а
    // (SearchResultBuilder.Justify) опирается на тот же инвариант.
    private void Consider(SearchStateKey key, ResolutionResult result)
    {
        _validFound++;
        var pins = key.Pins;
        while (true)
        {
            var removed = false;
            foreach (var pin in pins)
            {
                var reduced = Remove(pins, pin);
                var without = ResolveUncounted(key.Roots, reduced);
                if (IsTarget(without))
                {
                    pins = reduced;
                    result = without;
                    removed = true;
                    break;
                }
            }

            if (!removed)
            {
                break;
            }
        }

        var bound = _objective.Bound(key.Roots, pins);
        if (pins.Length != key.Pins.Length)
        {
            // Уменьшенный кандидат не проходил через кеш — неполнота его результата входит в (ii).
            foreach (var item in result.Incompleteness)
            {
                if (item.BlocksProof)
                {
                    _blocking.Add(item, bound, keepIfEqual: true, ActiveOn(result, item.Diagnostic.Package));
                }
            }
        }

        if (_best is null || _objective.Compare(bound, _best.Bound) < 0)
        {
            _best = new Solution { Roots = key.Roots, Pins = pins, Result = result, Bound = bound };
        }
    }

    private void RecordConflicts(SearchStateKey key, IReadOnlyList<RuleViolation> violations, ResolutionResult result)
    {
        if (!_conflicts.ContainsKey(key))
        {
            _conflicts[key] = new StateConflict(key, violations, result.Incompleteness.Any(static item => item.BlocksProof));
        }
    }

    private ResolverContext Context(SearchStateKey key) =>
        _resolver.CreateContext(_requirements, RootsOf(key.Roots), PinsOf(key.Pins), _catalog, _token);

    private Dictionary<PackageId, PackageVersion> RootsOf(PackageVersion[] roots)
    {
        var dictionary = new Dictionary<PackageId, PackageVersion>(roots.Length);
        for (var i = 0; i < roots.Length; i++)
        {
            dictionary[_requirements.Roots[i].Id] = roots[i];
        }

        return dictionary;
    }

    private static Dictionary<PackageId, PackageVersion> PinsOf(PinStep[] pins)
    {
        var dictionary = new Dictionary<PackageId, PackageVersion>(pins.Length);
        foreach (var pin in pins)
        {
            dictionary[pin.Id] = pin.Version;
        }

        return dictionary;
    }

    private static IReadOnlyList<VersionConstraint> ActiveOn(ResolutionResult result, PackageId? package) =>
        package is null
            ? []
            : SolverText.OrderConstraints(result.ActiveConstraints
                .Where(constraint => constraint.TargetId.Equals(package))
                .SelectMany<ActiveConstraint, VersionConstraint>(static constraint => constraint switch
                {
                    ActiveConstraint.User user => [user.Constraint],
                    ActiveConstraint.Dependency dependency => [dependency.Constraint],
                    _ => [],
                }));

    private static bool IsTarget(ResolutionResult result) =>
        result.Outcome is ResolutionOutcome.Converged && result.Violations.Count == 0 && result.UnreachablePins.Count == 0;

    private void NoteOutcome(ResolutionResult result)
    {
        if (result.Outcome is ResolutionOutcome.LimitReached limit)
        {
            _naturalLimitHit = true;
            if (limit.Kind == LimitKind.Iterations)
            {
                _iterationLimitHit = true;
            }
            else
            {
                _probeLimitHit = true;
            }
        }
    }

    // Отмена — не лимит: исключение. Время — на каждом посещении состояния через вводимые часы.
    private bool CheckLimits()
    {
        _token.ThrowIfCancellationRequested();
        if (!Stopped && _options.TimeLimit is { } limit && _options.Elapsed!() >= limit)
        {
            Stop(SearchStopReason.TimeLimit);
        }

        return Stopped;
    }

    private void Stop(SearchStopReason reason) => _halt = SearchStopReasons.Combine(_halt, reason);

    /// <summary>Вставляет pin в вектор, сохраняя порядок по ID.</summary>
    internal static PinStep[] Insert(PinStep[] pins, PinStep step)
    {
        var result = new PinStep[pins.Length + 1];
        var i = 0;
        while (i < pins.Length && SearchObjective.StableIdOrder.Compare(pins[i].Id, step.Id) < 0)
        {
            result[i] = pins[i];
            i++;
        }

        result[i] = step;
        Array.Copy(pins, i, result, i + 1, pins.Length - i);
        return result;
    }

    /// <summary>Вектор без данного pin-а.</summary>
    internal static PinStep[] Remove(PinStep[] pins, PinStep step)
    {
        var result = new PinStep[pins.Length - 1];
        var j = 0;
        foreach (var pin in pins)
        {
            if (!pin.Equals(step))
            {
                result[j++] = pin;
            }
        }

        return result;
    }
}
