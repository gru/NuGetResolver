using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Какая группа зависимостей применена к узлу графа.</summary>
/// <param name="Id">ID пакета.</param>
/// <param name="Version">Версия пакета.</param>
/// <param name="Selection">Применимая группа и способ её получения.</param>
public sealed record AppliedGroup(PackageId Id, PackageVersion Version, GroupSelection Selection);

/// <summary>
/// Результат естественного разрешения для фиксированных версий roots и набора pins (задача 2, п. 4–7) —
/// ровно факты, из которых поиск задачи 3 сделает свой вывод: граф, активные ограничения с источниками, нарушения
/// §6.1 с источниками, оценки constraints, диагностика и неполнота. Статус поиска (<see cref="SearchStatus"/>)
/// здесь не назначается.
/// </summary>
/// <remarks>
/// <para>При <see cref="ResolutionOutcome.Converged"/> заполнено всё. При <see cref="ResolutionOutcome.NoFixedPoint"/>,
/// <see cref="ResolutionOutcome.Inconclusive"/> и <see cref="ResolutionOutcome.LimitReached"/> <see cref="Graph"/>
/// равен <see langword="null"/>, а <see cref="Violations"/>, <see cref="ActiveConstraints"/>, <see cref="ApplicableGroups"/>,
/// <see cref="ConstraintEvaluations"/> и <see cref="UnreachablePins"/> пусты; <see cref="Diagnostics"/> — диагностика
/// исхода плюс неполнота и исключения всех затронутых ID обеих фаз (при пределе итераций — по ID траектории);
/// <see cref="Exclusions"/> — по всем затронутым ID; <see cref="Incompleteness"/> — при пределе вся неполнота
/// затронутых ID, а после исчерпанного перебора (<see cref="ResolutionOutcome.NoFixedPoint"/>,
/// <see cref="ResolutionOutcome.Inconclusive"/>) только то, что блокировало доказательство, и неподтверждённая
/// совместимость: неполнота, которую выбор заведомо не может использовать (чужие версии root, перекрытые версии),
/// остаётся предупреждением в <see cref="Diagnostics"/>, но не адресом для сбора.</para>
/// <para>Все списки детерминированно упорядочены; результат — неизменяемое значение с равенством по содержимому,
/// поэтому повторный вызов с теми же аргументами даёт равный результат.</para>
/// </remarks>
public sealed class ResolutionResult : IEquatable<ResolutionResult>
{
    /// <summary>Создаёт результат.</summary>
    /// <exception cref="ArgumentException">Какой-либо список содержит null.</exception>
    public ResolutionResult(
        ResolutionOutcome outcome,
        ResolutionGraph? graph,
        IReadOnlyList<RuleViolation> violations,
        IReadOnlyList<ActiveConstraint> activeConstraints,
        IReadOnlyList<AppliedGroup> applicableGroups,
        IReadOnlyList<ConstraintEvaluation> constraintEvaluations,
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<IncompletenessItem> incompleteness,
        IReadOnlyList<Diagnostic> exclusions,
        IReadOnlyList<PackageId> unreachablePins,
        IReadOnlyList<IReadOnlyList<PackageId>> dependencyCycles,
        int iterations,
        int fixedPointProbes)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentOutOfRangeException.ThrowIfNegative(iterations);
        ArgumentOutOfRangeException.ThrowIfNegative(fixedPointProbes);

