namespace NuGetResolver.Domain;

/// <summary>
/// Политика выбора источника snapshot (ТЗ §4.3): задаёт ли порядок источников явный приоритет или источники
/// равнозначны.
/// </summary>
public enum SourcePriorityPolicy
{
    /// <summary>
    /// Источники упорядочены явно настроенным приоритетом: при наличии одного ID и версии в нескольких feeds
    /// берётся первый по порядку.
    /// </summary>
    ExplicitPriority = 0,

    /// <summary>
    /// Приоритет не задан, источники равнозначны: при разных метаданных для одного ID и версии в разных feeds
    /// выбор неоднозначен и сообщается как конфликт (<c>SourceConflict</c>).
    /// </summary>
    Unordered = 1,
}

/// <summary>
/// Состояние источника (feed) в snapshot: данные источника получены, либо источник недоступен с нормализованной
/// причиной (ТЗ §9.5: 403 на service index — <c>SourceAccessDenied</c>; сетевой сбой, повреждённый feed).
/// </summary>
/// <remarks>
/// Даёт Solver'у отличить «feed недоступен» от «пакет в этом feed не запрашивали» и назвать feed с причиной
/// в диагностике <c>IncompleteMetadata</c>, не делая вывода, что все пакеты источника отсутствуют.
/// </remarks>
public abstract record SourceState
{
    private SourceState()
    {
    }

    /// <summary>Источник опрошен успешно; данные источника могут быть неполны по отдельным пакетам.</summary>
    public sealed record Available : SourceState;

    /// <summary>Источник или его необходимый endpoint недоступен — данные источника неполны.</summary>
    public sealed record Unavailable : SourceState
    {
        /// <summary>Создаёт состояние «недоступен» с причиной.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Неизвестная причина или «ещё не собирали».</exception>
        public Unavailable(MetadataUnavailableReason reason, string? detail = null)
        {
            if (reason == MetadataUnavailableReason.NotCollected || !Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(reason), reason, "Недоступный источник требует причины неудачного получения данных.");
            }

            Reason = reason;
            Detail = detail;
        }

        /// <summary>Нормализованная причина недоступности источника.</summary>
        public MetadataUnavailableReason Reason { get; }

        /// <summary>Детали (например, какой endpoint недоступен) — без секретов.</summary>
        public string? Detail { get; }
    }

    /// <summary>Источник доступен.</summary>
    public static SourceState IsAvailable() => new Available();

    /// <summary>Источник недоступен с причиной.</summary>
    public static SourceState IsUnavailable(MetadataUnavailableReason reason, string? detail = null) => new Unavailable(reason, detail);
}
