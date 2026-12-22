using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Статус условного ограничения из секции <c>constraints</c> в полученном графе — ключи отчёта ТЗ §5
/// (<c>absent</c>, <c>satisfied</c>, <c>pinned</c>, <c>conflict</c>).
/// </summary>
public enum ConstraintStatus
{
    /// <summary>Пакет не достигнут из roots: ограничение не действует, pin не нужен, пакет не требуется в feeds.</summary>
    Absent = 0,

    /// <summary>Пакет разрешён естественно, и его версия удовлетворяет диапазону.</summary>
    Satisfied = 1,

    /// <summary>Пакет закреплён pin, и закреплённая версия удовлетворяет диапазону.</summary>
    Pinned = 2,

    /// <summary>Пакет достигнут, но его версия вне диапазона либо версия не найдена.</summary>
    Conflict = 3,
}

/// <summary>
/// Оценка пользовательского диапазона из секции <c>constraints</c> (в том числе второго диапазона root, чей ID
/// есть в обеих секциях). Считается после естественного выбора: ограничение никогда не вмешивается в выбор версии.
/// </summary>
/// <param name="Constraint">Диапазон с источником (секция <c>constraints</c>).</param>
/// <param name="Status">Статус.</param>
/// <param name="Version">Версия пакета в графе или <see langword="null"/>, если пакета в графе нет.</param>
public sealed record ConstraintEvaluation(VersionConstraint Constraint, ConstraintStatus Status, PackageVersion? Version);
