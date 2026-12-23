using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>
/// Политика чтения кеша (ТЗ §9.4 п. 7–8): в каком контексте доступа, на какой момент времени и с каким сроком
/// актуальности snapshot трактует результаты проверки скачиваемости, и как упорядочены источники.
/// </summary>
/// <remarks>
/// <para>Политика вычисляется один раз при открытии snapshot: записи другого контекста доступа читаются как
/// <c>Unknown(AccessContextMismatch)</c>, истёкшие по <see cref="AvailabilityTtl"/> — как <c>Unknown(Expired)</c>,
/// отсутствующие — как <c>NotChecked</c> в контексте запуска. Дальше snapshot отвечает только из памяти и на
/// «текущее время» не смотрит.</para>
/// <para><see langword="null"/> в <see cref="AvailabilityTtl"/> — срок не ограничен: snapshot пользуется
/// зафиксированными результатами проверки и сообщает их возраст; тогда <see cref="Now"/> ни на что не влияет.</para>
/// </remarks>
/// <param name="accessContext">Контекст доступа запуска: только его результаты проверки считаются своими.</param>
/// <param name="availabilityTtl">Срок актуальности результата проверки или <see langword="null"/> — без срока.</param>
/// <param name="now">Момент, на который проверяется актуальность.</param>
/// <param name="sourcePriority">Политика выбора источника (ТЗ §4.3).</param>
public sealed record SnapshotPolicy
{
    /// <summary>
    /// Создаёт политику чтения кеша.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="accessContext"/> — <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Отрицательный срок актуальности или неизвестная политика источников.</exception>
    public SnapshotPolicy(AccessContext accessContext, TimeSpan? availabilityTtl, DateTimeOffset now, SourcePriorityPolicy sourcePriority)
    {
        ArgumentNullException.ThrowIfNull(accessContext);
        if (availabilityTtl is { } ttl && ttl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(availabilityTtl), ttl, "Срок актуальности не может быть отрицательным.");
        }

        if (!Enum.IsDefined(sourcePriority))
        {
            throw new ArgumentOutOfRangeException(nameof(sourcePriority), sourcePriority, "Неизвестная политика источников.");
        }

        AccessContext = accessContext;
        AvailabilityTtl = availabilityTtl;
        Now = now;
        SourcePriority = sourcePriority;
    }

    /// <summary>Контекст доступа запуска: только его результаты проверки считаются своими.</summary>
    public AccessContext AccessContext { get; }

    /// <summary>Срок актуальности результата проверки скачиваемости или <see langword="null"/> — без срока.</summary>
    public TimeSpan? AvailabilityTtl { get; }

    /// <summary>Момент, на который проверяется актуальность результатов проверки.</summary>
    public DateTimeOffset Now { get; }

    /// <summary>Политика выбора источника.</summary>
    public SourcePriorityPolicy SourcePriority { get; }
}
