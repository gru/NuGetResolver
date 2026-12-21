namespace NuGetResolver.Domain;

/// <summary>
/// Нормализованная причина того, что метаданные отсутствуют или неизвестны: индекс версий пакета, метаданные
/// версии, dependency groups, assets, данные источника целиком. Отдельно от <see cref="AvailabilityReason"/>,
/// которая описывает только результат пробного GET содержимого пакета.
/// </summary>
/// <remarks>
/// Причина различает «ещё не собирали» (<see cref="NotCollected"/> — оркестратору нужно собрать недостающее
/// и повторить разрешение) и неудачные попытки получения (<see cref="SourceAccessDenied"/>,
/// <see cref="AuthenticationFailed"/>, <see cref="TemporaryFailure"/>, <see cref="SourceError"/>,
/// <see cref="Corrupted"/>, <see cref="Expired"/>) — по ТЗ §12 это неполнота данных либо <c>CollectionFailed</c>,
/// но никогда не «пакетов нет». Какая причина какой статус поиска даёт, решают Solver и оркестратор.
/// </remarks>
public enum MetadataUnavailableReason
{
    /// <summary>Данные ещё не запрашивались (offline-режим, нет в кеше) — нужно собрать.</summary>
    NotCollected = 0,

    /// <summary>403 на service index или общем ресурсе источника: данные источника неполны, но не отсутствуют (ТЗ §9.5).</summary>
    SourceAccessDenied = 1,

    /// <summary>401: аутентификация не удалась; не трактуется как отсутствие данных (ТЗ §9.5).</summary>
    AuthenticationFailed = 2,

    /// <summary>Исчерпаны повторы при временной ошибке (408/429/5xx, таймаут, обрыв соединения).</summary>
    TemporaryFailure = 3,

    /// <summary>Прочая ошибка источника: service index недоступен, некорректный или неожиданный ответ.</summary>
    SourceError = 4,

    /// <summary>Запись кеша повреждена и требует повторного сбора (ТЗ §9.3).</summary>
    Corrupted = 5,

    /// <summary>Срок жизни метаданных истёк — данные нужно обновить (ТЗ §9.3).</summary>
    Expired = 6,
}

/// <summary>
/// Простой признак для причин неизвестности метаданных.
/// </summary>
public static class MetadataUnavailableReasonExtensions
{
    /// <summary>
    /// Является ли причина результатом неудачного получения данных (всё, кроме «ещё не собирали»).
    /// </summary>
    public static bool IsFailedAttempt(this MetadataUnavailableReason reason) =>
        reason != MetadataUnavailableReason.NotCollected;
}
