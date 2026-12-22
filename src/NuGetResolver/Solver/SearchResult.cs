using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Оценка решения по целям §7: стратегия, число дополнительных pins и сумма рангов freshness по фиксированному
/// набору roots. Только целые числа; транзитивный граф не оценивается.
/// </summary>
/// <param name="Strategy">Стратегия, по которой сравнивались решения.</param>
/// <param name="PinCount">Число дополнительных pins решения.</param>
/// <param name="RankSum">Сумма рангов freshness roots решения.</param>
public sealed record ObjectiveScore(OptimizationStrategy Strategy, int PinCount, int RankSum);

/// <summary>
/// Ранги свежести root (ТЗ §7): пригодные собственные кандидаты от самого свежего; индекс в списке — ранг.
/// </summary>
/// <param name="Id">ID в написании секции <c>packages</c>.</param>
/// <param name="NewestFirst">Пригодные кандидаты от самого свежего: версии, допустимые собственными диапазонами, TFM, политикой prerelease и с подтверждённой скачиваемостью, до межпакетных конфликтов.</param>
public sealed record RootRanking(PackageId Id, IReadOnlyList<PackageVersion> NewestFirst)
{
    /// <summary>Равенство по содержимому: кандидаты — по элементам.</summary>
    public bool Equals(RootRanking? other) => other is not null && Id.Equals(other.Id) && NewestFirst.SequenceEqual(other.NewestFirst);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Id, NewestFirst.Count);
}

/// <summary>
/// Результат поиска задачи 3 — модель результата ТЗ §10.1: статус поиска, каталог, граф, оценка целей, причины pins,
/// диагностика. Неизменяемое значение с равенством по содержимому всех списков: одни и те же требования, snapshot
/// и настройки дают равный результат.
/// </summary>
/// <remarks>
/// <para>Статус проверки NuGet хранится отдельно (<see cref="NuGetValidation"/>) и в результате поиска всегда
/// <see cref="NuGetValidationStatus.NotRun"/>: validate задачи 8 передаёт статус restore отдельным аргументом и этот
/// результат не меняет. Непроверенный результат никогда не выдаётся за подтверждённый.</para>
/// <para>Инварианты: <see cref="SearchStatusExtensions.HasSolution"/> ⇔ <see cref="Catalog"/> непусто ⇔
/// <see cref="Graph"/> не <see langword="null"/>; <see cref="SearchStatus.Unsatisfiable"/> и <see cref="SearchStatus.Optimal"/>
/// ⇔ <see cref="StopReason"/> равен <see cref="SearchStopReason.Exhausted"/> и <see cref="Incompleteness"/> пусто;
/// <see cref="SearchStatus.IncompleteMetadata"/> и <see cref="SearchStatus.SearchLimitReached"/> ⇒ <see cref="Catalog"/> пусто.</para>
/// </remarks>
public sealed class SearchResult : IEquatable<SearchResult>
{
    internal SearchResult(
        SearchStatus status,
        SearchStopReason stopReason,
        OptimizationStrategy strategy,
        IReadOnlyList<CatalogEntry> catalog,
        ResolutionGraph? graph,
        ObjectiveScore? score,
        IReadOnlyList<RootRanking> freshness,
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<IncompletenessItem> incompleteness,
        IReadOnlyList<RuleViolation> conflicts,
        IReadOnlyList<ConstraintEvaluation> constraintEvaluations,
        IReadOnlyList<ActiveConstraint> activeConstraints,
        IReadOnlyList<AppliedGroup> applicableGroups,
        IReadOnlyList<Diagnostic> exclusions,
        SearchStatistics statistics,
        ResolutionResult? resolution)
    {
        ArgumentNullException.ThrowIfNull(statistics);
        Status = status;
        StopReason = stopReason;
        Strategy = strategy;
        Catalog = Copy(catalog);
        Graph = graph;
        Score = score;
        Freshness = Copy(freshness);
        Diagnostics = Copy(diagnostics);
        Incompleteness = Copy(incompleteness);
        Conflicts = Copy(conflicts);
        ConstraintEvaluations = Copy(constraintEvaluations);
        ActiveConstraints = Copy(activeConstraints);
        ApplicableGroups = Copy(applicableGroups);
        Exclusions = Copy(exclusions);
        Statistics = statistics;
        Resolution = resolution;
    }

    /// <summary>Статус поиска: <see cref="SearchStatus.Optimal"/>, <see cref="SearchStatus.Feasible"/>, <see cref="SearchStatus.Unsatisfiable"/>, <see cref="SearchStatus.IncompleteMetadata"/> или <see cref="SearchStatus.SearchLimitReached"/>.</summary>
    public SearchStatus Status { get; }

    /// <summary>Почему остановился поиск.</summary>
    public SearchStopReason StopReason { get; }

    /// <summary>Стратегия оптимизации требований.</summary>
    public OptimizationStrategy Strategy { get; }

    /// <summary>Записи каталога — по одной на root и на дополнительный pin, в стабильном порядке ID; пусто без решения.</summary>
    public IReadOnlyList<CatalogEntry> Catalog { get; }

