using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>Какой предел сработал в <see cref="ResolutionOutcome.LimitReached"/>.</summary>
public enum LimitKind
{
    /// <summary>Предел применений шага синхронной итерации (<see cref="NaturalResolutionOptions.MaxIterations"/>).</summary>
    Iterations = 0,

    /// <summary>Предел локальных проверок точного поиска (<see cref="NaturalResolutionOptions.MaxFixedPointProbes"/>).</summary>
    FixedPointProbes = 1,
}

/// <summary>
/// Значение одного пакета в состоянии разрешения: версия, либо <see langword="null"/> — пакет достижим, но
/// пригодной версии нет (неразрешён).
/// </summary>
/// <param name="Id">ID пакета.</param>
/// <param name="Version">Версия или <see langword="null"/> для неразрешённого пакета.</param>
public sealed record PackageAssignment(PackageId Id, PackageVersion? Version);

/// <summary>
/// Снимок состояния: значения изменившихся пакетов, упорядоченные по ID.
/// </summary>
public sealed class StateSnapshot : IEquatable<StateSnapshot>
{
    /// <summary>Создаёт снимок.</summary>
    public StateSnapshot(IReadOnlyList<PackageAssignment> assignments)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        Assignments = [.. assignments.OrderBy(static assignment => assignment.Id, Comparer<PackageId>.Default)];
    }

    /// <summary>Значения пакетов, упорядоченные по ID.</summary>
    public IReadOnlyList<PackageAssignment> Assignments { get; }

    /// <inheritdoc />
    public bool Equals(StateSnapshot? other) => other is not null && ValueEquality.Same(Assignments, other.Assignments);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is StateSnapshot other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => ValueEquality.Hash(Assignments);

    /// <summary>Запись «ID=версия» через запятую; неразрешённый пакет печатается как «ID=неразрешён».</summary>
    public override string ToString() =>
        string.Join(", ", Assignments.Select(static assignment => assignment.Version is { } version ? $"{assignment.Id}={version}" : $"{assignment.Id}=неразрешён"));
}

/// <summary>
/// Повторное состояние синхронной итерации: траектория вернулась к ранее виденному состоянию, не достигнув
/// неподвижной точки (ТЗ §6.2 «повторные состояния обрабатывать явно»). Само по себе не доказывает отсутствия
/// естественного графа — точный поиск фазы 2 решает.
/// </summary>
public sealed class Oscillation : IEquatable<Oscillation>
{
    /// <summary>Создаёт описание повторного состояния.</summary>
    public Oscillation(IReadOnlyList<PackageId> cycle, IReadOnlyList<StateSnapshot> states)
    {
        ArgumentNullException.ThrowIfNull(cycle);
        ArgumentNullException.ThrowIfNull(states);
        Cycle = [.. cycle];
        States = [.. states];
    }

    /// <summary>
    /// Цикл зависимостей по ID, к которому относится повторение: за последним членом следует первый. Пуст, если среди
    /// менявшихся пакетов цикла зависимостей нет — например, пакет то появляется, то исчезает; тогда повторение
    /// описывают только <see cref="States"/>.
    /// </summary>
    public IReadOnlyList<PackageId> Cycle { get; }

    /// <summary>
    /// Состояния цикла по порядку; последнее переходит в первое. В каждом — только пакеты, чьё значение менялось
    /// внутри цикла.
    /// </summary>
    public IReadOnlyList<StateSnapshot> States { get; }

    /// <inheritdoc />
    public bool Equals(Oscillation? other) =>
        other is not null && ValueEquality.Same(Cycle, other.Cycle) && ValueEquality.Same(States, other.States);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Oscillation other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(ValueEquality.Hash(Cycle), ValueEquality.Hash(States));

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() => Cycle.Count == 0
        ? "повтор состояний без цикла зависимостей"
        : $"цикл: {string.Join(" → ", Cycle)}";
}

/// <summary>
/// Исход естественного разрешения для фиксированных версий roots и pins. Четыре случая различаются по смыслу
/// и различаются типами.
/// </summary>
public abstract record ResolutionOutcome
{
    private ResolutionOutcome()
    {
    }

    /// <summary>
    /// Неподвижная точка найдена: граф построен; его допустимость — в нарушениях <c>Violations</c>.
    /// </summary>
    public sealed record Converged : ResolutionOutcome;

    /// <summary>
    /// Доказано (полным перебором при полной информации по затронутым ID), что естественного графа для данных
    /// root-версий и pins нет: ни одна комбинация значений не является неподвижной точкой.
    /// </summary>
    /// <param name="Oscillation">Повторное состояние, с которого начался точный поиск.</param>
    public sealed record NoFixedPoint(Oscillation Oscillation) : ResolutionOutcome;

    /// <summary>
    /// Неподвижная точка не найдена, но среди затронутых ID есть неполнота, влияющая на доказательство
    /// (неизвестная доступность, отсутствующие метаданные, неполные индексы): существование графа не доказано
    /// и не опровергнуто. Ни <c>Unsatisfiable</c>, ни <c>Optimal</c> недопустимы; <c>Incompleteness</c> заполнен.
    /// </summary>
    /// <param name="Oscillation">Повторное состояние, с которого начался точный поиск.</param>
    public sealed record Inconclusive(Oscillation Oscillation) : ResolutionOutcome;

    /// <summary>
    /// Остановка по пределу (<see cref="NaturalResolutionOptions"/>): неопределённость, ничего не утверждающая
    /// о существовании графа.
    /// </summary>
    /// <param name="Kind">Какой предел сработал.</param>
    /// <param name="Limit">Значение предела.</param>
    /// <param name="Oscillation">Повторное состояние, если оно было достигнуто до остановки.</param>
    public sealed record LimitReached(LimitKind Kind, int Limit, Oscillation? Oscillation) : ResolutionOutcome;
}
