using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Естественное разрешение для фиксированных версий roots и набора pins (задача 2; ТЗ §6.2, §10) — строго
/// offline: метаданные читаются только через <see cref="IMetadataSnapshot"/>, никаких обращений к feeds, файла,
/// консоли или часов. Результат — неизменяемое значение: одни и те же аргументы и snapshot дают равный результат.
/// </summary>
/// <remarks>
/// <para><see cref="Resolve"/> находит неподвижную точку шага естественного выбора (минимальная пригодная версия
/// в пересечении входящих диапазонов для каждого достигнутого пакета) и проверяет граф по §6.1; статус поиска
/// (<see cref="SearchStatus"/>) здесь не назначается — это задача поиска с pins. Четыре исхода различаются
/// типами (<see cref="ResolutionOutcome"/>): граф найден, доказано его отсутствие, неопределённость из-за
/// неполноты, остановка по пределу.</para>
/// <para>Не потокобезопасен: один экземпляр на вызов или на поток; экземпляр не хранит состояния между вызовами.</para>
/// </remarks>
public sealed class NaturalResolver
{
    private readonly IMetadataSnapshot _snapshot;
    private readonly NuGetFramework _targetFramework;
    private readonly PrereleasePolicy _prereleasePolicy;
    private readonly NaturalResolutionOptions _options;

    /// <summary>
    /// Создаёт resolver.
    /// </summary>
    /// <param name="snapshot">Стабильный snapshot метаданных — единственный источник данных.</param>
    /// <param name="targetFramework">Целевой TFM — конкретная поддерживаемая платформа.</param>
    /// <param name="prereleasePolicy">Политика prerelease для всех диапазонов разрешения.</param>
    /// <param name="options">Предохранители; по умолчанию <see cref="NaturalResolutionOptions"/> без аргументов.</param>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> или <paramref name="targetFramework"/> равен null.</exception>
    /// <exception cref="ArgumentException"><paramref name="targetFramework"/> — не конкретная поддерживаемая платформа.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="prereleasePolicy"/> — неизвестная политика.</exception>
    public NaturalResolver(IMetadataSnapshot snapshot, NuGetFramework targetFramework, PrereleasePolicy prereleasePolicy, NaturalResolutionOptions? options = null)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        ArgumentNullException.ThrowIfNull(targetFramework);
        if (!TargetFrameworks.IsValid(targetFramework))
        {
            throw new ArgumentException(
                $"Целевой TFM должен быть конкретной поддерживаемой платформой (например, net8.0), получено: \"{targetFramework}\".",
                nameof(targetFramework));
        }

        if (!Enum.IsDefined(prereleasePolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(prereleasePolicy), prereleasePolicy, "Неизвестная политика prerelease.");
        }

