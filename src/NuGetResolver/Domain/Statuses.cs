using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using NuGet.Frameworks;

namespace NuGetResolver.Domain;

/// <summary>
/// Статус поиска (ТЗ §12). Имена — точные, из ТЗ; хранится отдельно от статуса проверки NuGet
/// (<see cref="NuGetValidationStatus"/>).
/// </summary>
public enum SearchStatus
{
    /// <summary>Допустимое решение и доказанная оптимальность в фиксированном полном пространстве поиска.</summary>
    Optimal = 0,

    /// <summary>Допустимое решение без доказательства оптимальности.</summary>
    Feasible = 1,

    /// <summary>Доказано отсутствие допустимого решения при полной необходимой информации.</summary>
    Unsatisfiable = 2,

    /// <summary>Не хватает метаданных или подтверждённой скачиваемости.</summary>
    IncompleteMetadata = 3,

    /// <summary>Лимит поиска исчерпан; лучший найденный вариант, если есть, — <see cref="Feasible"/> с причиной остановки.</summary>
    SearchLimitReached = 4,

    /// <summary>Ошибка входного файла или политики источников.</summary>
    InvalidInput = 5,

    /// <summary>Сетевая ошибка, авторизация, повреждённый или недоступный источник.</summary>
    CollectionFailed = 6,

    /// <summary>Стандартный restore не подтвердил решение.</summary>
    ValidationFailed = 7,
}

/// <summary>
/// Статус проверки решения стандартным NuGet Restore (ТЗ §11, §12). Хранится отдельно от статуса поиска:
/// результат solver'а без restore имеет статус <see cref="NotRun"/> и никогда не выдаётся за подтверждённый.
/// </summary>
public enum NuGetValidationStatus
{
    /// <summary>Проверка не выполнялась.</summary>
    NotRun = 0,

    /// <summary>Restore подтвердил решение.</summary>
    Passed = 1,

    /// <summary>Restore не подтвердил решение.</summary>
    Failed = 2,
}

/// <summary>
/// Простые следствия статуса поиска (ТЗ §9.5, §12).
/// </summary>
public static class SearchStatusExtensions
{
    /// <summary>
    /// Статус описывает найденное допустимое решение (<see cref="SearchStatus.Optimal"/> или <see cref="SearchStatus.Feasible"/>).
    /// </summary>
    public static bool HasSolution(this SearchStatus status) =>
        status is SearchStatus.Optimal or SearchStatus.Feasible;

    /// <summary>
    /// Статус запрещён без достаточной полноты метаданных и доступности (<see cref="SearchStatus.Optimal"/> и
    /// <see cref="SearchStatus.Unsatisfiable"/>).
    /// </summary>
    public static bool RequiresCompleteData(this SearchStatus status) =>
        status is SearchStatus.Optimal or SearchStatus.Unsatisfiable;
}

/// <summary>
/// Серьёзность диагностического сообщения.
/// </summary>
public enum DiagnosticSeverity
{
    /// <summary>Справочное сообщение (например, объяснение дополнительного pin).</summary>
    Info = 0,

    /// <summary>Предупреждение: решение найдено, но с оговоркой (неполнота, не проверено NuGet).</summary>
    Warning = 1,

    /// <summary>Ошибка: решение не найдено или недопустимо.</summary>
    Error = 2,
}

/// <summary>
/// Код диагностического сообщения. Начальный набор следует из ТЗ; задачи Solver'а расширяют его по мере
/// появления новых причин.
/// </summary>
public enum DiagnosticCode
{
    /// <summary>Пересечение диапазонов пусто — конфликт версий (ТЗ §12).</summary>
    NoIntersectingVersions = 0,

    /// <summary>Точно запрошена prerelease-версия при запрещающей политике (ТЗ §4.1).</summary>
    PrereleaseNotAllowed = 1,

    /// <summary>Все версии кандидата исключены политикой prerelease (задача 2).</summary>
    PrereleaseExcluded = 2,

    /// <summary>Версия подтверждённо недоступна для скачивания в feed (ТЗ §9.5).</summary>
    VersionUnavailable = 3,

