using NuGetResolver.Domain;

namespace NuGetResolver.Collector;

/// <summary>
/// Вердикт классификации HTTP-ответа по типу endpoint (задача 4, этап 2; таблица ТЗ §9.5). Дискриминированное
/// объединение: варианты с причиной несут её, остальные — одиночные значения.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="Ok"/> — 200/206; для содержимого пакета подтверждением является только полученные байты пакета
/// (решает <c>ContentProber</c>);</item>
/// <item><see cref="Retry"/> — временная ошибка (408, 429, 500, 502, 503, 504, таймаут, обрыв до данных); итоговым
/// вердиктом становится, когда попытки исчерпаны;</item>
/// <item><see cref="RetryPlainGet"/> — 416/405 на содержимом: один раз обычный GET без Range;</item>
/// <item><see cref="Unavailable"/> — пакет или версия подтверждённо недоступны в этом feed (403, 404, 410);</item>
/// <item><see cref="AuthenticationFailed"/> — 401 после единственной попытки с общими credentials (или без них);
/// никогда не трактуется как отсутствие версии;</item>
/// <item><see cref="SourceUnavailable"/> — источник недоступен с причиной метаданных (403, 404, 410 на service
/// index);</item>
/// <item><see cref="ProtocolError"/> — прочие 4xx/5xx, некорректный ответ, ошибка TLS, неожиданный redirect.</item>
/// </list>
/// </remarks>
public abstract record HttpVerdict
{
    private HttpVerdict()
    {
    }

    /// <summary>Ответ пригоден: 200/206.</summary>
    public sealed record Ok : HttpVerdict;

    /// <summary>Временная ошибка — повторить по политике.</summary>
    public sealed record Retry : HttpVerdict;

    /// <summary>Сервер отклонил Range или метод: один раз повторить обычным GET без Range.</summary>
    public sealed record RetryPlainGet : HttpVerdict;

    /// <summary>Пакет/версия подтверждённо недоступны в данном feed при текущем контексте доступа.</summary>
    public sealed record Unavailable : HttpVerdict
    {
        /// <summary>Создаёт вердикт с причиной недоступности.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Причина не из числа Forbidden, NotFound, Gone.</exception>
        public Unavailable(AvailabilityReason reason)
        {
            if (reason is not (AvailabilityReason.Forbidden or AvailabilityReason.NotFound or AvailabilityReason.Gone))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(reason), reason, "Недоступность версии описывается только причинами Forbidden, NotFound или Gone.");
            }

            Reason = reason;
        }

        /// <summary>Причина недоступности.</summary>
        public AvailabilityReason Reason { get; }
    }

    /// <summary>Аутентификация не удалась: 401 после исчерпания ограниченных попыток с credentials.</summary>
    public sealed record AuthenticationFailed : HttpVerdict;

    /// <summary>Источник или его необходимый endpoint недоступен — данные источника неполны.</summary>
    public sealed record SourceUnavailable : HttpVerdict
    {
        /// <summary>Создаёт вердикт с причиной недоступности источника.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Причина — не результат неудачного получения данных.</exception>
        public SourceUnavailable(MetadataUnavailableReason reason)
        {
            if (reason is not (MetadataUnavailableReason.SourceAccessDenied
                or MetadataUnavailableReason.AuthenticationFailed
                or MetadataUnavailableReason.TemporaryFailure
                or MetadataUnavailableReason.SourceError))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(reason), reason, "Недоступный источник описывается причинами SourceAccessDenied, AuthenticationFailed, TemporaryFailure или SourceError.");
            }

            Reason = reason;
        }

        /// <summary>Причина недоступности источника.</summary>
        public MetadataUnavailableReason Reason { get; }
    }

    /// <summary>Ошибка запроса, прокси, протокола или источника; некорректный ответ; не приравнивается к отсутствию пакета.</summary>
    public sealed record ProtocolError : HttpVerdict;
}