    /// <summary>Граф решения; <see langword="null"/> без решения.</summary>
    public ResolutionGraph? Graph { get; }

    /// <summary>Оценка решения по целям §7; <see langword="null"/> без решения.</summary>
    public ObjectiveScore? Score { get; }

    /// <summary>Ранги свежести roots: пригодные собственные кандидаты от самого свежего — по одному набору на root, в стабильном порядке ID.</summary>
    public IReadOnlyList<RootRanking> Freshness { get; }

    /// <summary>
    /// Конфликты, причина остановки по пределу, объяснения pins, неполнота и диагностика лучшего решения — без
    /// повторов, в едином порядке диагностик Solver'а (серьёзность по убыванию, затем код, пакет, версия, feed, текст).
    /// Диагностики прочих состояний поиска сюда не входят.
    /// </summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>
    /// Список недостающего: только неполнота, способная изменить результат (допустимость или оптимальность).
    /// Пусто у <see cref="SearchStatus.Optimal"/> и <see cref="SearchStatus.Unsatisfiable"/>.
    /// </summary>
    public IReadOnlyList<IncompletenessItem> Incompleteness { get; }

    /// <summary>
    /// Нарушения ветвей без решения (формат §12, Error), как у <see cref="ResolutionResult.Violations"/>; пусто при
    /// найденном решении и при остановке по пределу.
    /// </summary>
    public IReadOnlyList<RuleViolation> Conflicts { get; }

    /// <summary>Оценки условных ограничений (<c>absent</c>/<c>satisfied</c>/<c>pinned</c>/<c>conflict</c>) лучшего решения; пусто без решения.</summary>
    public IReadOnlyList<ConstraintEvaluation> ConstraintEvaluations { get; }

    /// <summary>Действующие ограничения с источниками лучшего решения; пусто без решения.</summary>
    public IReadOnlyList<ActiveConstraint> ActiveConstraints { get; }

    /// <summary>Применённые dependency groups узлов лучшего решения; пусто без решения.</summary>
    public IReadOnlyList<AppliedGroup> ApplicableGroups { get; }

    /// <summary>
    /// Подтверждённые причины исключения версий, рассмотренных поиском (ТЗ §5): домены roots, домены pins
    /// рассмотренных пакетов и исключения естественного результата лучшего решения; пусто без решения.
    /// </summary>
    public IReadOnlyList<Diagnostic> Exclusions { get; }

    /// <summary>Целочисленная статистика поиска.</summary>
    public SearchStatistics Statistics { get; }

    /// <summary>
    /// Результат естественного разрешения лучшего кандидата (<see cref="NaturalResolver"/>): граф, рёбра с
    /// источниками, циклы, группы; <see langword="null"/> без решения.
    /// </summary>
    public ResolutionResult? Resolution { get; }

    /// <summary>Статус проверки стандартным restore — всегда <see cref="NuGetValidationStatus.NotRun"/>: результат поиска не является подтверждённым NuGet.</summary>
    public NuGetValidationStatus NuGetValidation => NuGetValidationStatus.NotRun;

    /// <summary>Статус описывает найденное решение (<see cref="SearchStatus.Optimal"/> или <see cref="SearchStatus.Feasible"/>).</summary>
    public bool HasSolution => Status.HasSolution();

    /// <inheritdoc />
    public bool Equals(SearchResult? other) =>
        other is not null
        && Status == other.Status
        && StopReason == other.StopReason
        && Strategy == other.Strategy
        && ValueEquality.Same(Catalog, other.Catalog)
        && Equals(Graph, other.Graph)
        && Equals(Score, other.Score)
        && ValueEquality.Same(Freshness, other.Freshness)
        && ValueEquality.Same(Diagnostics, other.Diagnostics)
        && ValueEquality.Same(Incompleteness, other.Incompleteness)
        && ValueEquality.Same(Conflicts, other.Conflicts)
        && ValueEquality.Same(ConstraintEvaluations, other.ConstraintEvaluations)
        && ValueEquality.Same(ActiveConstraints, other.ActiveConstraints)
        && ValueEquality.Same(ApplicableGroups, other.ApplicableGroups)
        && ValueEquality.Same(Exclusions, other.Exclusions)
        && Statistics.Equals(other.Statistics)
        && Equals(Resolution, other.Resolution);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SearchResult other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(
            HashCode.Combine(Status, StopReason, Strategy, ValueEquality.Hash(Catalog), Graph, Score, ValueEquality.Hash(Diagnostics)),
            HashCode.Combine(ValueEquality.Hash(Conflicts), ValueEquality.Hash(Incompleteness), Statistics, Resolution));

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() =>
        $"{Status}/{StopReason}: записей каталога {Catalog.Count}, pins {(Score is null ? "-" : ResolverContext.Number(Score.PinCount))}, состояний {Statistics.StatesEvaluated}, конфликтов {Conflicts.Count}, неполнота {Incompleteness.Count}";

    private static IReadOnlyList<T> Copy<T>(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var copy = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            copy[i] = items[i] ?? throw new ArgumentException("Список содержит null.", nameof(items));
        }

        return copy;
    }
}
