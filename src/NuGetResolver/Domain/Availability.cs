namespace NuGetResolver.Domain;

/// <summary>
/// Нормализованные состояния кеша для проверки скачиваемости версии (ТЗ §9.5): <see cref="Available"/>,
/// <see cref="Unavailable"/>, <see cref="Unknown"/>.
/// </summary>
public enum AvailabilityStatus
{
    /// <summary>Успешная проверка скачивания: получены данные пакета.</summary>
    Available = 0,

    /// <summary>
    /// Подтверждённая недоступность версии в данном feed при заданном контексте доступа; может измениться при refresh.
    /// </summary>
    Unavailable = 1,

    /// <summary>
    /// Проверка не выполнялась, не завершилась достоверно либо результат недостаточно актуален. Не является
    /// доказательством отсутствия версии.
    /// </summary>
    Unknown = 2,
}

/// <summary>
/// Нормализованная причина состояния доступности (ТЗ §9.5). Допустимые причины зависят от статуса:
/// <see cref="AvailabilityStatus.Available"/> — только <see cref="Confirmed"/>;
/// <see cref="AvailabilityStatus.Unavailable"/> — <see cref="Forbidden"/>, <see cref="NotFound"/>, <see cref="Gone"/>;
/// <see cref="AvailabilityStatus.Unknown"/> — остальные.
/// </summary>
public enum AvailabilityReason
{
    /// <summary>Пробный GET вернул 200/206 и данные пакета.</summary>
    Confirmed = 0,

    /// <summary>403 на конкретный пакет во внутреннем доступном feed — штатная недоступность.</summary>
    Forbidden = 1,

    /// <summary>404 на ресурс конкретного пакета.</summary>
    NotFound = 2,

    /// <summary>410 Gone на ресурс конкретного пакета.</summary>
    Gone = 3,

    /// <summary>401: аутентификация не удалась; не трактуется как отсутствие версии.</summary>
    AuthenticationFailed = 4,

    /// <summary>403 на service index или общий ресурс: данные источника неполны.</summary>
    SourceAccessDenied = 5,

    /// <summary>Исчерпаны повторы при временной ошибке (408/429/5xx, таймаут, обрыв).</summary>
    TemporaryFailure = 6,

    /// <summary>Прочие ошибки запроса, прокси, протокола или некорректный ответ (например HTML вместо пакета).</summary>
    ProtocolError = 7,

    /// <summary>Проверка не выполнялась.</summary>
    NotChecked = 8,

    /// <summary>Результат проверки недостаточно актуален по TTL.</summary>
    Expired = 9,

    /// <summary>Результат относится к другому контексту доступа.</summary>
    AccessContextMismatch = 10,

    /// <summary>Запись кеша повреждена: результат проверки неизвестен и требует повторной проверки (ТЗ §9.3).</summary>
    Corrupted = 11,
}

/// <summary>
/// Результат проверки скачиваемости версии в feed (ТЗ §9.2, §9.4): статус, нормализованная причина, число попыток,
/// HTTP-статус, время проверки и контекст доступа, к которому привязан результат.
/// </summary>
/// <remarks>
/// <para>Запись относится к одной комбинации feed + ID + версия; статус доступности одного feed на другой
/// не переносится. Согласованность «статус — причина» гарантируют фабрики.</para>
/// <para>Секреты в запись не попадают: контекст доступа — только безопасный идентификатор (<see cref="AccessContext"/>).</para>
/// </remarks>
public sealed record DownloadAvailability
{
    private DownloadAvailability(
        AvailabilityStatus status,
        AvailabilityReason reason,
        int attempts,
        int? httpStatus,
        DateTimeOffset? checkedAt,
        AccessContext accessContext)
    {
        Status = status;
        Reason = reason;
        Attempts = attempts;
        HttpStatus = httpStatus;
        CheckedAt = checkedAt;
        AccessContext = accessContext;
    }

    /// <summary>Состояние доступности.</summary>
    public AvailabilityStatus Status { get; }

    /// <summary>Нормализованная причина состояния.</summary>
    public AvailabilityReason Reason { get; }

    /// <summary>Число попыток проверки; 0, если проверка не выполнялась.</summary>
    public int Attempts { get; }

    /// <summary>HTTP-статус последней попытки или <see langword="null"/> (таймаут, сбой сети, проверка не выполнялась).</summary>
    public int? HttpStatus { get; }

    /// <summary>Время проверки или <see langword="null"/>, если проверки не было.</summary>
    public DateTimeOffset? CheckedAt { get; }

    /// <summary>Контекст доступа, в котором получен результат.</summary>
    public AccessContext AccessContext { get; }

    /// <summary>Доступность подтверждена.</summary>
    public bool IsConfirmed => Status == AvailabilityStatus.Available;

    /// <summary>Доступность подтверждённо отсутствует.</summary>
    public bool IsUnavailable => Status == AvailabilityStatus.Unavailable;

    /// <summary>Доступность не подтверждена и не опровергнута.</summary>
    public bool IsUnknown => Status == AvailabilityStatus.Unknown;

