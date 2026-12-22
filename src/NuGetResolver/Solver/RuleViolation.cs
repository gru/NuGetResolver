using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Правило допустимости графа (ТЗ §6.1); нумерация — как в ТЗ.
/// </summary>
public enum GraphRule
{
    /// <summary>Одна выбранная версия каждого достижимого ID.</summary>
    OneVersionPerReachablePackage = 1,

    /// <summary>Диапазоны всех roots удовлетворены.</summary>
    RootRangesSatisfied = 2,

    /// <summary>Все активные условные ограничения удовлетворены.</summary>
    ActiveConstraintsSatisfied = 3,

    /// <summary>Все применимые диапазоны зависимостей выбранных версий удовлетворены; ни одно ребро не игнорируется.</summary>
    DependencyRangesSatisfied = 4,

    /// <summary>Каждая версия доступна для скачивания из разрешённого источника и совместима с TFM.</summary>
    DownloadableAndCompatible = 5,

    /// <summary>В графе только достижимые зависимости; pin сам по себе не создаёт корневую зависимость.</summary>
    OnlyReachableDependencies = 6,

    /// <summary>Никакого обхода конфликта диапазонов (Direct Dependency Wins, игнорирование предупреждений), неминимальных естественных версий и циклов, которые restore отклонит.</summary>
    NoSilentConflictBypass = 7,
}

/// <summary>
/// Что именно нарушено. Нарушения, которые различаются по смыслу, различаются видом.
/// </summary>
public enum ViolationKind
{
    /// <summary>Версия root или pin не представима: её нет ни в одном индексе либо метаданных нет нигде.</summary>
    FixedVersionUnresolved,

    /// <summary>Узел root или pin имеет версию, отличную от заданной.</summary>
    FixedVersionMismatch,

    /// <summary>У root нет узла в графе.</summary>
    RootMissing,

    /// <summary>Ребро указывает на пакет, которого нет в графе (в том числе root, pin или неразрешённый пакет).</summary>
    DependencyTargetMissing,

    /// <summary>Два узла с одним ID (равенство без учёта регистра).</summary>
    DuplicatePackageVersion,

    /// <summary>Узел не достижим от roots — порождён только pin.</summary>
    PackageUnreachable,

    /// <summary>Версия root вне диапазона секции <c>packages</c>.</summary>
    RootRangeViolated,

    /// <summary>Версия пакета вне условного диапазона секции <c>constraints</c>.</summary>
    ConstraintViolated,

    /// <summary>Prerelease-версия при запрещающей политике.</summary>
    PrereleaseNotAllowed,

    /// <summary>Версия не удовлетворяет диапазону входящего ребра.</summary>
    DependencyRangeViolated,

    /// <summary>Входящие диапазоны узла попарно не пересекаются.</summary>
    IncomingRangesConflict,

    /// <summary>Версия подтверждённо недоступна для скачивания.</summary>
    VersionUnavailable,

    /// <summary>Доступность версии не подтверждена.</summary>
    DownloadNotConfirmed,

    /// <summary>Запись доступности в узле не совпадает с записью snapshot для того же feed и версии.</summary>
    AvailabilityMismatch,

    /// <summary>Метаданные узла (dependency groups, assets) не совпадают с метаданными snapshot для того же feed и версии.</summary>
    MetadataMismatch,

    /// <summary>Assets версии несовместимы с целевым TFM.</summary>
    FrameworkIncompatible,

    /// <summary>Зависимости версии неизвестны: применимую группу проверить нельзя.</summary>
    DependencyGroupUnverified,

    /// <summary>Естественный (не закреплённый) пакет имеет версию выше минимальной пригодной из пересечения входящих диапазонов.</summary>
    NonMinimalNaturalVersion,

    /// <summary>Цикл зависимостей, который стандартный restore отклонит: петля либо цикл менее чем с двумя членами — roots или pins.</summary>
    DependencyCycleDetected,
}

/// <summary>
/// Одно нарушение правила §6.1: правило, вид, участвовавшие ограничения с источниками и, когда нарушению
/// соответствует код диагностики, — объект <see cref="Domain.Diagnostic"/>.
/// </summary>
/// <remarks>
/// Для структурных нарушений (дубликат ID, недостижимый узел, неминимальная версия, несовпадение фиксированной
/// версии) <see cref="Diagnostic"/> равен <see langword="null"/>: <see cref="DiagnosticCode"/> не расширяется,
/// точность даёт <see cref="Kind"/> и <see cref="Message"/>.
/// </remarks>
public sealed class RuleViolation : IEquatable<RuleViolation>
{
    /// <summary>Создаёт нарушение.</summary>
    public RuleViolation(GraphRule rule, ViolationKind kind, IReadOnlyList<VersionConstraint> constraints, PackageId? package, Diagnostic? diagnostic, string message)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Rule = rule;
        Kind = kind;
        Constraints = [.. constraints];
        Package = package;
        Diagnostic = diagnostic;
        Message = message;
    }

    /// <summary>Нарушенное правило §6.1.</summary>
    public GraphRule Rule { get; }

    /// <summary>Что нарушено.</summary>
    public ViolationKind Kind { get; }

    /// <summary>Участвующие ограничения с источниками; пусто, если ограничения не участвуют.</summary>
    public IReadOnlyList<VersionConstraint> Constraints { get; }

    /// <summary>Пакет, к которому относится нарушение.</summary>
    public PackageId? Package { get; }

    /// <summary>Диагностика с кодом из <see cref="DiagnosticCode"/> или <see langword="null"/> для структурных нарушений.</summary>
    public Diagnostic? Diagnostic { get; }

    /// <summary>Текст нарушения.</summary>
    public string Message { get; }

    /// <inheritdoc />
    public bool Equals(RuleViolation? other) =>
        other is not null
        && Rule == other.Rule
        && Kind == other.Kind
        && ValueEquality.Same(Constraints, other.Constraints)
        && Equals(Package, other.Package)
        && Equals(Diagnostic, other.Diagnostic)
        && string.Equals(Message, other.Message, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RuleViolation other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(Rule, Kind, ValueEquality.Hash(Constraints), Package, Diagnostic, Message);

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() => $"правило {(int)Rule}: {Kind}{(Package is null ? string.Empty : $" ({Package})")}";
}

/// <summary>
/// Результат проверки графа по §6.1: список нарушений с источниками.
/// </summary>
public sealed class GraphValidation : IEquatable<GraphValidation>
{
    /// <summary>Создаёт результат проверки.</summary>
    public GraphValidation(IReadOnlyList<RuleViolation> violations)
    {
        ArgumentNullException.ThrowIfNull(violations);
        Violations = [.. violations];
    }

    /// <summary>Нарушения, упорядоченные по правилу, виду и пакету.</summary>
    public IReadOnlyList<RuleViolation> Violations { get; }

    /// <summary>Нарушений нет — граф допустим.</summary>
    public bool IsValid => Violations.Count == 0;

    /// <inheritdoc />
    public bool Equals(GraphValidation? other) => other is not null && ValueEquality.Same(Violations, other.Violations);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is GraphValidation other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => ValueEquality.Hash(Violations);

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() => IsValid ? "граф допустим" : $"нарушений: {Violations.Count}";
}