/// <summary>
/// Итог HTTP-обмена, закончившегося неудачей (задача 4, этап 2): окончательный вердикт, число запросов, статус
/// последнего ответа и безопасный текст детали.
/// </summary>
/// <remarks>
/// <para><see cref="Verdict"/> никогда не <see cref="HttpVerdict.Ok"/> и не <see cref="HttpVerdict.RetryPlainGet"/>
/// (промежуточные вердикты); <see cref="HttpVerdict.Retry"/> встречается только как окончательный — попытки
/// исчерпаны либо остановлены слишком большим <c>Retry-After</c>.</para>
/// <para>Никаких секретов: адрес хранится как есть (он нужен вызывающему), но <see cref="ToString"/> и
/// <see cref="Describe"/> печатают его без userinfo, query и fragment; заголовков запись не содержит.</para>
/// </remarks>
public sealed record HttpFailure
{
    /// <summary>Создаёт итог неудачного обмена.</summary>
    /// <exception cref="ArgumentException">Вердикт промежуточный либо ни одного запроса не было.</exception>
    public HttpFailure(
        HttpVerdict verdict,
        HttpEndpointKind endpoint,
        Uri requestUri,
        int attempts,
        int? httpStatus,
        string? detail)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        ArgumentNullException.ThrowIfNull(requestUri);
        if (!Enum.IsDefined(endpoint))
        {
            throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, "Неизвестный тип endpoint.");
        }

        if (verdict is HttpVerdict.Ok or HttpVerdict.RetryPlainGet)
        {
            throw new ArgumentException($"Вердикт {verdict} — промежуточный и не может быть итогом неудачи.", nameof(verdict));
        }

        if (attempts < 1)
        {
            throw new ArgumentException("Неудачный обмен содержит хотя бы одну попытку.", nameof(attempts));
        }

        if (httpStatus is < 100 or > 999)
        {
            throw new ArgumentException("HTTP-статус должен быть в диапазоне 100–999 или отсутствовать.", nameof(httpStatus));
        }

        Verdict = verdict;
        Endpoint = endpoint;
        RequestUri = requestUri;
        Attempts = attempts;
        HttpStatus = httpStatus;
        Detail = detail;
    }

    /// <summary>Окончательный вердикт.</summary>
    public HttpVerdict Verdict { get; }

    /// <summary>Тип endpoint, к которому шёл запрос.</summary>
    public HttpEndpointKind Endpoint { get; }

    /// <summary>Исходный адрес запроса.</summary>
    public Uri RequestUri { get; }

    /// <summary>Число HTTP-запросов в обмене, включая попытку с credentials и обычный GET без Range.</summary>
    public int Attempts { get; }

    /// <summary>Статус последнего ответа или <see langword="null"/>, если ответа не было (таймаут, сбой сети, TLS).</summary>
    public int? HttpStatus { get; }

    /// <summary>Деталь — безопасный текст без секретов.</summary>
    public string? Detail { get; }

    /// <summary>
    /// Причина недоступности метаданных, соответствующая вердикту: для источника — причина его недоступности,
    /// для метаданных пакета — причина отсутствия записи.
    /// </summary>
    public MetadataUnavailableReason MetadataReason => HttpClassifier.MetadataReasonOf(Verdict);

    /// <summary>Состояние источника для этого итога (запись в кеш состояния источника).</summary>
    public SourceState.Unavailable ToSourceState() => new(MetadataReason, Describe());

    /// <summary>Безопасное описание: endpoint, статус последнего ответа, число попыток, адрес без секретов, деталь.</summary>
    public string Describe() =>
        $"{Endpoint}: {(HttpStatus is { } status ? $"HTTP {status}" : "нет ответа")}, попыток: {Attempts}, {SafeUrl.Of(RequestUri)}"
        + (Detail is null ? string.Empty : $" — {Detail}");

    /// <summary>Безопасное описание итога.</summary>
    public override string ToString() => Describe();
}

/// <summary>
/// Классификация HTTP-ответов по типу endpoint (ТЗ §9.5, таблица задачи 4, этап 2) — чистая функция от типа
/// endpoint и статуса.
/// </summary>
/// <remarks>
/// Таймаут, обрыв соединения и ошибка TLS — не статусы; их классифицирует исполнитель запроса по
/// <see cref="TransportFailure"/>: таймаут и обрыв — как <see cref="HttpVerdict.Retry"/>, TLS и некорректный
/// HTTP-ответ — как <see cref="HttpVerdict.ProtocolError"/>.
/// </remarks>
public static class HttpClassifier
{
    /// <summary>Коды redirect, обрабатываемые вручную (ТЗ §4.4): 301, 302, 303, 307, 308.</summary>
    public static IReadOnlyList<int> RedirectStatusCodes { get; } = [301, 302, 303, 307, 308];

    /// <summary>Временные ошибки HTTP: 408, 429, 500, 502, 503, 504.</summary>
    public static IReadOnlyList<int> TransientStatusCodes { get; } = [408, 429, 500, 502, 503, 504];