    /// <summary>
    /// Создаёт запись доступности с проверкой согласованности статуса, причины, HTTP-статуса, попыток и времени.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><see cref="AvailabilityStatus.Available"/> — HTTP 200 или 206 (ТЗ §9.4 п. 4) и выполненная проверка;</item>
    /// <item><see cref="AvailabilityStatus.Unavailable"/> — HTTP-статус соответствует причине:
    /// <see cref="AvailabilityReason.Forbidden"/> — 403, <see cref="AvailabilityReason.NotFound"/> — 404,
    /// <see cref="AvailabilityReason.Gone"/> — 410;</item>
    /// <item><see cref="AvailabilityReason.NotChecked"/> — 0 попыток, без HTTP-статуса и времени;</item>
    /// <item>прочие причины <see cref="AvailabilityStatus.Unknown"/> — выполненная проверка: хотя бы одна попытка
    /// и время, кроме <see cref="AvailabilityReason.AccessContextMismatch"/> (результат другого контекста доступа
    /// может быть описан и без проверки в текущем);</item>
    /// <item>независимо от причины: 0 попыток означают отсутствие HTTP-статуса и времени, а выполненная проверка
    /// всегда имеет время.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentException">Запись противоречива.</exception>
    public static DownloadAvailability Create(
        AvailabilityStatus status,
        AvailabilityReason reason,
        int attempts,
        int? httpStatus,
        DateTimeOffset? checkedAt,
        AccessContext accessContext)
    {
        ArgumentNullException.ThrowIfNull(accessContext);
        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Неизвестный статус доступности.");
        }

        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Неизвестная причина доступности.");
        }

        if (!IsReasonAllowed(status, reason))
        {
            throw new ArgumentException($"Причина {reason} недопустима для статуса {status}.", nameof(reason));
        }

        switch (reason)
        {
            case AvailabilityReason.Confirmed when httpStatus is not (200 or 206):
                throw new ArgumentException(
                    $"Подтверждённая доступность требует HTTP 200 или 206, получено: {httpStatus}.", nameof(httpStatus));

            case AvailabilityReason.Forbidden when httpStatus != 403:
            case AvailabilityReason.NotFound when httpStatus != 404:
            case AvailabilityReason.Gone when httpStatus != 410:
                throw new ArgumentException(
                    $"Причина {reason} требует определённого HTTP-статуса, получено: {httpStatus}.", nameof(httpStatus));
        }

        var requiresCheck = status != AvailabilityStatus.Unknown
            || reason is not (AvailabilityReason.NotChecked or AvailabilityReason.AccessContextMismatch);
        if (attempts < 0 || (requiresCheck && attempts < 1))
        {
            throw new ArgumentException("Число попыток должно быть неотрицательным и не меньше 1 для выполненной проверки.", nameof(attempts));
        }

        // Число попыток, HTTP-статус и время описывают одну и ту же проверку независимо от причины: попыток не было —
        // HTTP-статуса и времени нет; попытки были — время проверки известно.
        if (attempts == 0 && (httpStatus is not null || checkedAt is not null))
        {
            throw new ArgumentException(
                "Если проверки не было (0 попыток), HTTP-статус и время проверки должны быть пустыми.", nameof(attempts));
        }

        if (attempts > 0 && checkedAt is null)
        {
            throw new ArgumentException("Для выполненной проверки нужно время проверки.", nameof(checkedAt));
        }

        if (reason == AvailabilityReason.NotChecked && attempts != 0)
        {
            throw new ArgumentException("Для причины NotChecked число попыток должно быть нулевым.", nameof(attempts));
        }

        return new DownloadAvailability(status, reason, attempts, httpStatus, checkedAt, accessContext);
    }

    /// <summary>Подтверждённая доступность: получены данные пакета, HTTP 200 или 206.</summary>
    public static DownloadAvailability Available(int attempts, int httpStatus, DateTimeOffset checkedAt, AccessContext accessContext) =>
        Create(AvailabilityStatus.Available, AvailabilityReason.Confirmed, attempts, httpStatus, checkedAt, accessContext);

    /// <summary>Подтверждённая недоступность: Forbidden — 403 на пакет, NotFound — 404, Gone — 410.</summary>
    public static DownloadAvailability Unavailable(
        AvailabilityReason reason,
        int attempts,
        int httpStatus,
        DateTimeOffset checkedAt,
        AccessContext accessContext) =>
        Create(AvailabilityStatus.Unavailable, reason, attempts, httpStatus, checkedAt, accessContext);

    /// <summary>Неопределённая доступность с причиной.</summary>
    public static DownloadAvailability Unknown(
        AvailabilityReason reason,
        int attempts,
        int? httpStatus,
        DateTimeOffset? checkedAt,
        AccessContext accessContext) =>
        Create(AvailabilityStatus.Unknown, reason, attempts, httpStatus, checkedAt, accessContext);

    /// <summary>Проверка не выполнялась.</summary>
    public static DownloadAvailability NotChecked(AccessContext accessContext) =>
        Create(AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, attempts: 0, httpStatus: null, checkedAt: null, accessContext);

    /// <summary>
    /// Соответствует ли причина статусу.
    /// </summary>
    public static bool IsReasonAllowed(AvailabilityStatus status, AvailabilityReason reason) => status switch
    {
        AvailabilityStatus.Available => reason == AvailabilityReason.Confirmed,
        AvailabilityStatus.Unavailable => reason is AvailabilityReason.Forbidden
            or AvailabilityReason.NotFound
            or AvailabilityReason.Gone,
        AvailabilityStatus.Unknown => reason is not (AvailabilityReason.Confirmed
            or AvailabilityReason.Forbidden
            or AvailabilityReason.NotFound
            or AvailabilityReason.Gone),
        _ => false,
    };

    /// <summary>Каноническая запись «Статус/Причина».</summary>
    public override string ToString() => $"{Status}/{Reason}";
}