    /// <summary>Доступность версии не подтверждена (Unknown) — не доказательство отсутствия (ТЗ §9.4, §9.5).</summary>
    AvailabilityUnknown = 4,

    /// <summary>Метаданные версии отсутствуют или неизвестны (ТЗ §12: IncompleteMetadata).</summary>
    MetadataMissing = 5,

    /// <summary>Список версий пакета неполон.</summary>
    VersionListIncomplete = 6,

    /// <summary>Нет совместимой dependency group для целевого TFM (ТЗ §10.3).</summary>
    DependencyGroupMissing = 7,

    /// <summary>Совместимость assets с TFM не подтверждена по метаданным (ТЗ §10.3).</summary>
    CompatibilityUnverified = 8,

    /// <summary>Неоднозначный выбор источника для ID и версии (ТЗ §4.3).</summary>
    SourceConflict = 9,

    /// <summary>Добавлен дополнительный pin с обоснованием необходимости (ТЗ §6.3).</summary>
    PinAdded = 10,

    /// <summary>Поиск остановлен по лимиту (ТЗ §12).</summary>
    SearchLimitReached = 11,

    /// <summary>Ошибка входного файла или политики источников (ТЗ §12: InvalidInput).</summary>
    InputError = 12,

    /// <summary>Подтверждённая несовместимость версии с целевым TFM (ТЗ §10.3) — в отличие от непроверенной (<see cref="CompatibilityUnverified"/>).</summary>
    FrameworkIncompatible = 13,

    /// <summary>В диапазоне пакета нет ни одного кандидата (все версии вне диапазона).</summary>
    NoCandidateInRange = 14,

    /// <summary>Обнаружен цикл зависимостей (ТЗ §13 T14).</summary>
    DependencyCycle = 15,
}

/// <summary>
/// Диагностическое сообщение (ТЗ §12): код, серьёзность, текст и ограничения, участвующие в проблеме, —
/// каждое со своим источником (требования с указанием секции либо конкретная версия родителя в feed).
/// </summary>
/// <remarks>
/// <para>Текст — для человека; всё, что нужно машине, передано структурно, чтобы оркестратор мог собрать
/// перечисленное недостающее (<c>IncompleteMetadata</c>) и составить отчёт, не разбирая текст:
/// затронутый пакет (<see cref="Package"/>), версия в feed (<see cref="Version"/>), feed (<see cref="Source"/>),
/// результат проверки скачиваемости (<see cref="Availability"/>), нормализованная причина отсутствия
/// метаданных (<see cref="MetadataReason"/>) и участвующие диапазоны (<see cref="Constraints"/>).</para>
/// </remarks>
public sealed record Diagnostic
{
    private readonly ImmutableArray<VersionConstraint> _constraints;

    /// <summary>Создаёт диагностическое сообщение.</summary>
    /// <param name="severity">Серьёзность.</param>
    /// <param name="code">Код.</param>
    /// <param name="message">Текст сообщения.</param>
    /// <param name="constraints">Участвующие ограничения с источниками; пусто, если ограничения не участвуют.</param>
    /// <param name="package">Затронутый пакет, если сообщение относится к одному пакету.</param>
    /// <param name="targetFramework">Целевой TFM, к которому относится сообщение.</param>
    /// <param name="version">Затронутая версия в feed — для кодов, относящихся к конкретной версии.</param>
    /// <param name="source">Затронутый feed — для кодов уровня пакета или источника.</param>
    /// <param name="availability">Результат проверки скачиваемости, если сообщение о доступности версии.</param>
    /// <param name="metadataReason">Нормализованная причина отсутствия метаданных, если сообщение о неполноте.</param>
    /// <param name="detail">Детали причины — без секретов.</param>
    /// <exception cref="ArgumentException">Текст пуст, список содержит null или адреса противоречат друг другу.</exception>
    public Diagnostic(
        DiagnosticSeverity severity,
        DiagnosticCode code,
        string message,
        IEnumerable<VersionConstraint>? constraints = null,
        PackageId? package = null,
        NuGetFramework? targetFramework = null,
        SourcedPackageIdentity? version = null,
        PackageSource? source = null,
        DownloadAvailability? availability = null,
        MetadataUnavailableReason? metadataReason = null,
        string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("Текст диагностического сообщения должен быть непустым.", nameof(message));
        }

