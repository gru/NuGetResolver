using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Активное ограничение на версию пакета в графе — с источником (ТЗ §10.1, §12): каждое ограничение знает,
/// откуда оно пришло, поэтому диагностика конфликта называет источник каждого диапазона.
/// </summary>
/// <remarks>
/// Наследники — закрытое множество. Pin не выражается через <see cref="ConstraintSource"/> (закрытое множество из
/// <see cref="ConstraintSource.FromRequirements"/> и <see cref="ConstraintSource.FromDependency"/>), поэтому
/// фиксация root/pin — отдельный вид ограничения.
/// </remarks>
public abstract record ActiveConstraint
{
    private ActiveConstraint()
    {
    }

    /// <summary>Пользовательский диапазон из requirements (секция <c>packages</c> или <c>constraints</c>).</summary>
    /// <param name="Constraint">Диапазон с ID и источником.</param>
    public sealed record User(VersionConstraint Constraint) : ActiveConstraint
    {
        /// <inheritdoc />
        public override string ToString() => ToLine();
    }

    /// <summary>Диапазон, объявленный зависимостью конкретной версии родителя в конкретном feed.</summary>
    /// <param name="Constraint">Диапазон с ID и источником.</param>
    public sealed record Dependency(VersionConstraint Constraint) : ActiveConstraint
    {
        /// <inheritdoc />
        public override string ToString() => ToLine();
    }

    /// <summary>Фиксация root или pin: версия задана извне и не выбирается естественным разрешением.</summary>
    /// <param name="Id">ID пакета.</param>
    /// <param name="Version">Зафиксированная версия.</param>
    /// <param name="Kind">Root или pin.</param>
    public sealed record Fixation(PackageId Id, PackageVersion Version, FixedVersionKind Kind) : ActiveConstraint
    {
        /// <inheritdoc />
        public override string ToString() => ToLine();
    }

    /// <summary>ID пакета, к которому относится ограничение.</summary>
    public PackageId TargetId => this switch
    {
        User user => user.Constraint.TargetId,
        Dependency dependency => dependency.Constraint.TargetId,
        Fixation fixation => fixation.Id,
        _ => throw new InvalidOperationException("Неизвестный вид активного ограничения."),
    };

    /// <summary>Диапазон ограничения: для фиксации — точная версия.</summary>
    public PackageVersionRange Range => this switch
    {
        User user => user.Constraint.Range,
        Dependency dependency => dependency.Constraint.Range,
        Fixation fixation => PackageVersionRange.Exact(fixation.Version),
        _ => throw new InvalidOperationException("Неизвестный вид активного ограничения."),
    };

    /// <summary>Каноническая запись «ID диапазон — источник» (рекордные наследники печатают её же).</summary>
    public string ToLine() => $"{TargetId} {Range} — {Describe()}";

    /// <summary>Каноническая запись «ID диапазон — источник».</summary>
    public override string ToString() => ToLine();

    private string Describe() => this switch
    {
        User user => SolverText.DescribeSource(user.Constraint.Source),
        Dependency dependency => SolverText.DescribeSource(dependency.Constraint.Source),
        Fixation fixation => fixation.Kind == FixedVersionKind.Root ? "root" : "pin",
        _ => string.Empty,
    };
}
