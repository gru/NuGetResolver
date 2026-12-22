using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Откуда взята применимая группа зависимостей версии (ТЗ §9.2, §10.3).
/// </summary>
public enum GroupOrigin
{
    /// <summary>Ближайшая совместимая с целевым TFM группа по правилам NuGet.</summary>
    Nearest = 0,

    /// <summary>Совместимой группы нет; применена группа .NET Framework по правилу NuGet (AssetTargetFallback).</summary>
    FrameworkFallback = 1,

    /// <summary>Ни совместимой, ни fallback-группы нет: зависимостей нет — NuGet в этом случае их не применяет.</summary>
    None = 2,
}

/// <summary>
/// Применимая группа зависимостей версии и способ её получения. Все группы одной версии одновременно никогда
/// не применяются — группа всегда одна.
/// </summary>
/// <param name="Group">Применимая группа: с зависимостями, пустая, отсутствие, неизвестная либо подтверждённое отсутствие зависимостей.</param>
/// <param name="Origin">Как группа получена.</param>
public sealed record GroupSelection(ApplicableDependencyGroup Group, GroupOrigin Origin);

/// <summary>
/// Вид неполноты метаданных (ТЗ §9.5 последний абзац, §12 IncompleteMetadata): то, что мешает доказать отсутствие
/// решения или оптимальность. Классификация живёт в Solver — <see cref="DiagnosticCode"/> не расширяется, вид
/// однозначно соответствует коду диагностики и <see cref="Diagnostic.MetadataReason"/>.
/// </summary>
public enum IncompletenessKind
{
    /// <summary>Индекс версий пакета в применимом доступном источнике не собран (MetadataMissing, NotCollected).</summary>
    IndexNotCollected = 0,

    /// <summary>Список версий в источнике неполон (VersionListIncomplete с причиной).</summary>
    VersionListIncomplete = 1,

    /// <summary>Источник недоступен, например 403 на service index (VersionListIncomplete с причиной источника).</summary>
    SourceUnavailable = 2,

    /// <summary>Запись метаданных версии отсутствует (MetadataMissing с причиной).</summary>
    VersionMetadataMissing = 3,

    /// <summary>Зависимости версии неизвестны (MetadataMissing с причиной).</summary>
    DependencyGroupsUnknown = 4,

    /// <summary>Доступность версии не подтверждена (AvailabilityUnknown) — не доказательство отсутствия.</summary>
    AvailabilityUnknown = 5,

    /// <summary>Assets версии неизвестны, совместимость с TFM не проверена (CompatibilityUnverified).</summary>
    CompatibilityUnverified = 6,
}

/// <summary>
/// Элемент неполноты: вид, диагностика с адресом (пакет, версия, feed, причина) и два признака — для поиска
/// задачи 3 и цикла «собрать недостающее» задачи 6.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="IsCollectable"/> — устраняется повторным сбором; false только для
/// <see cref="IncompletenessKind.CompatibilityUnverified"/>: V3-метаданные assets не отдают, нужна выгрузка из <c>.nupkg</c>;</item>
/// <item><see cref="BlocksProof"/> — влияет на доказанность отсутствия решения и оптимальности; false только для
/// <see cref="IncompletenessKind.CompatibilityUnverified"/>: ТЗ §9.1 допускает пометить совместимость непроверенной
/// до финального restore.</item>
/// </list>
/// </remarks>
public sealed class IncompletenessItem : IEquatable<IncompletenessItem>
{
    /// <summary>Создаёт элемент неполноты; признаки выводятся из вида.</summary>
    public IncompletenessItem(IncompletenessKind kind, Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        Kind = kind;
        Diagnostic = diagnostic;
        IsCollectable = kind != IncompletenessKind.CompatibilityUnverified;
        BlocksProof = kind != IncompletenessKind.CompatibilityUnverified;
    }

    /// <summary>Вид неполноты.</summary>
    public IncompletenessKind Kind { get; }

    /// <summary>Диагностика с адресом: пакет, версия, feed, нормализованная причина.</summary>
    public Diagnostic Diagnostic { get; }

    /// <summary>Устраняется повторным сбором.</summary>
    public bool IsCollectable { get; }

    /// <summary>Влияет на доказанность отсутствия решения и оптимальности.</summary>
    public bool BlocksProof { get; }

    /// <inheritdoc />
    public bool Equals(IncompletenessItem? other) =>
        other is not null && Kind == other.Kind && Diagnostic.Equals(other.Diagnostic);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is IncompletenessItem other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Kind, Diagnostic);

    /// <summary>Краткая запись для журналов.</summary>
    public override string ToString() => $"{Kind}: {Diagnostic}";
}