        if (!Enum.IsDefined(severity))
        {
            throw new ArgumentOutOfRangeException(nameof(severity), severity, "Неизвестная серьёзность.");
        }

        if (!Enum.IsDefined(code))
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, "Неизвестный код диагностики.");
        }

        if (metadataReason is { } reason && !Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(metadataReason), reason, "Неизвестная причина отсутствия метаданных.");
        }

        if (package is not null && version is not null && !package.Equals(version.Id))
        {
            throw new ArgumentException("Затронутый пакет не совпадает с ID затронутой версии.", nameof(package));
        }

        if (source is not null && version is not null && !source.Equals(version.Source))
        {
            throw new ArgumentException("Затронутый feed не совпадает с feed затронутой версии.", nameof(source));
        }

        Severity = severity;
        Code = code;
        Message = message;
        Package = version?.Id ?? package;
        TargetFramework = targetFramework;
        Version = version;
        Source = version?.Source ?? source;
        Availability = availability;
        MetadataReason = metadataReason;
        Detail = detail;

        var list = new List<VersionConstraint>();
        if (constraints is not null)
        {
            foreach (var constraint in constraints)
            {
                list.Add(constraint ?? throw new ArgumentException("Список ограничений содержит null.", nameof(constraints)));
            }
        }

        _constraints = [.. list];
    }

    /// <summary>Серьёзность.</summary>
    public DiagnosticSeverity Severity { get; }

    /// <summary>Код.</summary>
    public DiagnosticCode Code { get; }

    /// <summary>Текст сообщения.</summary>
    public string Message { get; }

    /// <summary>Участвующие ограничения с источниками.</summary>
    public IReadOnlyList<VersionConstraint> Constraints => _constraints;

    /// <summary>Затронутый пакет или <see langword="null"/>; выводится из <see cref="Version"/>, если она задана.</summary>
    public PackageId? Package { get; }

    /// <summary>Целевой TFM или <see langword="null"/>.</summary>
    public NuGetFramework? TargetFramework { get; }

    /// <summary>Затронутая версия в feed или <see langword="null"/>, если сообщение не о конкретной версии.</summary>
    public SourcedPackageIdentity? Version { get; }

    /// <summary>Затронутый feed или <see langword="null"/>; выводится из <see cref="Version"/>, если она задана.</summary>
    public PackageSource? Source { get; }

    /// <summary>Результат проверки скачиваемости (статус, причина, попытки, HTTP-статус, время) или <see langword="null"/>.</summary>
    public DownloadAvailability? Availability { get; }

    /// <summary>Нормализованная причина отсутствия метаданных или <see langword="null"/>.</summary>
    public MetadataUnavailableReason? MetadataReason { get; }

    /// <summary>Детали причины — без секретов.</summary>
    public string? Detail { get; }

    /// <summary>Равенство по всем полям, включая содержимое ограничений.</summary>
    public bool Equals(Diagnostic? other) =>
        other is not null
        && Severity == other.Severity
        && Code == other.Code
        && string.Equals(Message, other.Message, StringComparison.Ordinal)
        && Equals(Package, other.Package)
        && Equals(TargetFramework, other.TargetFramework)
        && Equals(Version, other.Version)
        && Equals(Source, other.Source)
        && Equals(Availability, other.Availability)
        && MetadataReason == other.MetadataReason
        && string.Equals(Detail, other.Detail, StringComparison.Ordinal)
        && CollectionEquality.AreEquivalent(_constraints, other._constraints);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(
            Severity,
            Code,
            Message,
            Package,
            TargetFramework,
            Version,
            Source,
            HashCode.Combine(
                Availability,
                MetadataReason,
                Detail,
                CollectionEquality.GetHash(_constraints)));

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() => $"[{Severity}] {Code}: {Message}";
}