        Outcome = outcome;
        Graph = graph;
        Violations = Copy(violations, nameof(violations));
        ActiveConstraints = Copy(activeConstraints, nameof(activeConstraints));
        ApplicableGroups = Copy(applicableGroups, nameof(applicableGroups));
        ConstraintEvaluations = Copy(constraintEvaluations, nameof(constraintEvaluations));
        Diagnostics = Copy(diagnostics, nameof(diagnostics));
        Incompleteness = Copy(incompleteness, nameof(incompleteness));
        Exclusions = Copy(exclusions, nameof(exclusions));
        UnreachablePins = Copy(unreachablePins, nameof(unreachablePins));
        DependencyCycles = Copy(dependencyCycles, nameof(dependencyCycles));
        Iterations = iterations;
        FixedPointProbes = fixedPointProbes;
    }

    /// <summary>Исход: найден граф, доказано его отсутствие, неопределённость из-за неполноты или предел.</summary>
    public ResolutionOutcome Outcome { get; }

    /// <summary>Построенный граф или <see langword="null"/>, если неподвижная точка не найдена.</summary>
    public ResolutionGraph? Graph { get; }

    /// <summary>Нарушения правил §6.1 с источниками; пусто ⇔ граф допустим.</summary>
    public IReadOnlyList<RuleViolation> Violations { get; }

    /// <summary>Все действующие ограничения с источниками: фиксации, пользовательские диапазоны, рёбра зависимостей.</summary>
    public IReadOnlyList<ActiveConstraint> ActiveConstraints { get; }

    /// <summary>Какая группа зависимостей применена к каждому узлу.</summary>
    public IReadOnlyList<AppliedGroup> ApplicableGroups { get; }

    /// <summary>Оценки пользовательских диапазонов секции <c>constraints</c>.</summary>
    public IReadOnlyList<ConstraintEvaluation> ConstraintEvaluations { get; }

    /// <summary>Все диагностические сообщения, детерминированно упорядоченные.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>Неполнота метаданных, влияющая на результат; подмножество <see cref="Diagnostics"/>.</summary>
    public IReadOnlyList<IncompletenessItem> Incompleteness { get; }

    /// <summary>Подтверждённые причины исключения версий; подмножество <see cref="Diagnostics"/>.</summary>
    public IReadOnlyList<Diagnostic> Exclusions { get; }

    /// <summary>Pins на пакеты, не достигнутые из roots: в графе их нет, метаданные за них не читались.</summary>
    public IReadOnlyList<PackageId> UnreachablePins { get; }

    /// <summary>
    /// Циклы полученного графа в порядке компонент сильной связности: принятый restore цикл компоненты, каждая петля и
    /// каждый вложенный цикл с менее чем двумя roots/pins среди членов (члены — по порядку следования рёбер); пусто без графа.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<PackageId>> DependencyCycles { get; }

    /// <summary>Число применений шага синхронной итерации в фазе 1.</summary>
    public int Iterations { get; }

    /// <summary>
    /// Число проверок точного поиска в фазе 2 — по одной на каждое назначенное значение natural-пакета (частичная по
    /// назначенным значениям, в листе вместо неё полная); 0, если фаза 2 не запускалась.
    /// </summary>
    public int FixedPointProbes { get; }

    private static IReadOnlyList<T> Copy<T>(IReadOnlyList<T> items, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(items, parameterName);
        var copy = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            copy[i] = items[i] ?? throw new ArgumentException("Список содержит null.", parameterName);
        }

        return copy;
    }

    /// <summary>Версии пакетов графа: ID → версия, упорядочено по ID.</summary>
    public IReadOnlyList<PackageAssignment> Assignments =>
        Graph is null
            ? []
            : [.. Graph.Packages.Select(static package => new PackageAssignment(package.Id, package.Version))];

    /// <inheritdoc />
    public bool Equals(ResolutionResult? other) =>
        other is not null
        && Outcome.Equals(other.Outcome)
        && Equals(Graph, other.Graph)
        && ValueEquality.Same(Violations, other.Violations)
        && ValueEquality.Same(ActiveConstraints, other.ActiveConstraints)
        && ValueEquality.Same(ApplicableGroups, other.ApplicableGroups)
        && ValueEquality.Same(ConstraintEvaluations, other.ConstraintEvaluations)
        && ValueEquality.Same(Diagnostics, other.Diagnostics)
        && ValueEquality.Same(Incompleteness, other.Incompleteness)
        && ValueEquality.Same(Exclusions, other.Exclusions)
        && ValueEquality.Same(UnreachablePins, other.UnreachablePins)
        && SameCycles(other)
        && Iterations == other.Iterations
        && FixedPointProbes == other.FixedPointProbes;

    private bool SameCycles(ResolutionResult other) =>
        DependencyCycles.Count == other.DependencyCycles.Count
        && DependencyCycles.Zip(other.DependencyCycles).All(pair => ValueEquality.Same(pair.First, pair.Second));

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ResolutionResult other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(
            Outcome,
            Graph,
            ValueEquality.Hash(Violations),
            ValueEquality.Hash(Diagnostics),
            ValueEquality.Hash(Incompleteness),
            Iterations,
            FixedPointProbes);

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() =>
        $"{Outcome.GetType().Name}: итераций {Iterations}, проб {FixedPointProbes}, нарушений {Violations.Count}, неполнота {Incompleteness.Count}";
}