        _targetFramework = targetFramework;
        _prereleasePolicy = prereleasePolicy;
        _options = options ?? new NaturalResolutionOptions();
    }

    /// <summary>Snapshot, над которым работает resolver.</summary>
    public IMetadataSnapshot Snapshot => _snapshot;

    /// <summary>Целевой TFM.</summary>
    public NuGetFramework TargetFramework => _targetFramework;

    /// <summary>Политика prerelease.</summary>
    public PrereleasePolicy PrereleasePolicy => _prereleasePolicy;

    /// <summary>Предохранители.</summary>
    public NaturalResolutionOptions Options => _options;

    /// <summary>
    /// Домен кандидатов ID по диапазонам — те же фильтры, что и в естественном разрешении (задача 2, п. 2):
    /// пересечение диапазонов, роль диапазона (<see cref="RangeUsage"/>), политика prerelease, совместимость с TFM
    /// по метаданным и подтверждённая скачиваемость. Пустой набор диапазонов означает «любая версия».
    /// </summary>
    /// <param name="id">ID пакета.</param>
    /// <param name="ranges">Диапазоны без источника (для поиска pins и перебора версий).</param>
    /// <param name="usage">Роль диапазонов: от неё зависит правило prerelease.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> или <paramref name="ranges"/> равен null либо содержит null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="usage"/> — неизвестная роль.</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён.</exception>
    public CandidateSet GetCandidates(PackageId id, IEnumerable<PackageVersionRange> ranges, RangeUsage usage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(ranges);
        if (!Enum.IsDefined(usage))
        {
            throw new ArgumentOutOfRangeException(nameof(usage), usage, "Неизвестная роль диапазона.");
        }

        return GetCandidates(CreateCatalog(), id, ranges, usage, cancellationToken);
    }

    /// <summary>
    /// Тот же домен кандидатов, но по общему каталогу фактов вызова (задача 3): каталог читает snapshot один раз
    /// на (ID, версия), сколько бы раз его ни спрашивали. Публичное поведение <see cref="GetCandidates(PackageId, IEnumerable{PackageVersionRange}, RangeUsage, CancellationToken)"/>
    /// не меняется: тот вызывает этот с новым каталогом.
    /// </summary>
    internal CandidateSet GetCandidates(CandidateCatalog catalog, PackageId id, IEnumerable<PackageVersionRange> ranges, RangeUsage usage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(ranges);
        if (!Enum.IsDefined(usage))
        {
            throw new ArgumentOutOfRangeException(nameof(usage), usage, "Неизвестная роль диапазона.");
        }

        var requests = new List<DomainRequest>();
        foreach (var range in ranges)
        {
            ArgumentNullException.ThrowIfNull(range, nameof(ranges));
            requests.Add(new DomainRequest(range, null));
        }

        return new CandidateSelection(catalog).Select(id, requests, usage, null, false, cancellationToken).ToCandidateSet(_targetFramework, id);
    }

    /// <summary>Новый каталог фактов для одного вызова поиска: поиск задачи 3 создаёт его один раз и делит между всеми состояниями.</summary>
    internal CandidateCatalog CreateCatalog() => new(_snapshot, _targetFramework, _prereleasePolicy);

    /// <summary>
    /// Контекст разрешения с заданным каталогом фактов — то же, что создаёт <see cref="Resolve(Requirements, IReadOnlyDictionary{PackageId, PackageVersion}, IReadOnlyDictionary{PackageId, PackageVersion}?, CancellationToken)"/>
    /// на вызов, но каталог можно разделить между состояниями поиска.
    /// </summary>
    internal ResolverContext CreateContext(
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> roots,
        IReadOnlyDictionary<PackageId, PackageVersion> pins,
        CandidateCatalog catalog,
        CancellationToken cancellationToken) =>
        new(requirements, roots, pins, catalog, new CandidateSelection(catalog), _options, cancellationToken);

    /// <summary>
    /// Естественное разрешение: строит граф для заданных версий roots и pins либо доказывает, что его нет.
    /// </summary>
    /// <param name="requirements">Требования запуска; TFM и политика prerelease должны совпадать с параметрами resolver.</param>
    /// <param name="rootVersions">Ровно одна версия на каждый root из <paramref name="requirements"/>; лишние ID не допускаются.</param>
    /// <param name="pins">Дополнительные закреплённые версии transitives; pin на root недопустим. Pin сам по себе
    /// не делает пакет корневой зависимостью: если он не достигается из roots, он попадает в
    /// <see cref="ResolutionResult.UnreachablePins"/>, а в граф не входит.</param>
    /// <param name="cancellationToken">Токен отмены; проверяется на каждой итерации и каждой версии.</param>
    /// <exception cref="ArgumentNullException">Аргумент равен null либо содержит null.</exception>
    /// <exception cref="ArgumentException">TFM или политика не совпадают с требованиями; набор версий roots не
    /// соответствует требованиям; pin задан на root.</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён.</exception>
    public ResolutionResult Resolve(
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> rootVersions,
        IReadOnlyDictionary<PackageId, PackageVersion>? pins = null,
        CancellationToken cancellationToken = default)
    {
        var (roots, pinVersions) = CheckFixedSets(requirements, rootVersions, pins);
        var context = CreateContext(requirements, roots, pinVersions, CreateCatalog(), cancellationToken);
        return Resolve(context, provenConflicts: true);
    }

    /// <summary>
    /// Тело <see cref="Resolve(Requirements, IReadOnlyDictionary{PackageId, PackageVersion}, IReadOnlyDictionary{PackageId, PackageVersion}?, CancellationToken)"/>
    /// для контекста с заданным каталогом фактов (задача 3: поиск оценивает каждое состояние одним вызовом).
    /// </summary>
    /// <param name="context">Контекст с проверенными наборами roots и pins.</param>
    /// <param name="provenConflicts">
    /// Умножается на каждое решение «доказан ли конфликт» внутри разрешения: публичный путь передаёт
    /// <see langword="true"/>; поиск задачи 3 передаёт <see langword="false"/>, когда неполнота, блокирующая
    /// доказательство, пришла из другого места (домен root, кандидат в pin), — тогда итог каждого конфликта этого
    /// состояния «Разрешение не подтверждено из-за неполноты метаданных», а не «Разрешение невозможно».
    /// </param>
    /// <param name="forceProven">
    /// Не давать собственной неполноте результата перевести конфликты в «не подтверждено»: поиск задачи 3 передаёт
    /// <see langword="true"/>, когда вся блокирующая неполнота результата относится к пакетам, не способным изменить
    /// граф состояния (неполнота таких пакетов записывается в других состояниях). Публичный путь передаёт
    /// <see langword="false"/>; на исход без графа не действует — там блокирующая неполнота даёт <see cref="ResolutionOutcome.Inconclusive"/>.
    /// </param>
    internal ResolutionResult Resolve(ResolverContext context, bool provenConflicts, bool forceProven = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        var builder = new ResultBuilder(context, _snapshot);

        // Фаза 1 — синхронная итерация. Неподвижная точка без неразрешённых узлов и без циклов, которые restore
        // отклонит, принимается сразу.
        var iteration = NaturalIteration.Run(context);
        if (iteration.LimitReached)
        {
            var limit = new ResolutionOutcome.LimitReached(LimitKind.Iterations, _options.MaxIterations, iteration.Oscillation);
            return builder.WithoutGraph(limit, LimitDiagnostic(context, LimitKind.Iterations, iteration.Oscillation), iteration.Iterations, 0);
        }

        var state = iteration.State;
        if (iteration.Oscillation is null && state.Unresolved.Count == 0 && CycleDetector.CountRejectedNodes(context, state) == 0)
        {
            return builder.Converged(state, iteration.Iterations, 0, provenConflicts, forceProven: forceProven);
        }

        // Потенциальный граф без циклов: значение каждого узла однозначно определяется предками, точный поиск не нужен.
        var potential = PotentialGraph.Build(context);
        if (!potential.HasCycle)
        {
            return builder.Converged(state, iteration.Iterations, 0, provenConflicts, forceProven: forceProven);
        }

        // Фаза 2 — точный поиск наименьшей по (число неразрешённых, число узлов на отклоняемых циклах, лексикон)
        // неподвижной точки.
        var search = FixedPointSearch.Run(context, potential);
        if (search.LimitHit)
        {
            var limit = new ResolutionOutcome.LimitReached(LimitKind.FixedPointProbes, _options.MaxFixedPointProbes, iteration.Oscillation);
            return builder.WithoutGraph(limit, LimitDiagnostic(context, LimitKind.FixedPointProbes, iteration.Oscillation), iteration.Iterations, search.Probes);
        }

        // Неполнота, способная изменить выбор в циклической системе (непроверенная версия выше выбранной может дать
        // другую неподвижную точку), оценивается по затронутым ID после исчерпания перебора.
        var blocking = context.FindBlockingIncompleteness();
        if (search.Best is { } best)
        {
            // Непроверенные версии, которые выбор мог бы взять, входят в неполноту результата; пока они есть, конфликт
            // не доказан — в возможном мире с ними существовал бы другой граф (ТЗ §9.5). В ациклической системе версии
            // выше выбранной выбор взять не может, и этот путь до них не доходит.
            return builder.Converged(best, iteration.Iterations, search.Probes, provenConflicts: provenConflicts && (forceProven || blocking.Count == 0), blocking, forceProven: forceProven);
        }

        // Неподвижной точки нет: при полной информации по затронутым ID это доказанный отказ, при неполноте —
        // неопределённость; Unsatisfiable в неполноте запрещён (ТЗ §12).
        var oscillation = iteration.Oscillation ?? ClosingOscillation(context, state);
        // В Incompleteness без графа — только неполнота, блокировавшая доказательство (у доказанного отсутствия её нет):
        // факты, которые выбор заведомо не может использовать, остаются предупреждениями, но не адресами для сбора.
        return blocking.Count > 0
            ? builder.WithoutGraph(
                new ResolutionOutcome.Inconclusive(oscillation),
                CycleDiagnostic(context, state, oscillation, "Естественный граф не найден, а неполнота метаданных не позволяет доказать его отсутствие", proven: false),
                iteration.Iterations,
                search.Probes,
                blocking)
            : builder.WithoutGraph(
                new ResolutionOutcome.NoFixedPoint(oscillation),
                CycleDiagnostic(context, state, oscillation, "Естественного графа нет", proven: provenConflicts),
                iteration.Iterations,
                search.Probes,
                []);
    }

    /// <summary>
    /// Проверяет явно заданный граф по правилам §6.1 (ТЗ §6.1): одна версия на достижимый ID, диапазоны roots и
    /// всех рёбер, активные условные ограничения, скачиваемость и совместимость, достижимость, отсутствие обхода
    /// конфликта. Рёбра выводятся из метаданных узлов; каждое проверяется.
    /// </summary>
    /// <param name="graph">Граф: узлы с метаданными версии в feed и результатом проверки скачиваемости.</param>
    /// <param name="requirements">Требования запуска.</param>
    /// <param name="rootVersions">Версии roots — ровно по одной на root.</param>
    /// <param name="pins">Закреплённые версии transitives; узел с таким ID считается закреплённым.</param>
    /// <param name="cancellationToken">Токен отмены; проверяется до первого обращения к snapshot и на каждой версии.</param>
    /// <exception cref="ArgumentNullException">Аргумент равен null либо содержит null.</exception>
    /// <exception cref="ArgumentException">Аргументы противоречат друг другу (см. <see cref="Resolve"/>).</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён.</exception>
    public GraphValidation Validate(
        ResolutionGraph graph,
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> rootVersions,
        IReadOnlyDictionary<PackageId, PackageVersion>? pins = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();
        var (roots, pinVersions) = CheckFixedSets(requirements, rootVersions, pins);
        var context = CreateContext(requirements, roots, pinVersions, cancellationToken);
        return new GraphValidation([.. new GraphValidator(context, _snapshot).Validate(graph).Violations.Select(static item => item.Violation)]);
    }

    private ResolverContext CreateContext(
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> roots,
        IReadOnlyDictionary<PackageId, PackageVersion> pins,
        CancellationToken cancellationToken) =>
        CreateContext(requirements, roots, pins, CreateCatalog(), cancellationToken);

    // Аргументы фиксации: версии roots — ровно по одному на root, в написании требований; pins — не на root.
    private (IReadOnlyDictionary<PackageId, PackageVersion> Roots, IReadOnlyDictionary<PackageId, PackageVersion> Pins) CheckFixedSets(
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> rootVersions,
        IReadOnlyDictionary<PackageId, PackageVersion>? pins)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(rootVersions);
        if (!NuGetFramework.Equals(requirements.TargetFramework, _targetFramework))
        {
            throw new ArgumentException(
                $"Целевой TFM требований ({TargetFrameworks.GetCanonicalName(requirements.TargetFramework)}) не совпадает с TFM resolver'а ({TargetFrameworks.GetCanonicalName(_targetFramework)}).",
                nameof(requirements));
        }

        if (requirements.Prerelease != _prereleasePolicy)
        {
            throw new ArgumentException(
                $"Политика prerelease требований ({requirements.Prerelease}) не совпадает с политикой resolver'а ({_prereleasePolicy}).",
                nameof(requirements));
        }

        var roots = new Dictionary<PackageId, PackageVersion>();
        foreach (var root in requirements.Roots)
        {
            if (!rootVersions.TryGetValue(root.Id, out var version) || version is null)
            {
                throw new ArgumentException($"Для root {root.Id} не задана версия.", nameof(rootVersions));
            }

            roots[root.Id] = version;
        }

        foreach (var id in rootVersions.Keys)
        {
            ArgumentNullException.ThrowIfNull(id, nameof(rootVersions));
            if (!requirements.IsRoot(id))
            {
                throw new ArgumentException($"\"{id}\" не является root требований, но ему задана root-версия.", nameof(rootVersions));
            }
        }

        var pinVersions = new Dictionary<PackageId, PackageVersion>();
        foreach (var (id, version) in pins ?? Enumerable.Empty<KeyValuePair<PackageId, PackageVersion>>())
        {
            ArgumentNullException.ThrowIfNull(id, nameof(pins));
            ArgumentNullException.ThrowIfNull(version, nameof(pins));
            if (requirements.IsRoot(id))
            {
                throw new ArgumentException($"\"{id}\" — root требований; pin на root недопустим.", nameof(pins));
            }

            pinVersions.Add(id, version);
        }

        return (roots, pinVersions);
    }

    private Diagnostic LimitDiagnostic(ResolverContext context, LimitKind kind, Oscillation? oscillation)
    {
        var limit = kind == LimitKind.Iterations ? _options.MaxIterations : _options.MaxFixedPointProbes;
        var text = kind == LimitKind.Iterations
            ? $"Синхронная итерация остановлена по пределу: применений шага — {ResolverContext.Number(limit)}."
            : $"Точный поиск неподвижной точки остановлен по пределу: локальных проверок — {ResolverContext.Number(limit)}.";
        if (oscillation is { Cycle.Count: > 0 })
        {
            text += $" Итерация зациклилась по циклу {string.Join(" → ", oscillation.Cycle)}.";
        }
        else if (oscillation is not null)
        {
            text += " Итерация зациклилась на повторяющихся состояниях; цикла зависимостей среди менявшихся пакетов нет.";
        }

        text += " Существование естественного графа не доказано и не опровергнуто.";
        return new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.SearchLimitReached, text, [], oscillation?.Cycle.FirstOrDefault(), context.Target);
    }

    private Diagnostic CycleDiagnostic(ResolverContext context, ResolutionState state, Oscillation oscillation, string verdict, bool proven)
    {
        var members = oscillation.Cycle.ToHashSet();
        var edges = NaturalIteration.EdgesOf(context, state);
        var constraints = SolverText.OrderConstraints(edges
            .Where(edge => members.Contains(edge.Parent.Id) && members.Contains(edge.Dependency.Id))
            .Select(static edge => new VersionConstraint(edge.Dependency.Id, edge.Dependency.Range, new ConstraintSource.FromDependency(edge.Parent))));
        var rootsOf = NaturalIteration.RootsReaching(context, edges);

        // Затронуты roots, из которых достижимы члены цикла или пакеты, менявшиеся в повторившихся состояниях:
        // повтор может не содержать цикла зависимостей (например, пакет появляется и исчезает).
        var concerned = members;
        concerned.UnionWith(oscillation.States.SelectMany(static snapshot => snapshot.Assignments).Select(static assignment => assignment.Id));
        var affectedRoots = concerned
            .SelectMany(member => rootsOf.GetValueOrDefault(member) ?? [])
            .Distinct()
            .Order(Comparer<PackageId>.Default)
            .ToList();
        var fixations = concerned
            .Where(context.IsFixed)
            .Order(Comparer<PackageId>.Default)
            .Select(id => new ActiveConstraint.Fixation(id, context.RootVersions.GetValueOrDefault(id) ?? context.Pins[id], context.FixedKindOf(id)!.Value))
            .ToList();
        // Цикл зависимостей называется, когда он есть в повторившемся состоянии; иначе — только повтор состояний.
        var loop = oscillation.Cycle.Count == 0
            ? "естественный выбор не приходит к неподвижной точке"
            : $"естественный выбор зацикливается по циклу {string.Join(" → ", oscillation.Cycle)} → {oscillation.Cycle[0]}";
        var message = SolverText.ConflictMessage(
            context.Target,
            $"{verdict}: {loop}",
            constraints,
            fixations,
            affectedRoots,
            proven,
            note: $"Повторяющиеся состояния: {string.Join(" | ", oscillation.States.Select(static snapshot => snapshot.ToString()))}.");
        return new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.DependencyCycle, message, constraints, oscillation.Cycle.FirstOrDefault(), context.Target);
    }

    // Описывает состояние, в котором поиск не нашёл неподвижной точки, когда повторного состояния не было.
    private static Oscillation ClosingOscillation(ResolverContext context, ResolutionState state)
    {
        // Цикл называется, только если он есть в состоянии: неразрешённые пакеты — не цикл.
        var cycle = CycleDetector.Analyze(context, state).Cycles.FirstOrDefault()?.Members ?? [];
        IReadOnlyList<StateSnapshot> states = [new StateSnapshot(state.Assigned.Select(static pair => new PackageAssignment(pair.Key, pair.Value)).ToList())];
        return new Oscillation(cycle, states);
    }
}
