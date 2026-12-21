using System.Collections.Immutable;

namespace NuGetResolver.Domain;

/// <summary>
/// Состояние полноты данных snapshot (ТЗ §9.1, §10.1: «конечный набор допустимых кандидатов пакета и состояние
/// полноты»). <see cref="Complete"/> — данных достаточно для доказательства невозможности или оптимальности;
/// <see cref="Incomplete"/> — возможно существование неизвестных данных, поэтому <c>Unsatisfiable</c> и
/// <c>Optimal</c> запрещены.
/// </summary>
public enum CompletenessStatus
{
    /// <summary>Полный набор: неизвестных данных нет.</summary>
    Complete = 0,

    /// <summary>Данные неполны: перечислены не все версии либо причина неполноты известна.</summary>
    Incomplete = 1,
}

/// <summary>
/// Полнота конкретного набора данных (списка версий пакета) с нормализованной причиной — статус полноты и
/// доступности индекса (ТЗ §9.2): неполный список означает либо «ещё не собрали», либо неудачное получение.
/// </summary>
public sealed record Completeness
{
    private Completeness(CompletenessStatus status, MetadataUnavailableReason? reason, string? detail)
    {
        Status = status;
        Reason = reason;
        Detail = detail;
    }

    /// <summary>Полный набор.</summary>
    public static Completeness Complete { get; } = new(CompletenessStatus.Complete, reason: null, detail: null);

    /// <summary>Состояние полноты.</summary>
    public CompletenessStatus Status { get; }

    /// <summary>Причина неполноты или <see langword="null"/> для полного набора.</summary>
    public MetadataUnavailableReason? Reason { get; }

    /// <summary>Детали причины (например, какой endpoint недоступен) — без секретов.</summary>
    public string? Detail { get; }

    /// <summary>Признак полного набора.</summary>
    public bool IsComplete => Status == CompletenessStatus.Complete;

    /// <summary>Неполный набор с причиной.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Неизвестная причина.</exception>
    public static Completeness Incomplete(MetadataUnavailableReason reason, string? detail = null)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Неизвестная причина неполноты.");
        }

        return new Completeness(CompletenessStatus.Incomplete, reason, detail);
    }

    /// <summary>Каноническая запись «Статус: причина».</summary>
    public override string ToString() => Reason is null ? Status.ToString() : $"{Status}: {Reason}";
}

/// <summary>
/// Индекс пакета в feed (ТЗ §9.2): ID, источник, список версий, время обновления и статус полноты/доступности
/// списка (<see cref="Completeness"/>).
/// </summary>
/// <remarks>
/// Версии уникальны и упорядочены по возрастанию. Неполный список означает, что в feed могут быть неизвестные
/// версии; пустой список при <see cref="Completeness.Complete"/> — подтверждённое отсутствие пакета в feed.
/// </remarks>
public sealed record PackageVersionIndex
{
    private readonly ImmutableArray<PackageVersion> _versions;

    /// <summary>Создаёт индекс версий пакета.</summary>
    public PackageVersionIndex(
        PackageSource source,
        PackageId id,
        IEnumerable<PackageVersion> versions,
        Completeness completeness,
        DateTimeOffset updatedAt)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Id = id ?? throw new ArgumentNullException(nameof(id));
        ArgumentNullException.ThrowIfNull(versions);
        Completeness = completeness ?? throw new ArgumentNullException(nameof(completeness));

        var list = new SortedSet<PackageVersion>();
        foreach (var version in versions)
        {
            if (version is null)
            {
                throw new ArgumentException("Список версий содержит null.", nameof(versions));
            }

            list.Add(version);
        }

        _versions = [.. list];
        UpdatedAt = updatedAt;
    }

    /// <summary>Feed, к которому относится индекс.</summary>
    public PackageSource Source { get; }

    /// <summary>ID пакета.</summary>
    public PackageId Id { get; }

    /// <summary>Версии пакета в feed, уникальные, по возрастанию.</summary>
    public IReadOnlyList<PackageVersion> Versions => _versions;

    /// <summary>Полнота и доступность списка версий.</summary>
    public Completeness Completeness { get; }

    /// <summary>Время обновления индекса.</summary>
    public DateTimeOffset UpdatedAt { get; }

    /// <summary>Равенство по источнику, ID, содержимому версий, полноте и времени обновления.</summary>
    public bool Equals(PackageVersionIndex? other) =>
        other is not null
        && Source.Equals(other.Source)
        && Id.Equals(other.Id)
        && Completeness.Equals(other.Completeness)
        && UpdatedAt.Equals(other.UpdatedAt)
        && CollectionEquality.AreEquivalent(_versions, other._versions);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(Source, Id, Completeness, UpdatedAt, CollectionEquality.GetHash(_versions));
}

/// <summary>
/// Результат чтения метаданных конкретной версии пакета из snapshot: найдены либо отсутствуют с причиной
/// (не собраны, запись повреждена, источник недоступен).
/// </summary>
/// <remarks>
/// Отсутствие метаданных — не доказательство чего-либо: Solver трактует <see cref="Missing"/> как неизвестные
/// метаданные и учитывает при оценке полноты поиска.
/// </remarks>
public abstract record PackageVersionMetadataState
{
    private PackageVersionMetadataState()
    {
    }

    /// <summary>Метаданные версии найдены.</summary>
    public sealed record Found : PackageVersionMetadataState
    {
        /// <summary>Создаёт состояние «найдено».</summary>
        public Found(PackageVersionMetadata metadata)
        {
            Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        }

        /// <summary>Метаданные версии.</summary>
        public PackageVersionMetadata Metadata { get; }
    }

    /// <summary>Метаданные версии отсутствуют.</summary>
    public sealed record Missing : PackageVersionMetadataState
    {
        /// <summary>Создаёт состояние «отсутствует» с нормализованной причиной.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Неизвестная причина.</exception>
        public Missing(MetadataUnavailableReason reason, string? detail = null)
        {
            if (!Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(nameof(reason), reason, "Неизвестная причина отсутствия метаданных.");
            }

            Reason = reason;
            Detail = detail;
        }

        /// <summary>Нормализованная причина отсутствия метаданных: не собраны, запись повреждена, источник недоступен.</summary>
        public MetadataUnavailableReason Reason { get; }

        /// <summary>Детали причины — без секретов.</summary>
        public string? Detail { get; }
    }
}