    /// <summary>Является ли код redirect, который обрабатывается вручную.</summary>
    public static bool IsRedirect(int statusCode) => statusCode is 301 or 302 or 303 or 307 or 308;

    /// <summary>Является ли код временной ошибкой HTTP.</summary>
    public static bool IsTransientStatus(int statusCode) => statusCode is 408 or 429 or 500 or 502 or 503 or 504;

    /// <summary>
    /// Классифицирует ответ endpoint по таблице ТЗ §9.5.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>200/206 — <see cref="HttpVerdict.Ok"/> (для содержимого — при условии полученных байтов пакета);</item>
    /// <item>401 — <see cref="HttpVerdict.AuthenticationFailed"/> (одна попытка с credentials — до классификации
    /// окончательного вердикта);</item>
    /// <item>403 — service index: <c>SourceAccessDenied</c>; иначе <c>Unavailable(Forbidden)</c>;</item>
    /// <item>404/410 — service index: <c>SourceError</c>; иначе <c>Unavailable(NotFound|Gone)</c>;</item>
    /// <item>416/405 — содержимое: <see cref="HttpVerdict.RetryPlainGet"/>; иначе <see cref="HttpVerdict.ProtocolError"/>;</item>
    /// <item>408, 429, 500, 502, 503, 504 — <see cref="HttpVerdict.Retry"/>;</item>
    /// <item>прочее (другие 2xx, 3xx, прочие 4xx/5xx, коды вне диапазона) — <see cref="HttpVerdict.ProtocolError"/>:
    /// ответ не относится к ожидаемому ресурсу.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Неизвестный тип endpoint.</exception>
    public static HttpVerdict Classify(HttpEndpointKind endpoint, int statusCode)
    {
        if (!Enum.IsDefined(endpoint))
        {
            throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, "Неизвестный тип endpoint.");
        }

        return statusCode switch
        {
            200 or 206 => new HttpVerdict.Ok(),
            401 => new HttpVerdict.AuthenticationFailed(),
            403 => endpoint == HttpEndpointKind.ServiceIndex
                ? new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceAccessDenied)
                : new HttpVerdict.Unavailable(AvailabilityReason.Forbidden),
            404 => endpoint == HttpEndpointKind.ServiceIndex
                ? new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceError)
                : new HttpVerdict.Unavailable(AvailabilityReason.NotFound),
            410 => endpoint == HttpEndpointKind.ServiceIndex
                ? new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceError)
                : new HttpVerdict.Unavailable(AvailabilityReason.Gone),
            416 or 405 => endpoint == HttpEndpointKind.PackageContent
                ? new HttpVerdict.RetryPlainGet()
                : new HttpVerdict.ProtocolError(),
            408 or 429 or 500 or 502 or 503 or 504 => new HttpVerdict.Retry(),
            _ => new HttpVerdict.ProtocolError(),
        };
    }

    /// <summary>
    /// Причина недоступности метаданных для окончательного вердикта: источник — его причина; исчерпанные повторы —
    /// <c>TemporaryFailure</c>; ошибка протокола и подтверждённая недоступность пакетного ресурса — <c>SourceError</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="HttpVerdict.Unavailable"/> на метаданных пакета означает, что feed не предоставил ресурс; записи
    /// метаданных в кеше это не соответствует (<c>MetadataUnavailableReason</c> не имеет причины «подтверждённо
    /// недоступен»), поэтому вызывающий решает по самому вердикту (например, исключает версию), а не по этой причине.
    /// </remarks>
    public static MetadataUnavailableReason MetadataReasonOf(HttpVerdict verdict) => verdict switch
    {
        HttpVerdict.SourceUnavailable source => source.Reason,
        HttpVerdict.AuthenticationFailed => MetadataUnavailableReason.AuthenticationFailed,
        HttpVerdict.Retry => MetadataUnavailableReason.TemporaryFailure,
        _ => MetadataUnavailableReason.SourceError,
    };
}

/// <summary>
/// Сигнал потребителя тела ответа исполнителю запроса: ответ получен (статус успешный), но его содержимое
/// некорректный — JSON не разбирается, ответ не относится к запрошенному ресурсу (HTML вместо пакета). Повтором не
/// лечится: итог — <see cref="HttpVerdict.ProtocolError"/>. Сообщение — безопасный текст.
/// </summary>
internal sealed class InvalidResponseException : Exception
{
    internal InvalidResponseException(string message)
        : base(message)
    {
    }

    internal InvalidResponseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
