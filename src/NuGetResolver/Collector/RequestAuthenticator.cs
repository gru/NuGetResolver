namespace NuGetResolver.Collector;

/// <summary>
/// Origin адреса — схема, хост, порт (ТЗ §4.4: «его origin (схема, хост, порт) доверенный»). Единица доверия для
/// заголовка <c>Authorization</c>: один хост с другим портом или схемой — другой origin.
/// </summary>
internal readonly record struct HttpOrigin
{
    private HttpOrigin(string scheme, string host, int port)
    {
        Scheme = scheme;
        Host = host;
        Port = port;
    }

    /// <summary>Схема в нижнем регистре.</summary>
    public string Scheme { get; }

    /// <summary>Хост в нижнем регистре.</summary>
    public string Host { get; }

    /// <summary>Порт (для схемы по умолчанию — 80 или 443).</summary>
    public int Port { get; }

    /// <summary>Защищённая схема: только по https учётные данные передаются.</summary>
    public bool IsHttps => Scheme == Uri.UriSchemeHttps;

    /// <summary>Origin абсолютного адреса.</summary>
    /// <exception cref="ArgumentException">Адрес относительный.</exception>
    public static HttpOrigin FromUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            throw new ArgumentException("Origin определяется только для абсолютного адреса.", nameof(uri));
        }

        return new HttpOrigin(uri.Scheme.ToLowerInvariant(), uri.IdnHost.ToLowerInvariant(), uri.Port);
    }
}

/// <summary>
/// Решает для каждого запроса, добавлять ли <c>Authorization: Basic</c> (ТЗ §4.4; задача 4, этап 2).
/// </summary>
/// <remarks>
/// <para>Заголовок уходит только если адрес — https и его origin доверенный. Origin становится доверенным явно
/// (источник помечен аутентифицированным) либо после ответа 401: ровно одна попытка с credentials — и после успеха
/// origin остаётся доверенным до конца работы. Повторный 401 — credentials отклонены: этому origin они больше не
/// передаются.</para>
/// <para>Доверие после 401 распространяется только на origin настроенного источника — тот, куда шёл первый запрос
/// обмена; адрес redirect на чужом origin заголовок не получает никогда, даже если отвечает 401 (иначе любая
/// переадресация уводила бы секрет на чужой хост).</para>
/// <para>Потокобезопасен: состояние разделено между параллельными задачами сбора.</para>
/// </remarks>
public sealed class RequestAuthenticator
{
    /// <summary>Имя заголовка авторизации (в нижнем регистре, как хранятся заголовки запроса).</summary>
    public const string AuthorizationHeader = "authorization";

    private readonly object _sync = new();
    private readonly HashSet<HttpOrigin> _sources = [];
    private readonly HashSet<HttpOrigin> _trusted = [];
    private readonly HashSet<HttpOrigin> _rejected = [];

    /// <summary>
    /// Создаёт аутентификатор для настроенных источников.
    /// </summary>
    /// <param name="credentials">Общая пара учётных данных или <see langword="null"/> (публичные feeds, анонимный доступ).</param>
    /// <param name="sources">Адреса всех настроенных источников: их origin'ы могут получить доверие после 401.</param>
    /// <param name="authenticatedSources">Адреса источников, помеченных аутентифицированными: их origin'ы доверенные
    /// явно.</param>
    /// <exception cref="ArgumentException">Аутентифицированный источник не по https, а credentials заданы: по http
    /// секрет не передаётся.</exception>
    public RequestAuthenticator(Credentials? credentials, IEnumerable<Uri> sources, IEnumerable<Uri> authenticatedSources)
    {
        Credentials = credentials;
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(authenticatedSources);

        foreach (var url in sources)
        {
            _sources.Add(HttpOrigin.FromUri(url));
        }

        foreach (var url in authenticatedSources)
        {
            var origin = HttpOrigin.FromUri(url);
            _sources.Add(origin);
            if (credentials is not null && !origin.IsHttps)
            {
                throw new ArgumentException(
                    $"Аутентифицированный источник должен использовать https — по незащищённому адресу учётные данные не передаются: {SafeUrl.Of(url)}.",
                    nameof(authenticatedSources));
            }

            _trusted.Add(origin);
        }
    }

    /// <summary>Общая пара учётных данных или <see langword="null"/>.</summary>
    public Credentials? Credentials { get; }

    /// <summary>Задана ли пара учётных данных.</summary>
    public bool HasCredentials => Credentials is not null;

    /// <summary>Относится ли адрес к настроенному источнику (тот же origin).</summary>
    public bool IsConfiguredSource(Uri uri) => IsConfiguredSource(HttpOrigin.FromUri(uri));

    /// <summary>
    /// Доверяется ли origin адреса: явно (аутентифицированный источник) или после успешной аутентификации.
    /// Сам по себе признак не означает, что заголовок уйдёт: нужны https, credentials и неотклонённые credentials.
    /// </summary>
    public bool IsTrustedOrigin(Uri uri)
    {
        var origin = HttpOrigin.FromUri(uri);
        lock (_sync)
        {
            return _trusted.Contains(origin);
        }
    }

    /// <summary>Отклонил ли origin credentials в этой работе (ответил 401 на запрос с заголовком).</summary>
    public bool IsRejectedOrigin(Uri uri)
    {
        var origin = HttpOrigin.FromUri(uri);
        lock (_sync)
        {
            return _rejected.Contains(origin);
        }
    }

    /// <summary>
    /// Добавляет <c>Authorization: Basic</c>, если адрес — https, его origin доверенный и credentials не отклонены;
    /// иначе возвращает запрос без изменений. Уже заданный заголовок не заменяется.
    /// </summary>
    public HttpRequest Apply(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Credentials is not { } credentials
            || !request.Uri.IsAbsoluteUri
            || request.HasHeader(AuthorizationHeader)
            || !MaySendCredentials(HttpOrigin.FromUri(request.Uri)))
        {
            return request;
        }

        var headers = new List<KeyValuePair<string, string>>(request.Headers)
        {
            new(AuthorizationHeader, credentials.ToAuthorizationValue()),
        };
        return new HttpRequest(request.Uri, request.Method, headers);
    }

    /// <summary>Можно ли после 401 от этого origin попробовать credentials: они заданы, не отклонены, origin — https
    /// и относится к настроенному источнику.</summary>
    internal bool CanAuthenticateAfterChallenge(HttpOrigin origin) =>
        HasCredentials && origin.IsHttps && IsConfiguredSource(origin) && !IsRejected(origin);

    /// <summary>Origin ответил 401 на анонимный запрос и ему передаются credentials: с этого момента доверенный.</summary>
    internal void MarkTrusted(HttpOrigin origin)
    {
        lock (_sync)
        {
            _trusted.Add(origin);
            _rejected.Remove(origin);
        }
    }

    /// <summary>Origin отклонил credentials (401 на запрос с заголовком): больше им они не передаются.</summary>
    internal void MarkRejected(HttpOrigin origin)
    {
        lock (_sync)
        {
            _rejected.Add(origin);
        }
    }

    private bool IsConfiguredSource(HttpOrigin origin)
    {
        lock (_sync)
        {
            return _sources.Contains(origin);
        }
    }

    private bool IsRejected(HttpOrigin origin)
    {
        lock (_sync)
        {
            return _rejected.Contains(origin);
        }
    }

    private bool MaySendCredentials(HttpOrigin origin)
    {
        lock (_sync)
        {
            return origin.IsHttps && _trusted.Contains(origin) && !_rejected.Contains(origin);
        }
    }
}

/// <summary>Ответ одного логического запроса с учётом redirect-переходов: где он получен и ушёл ли с запросом заголовок авторизации.</summary>
internal readonly struct HttpSend
{
    internal HttpSend(HttpResponse response, Uri uri, bool withAuthorization)
    {
        Response = response;
        Uri = uri;
        WithAuthorization = withAuthorization;
        Origin = HttpOrigin.FromUri(uri);
    }

    /// <summary>Последний ответ цепочки.</summary>
    internal HttpResponse Response { get; }

    /// <summary>Адрес, с которого получен последний ответ.</summary>
    internal Uri Uri { get; }

    /// <summary>Origin адреса последнего ответа.</summary>
    internal HttpOrigin Origin { get; }

    /// <summary>Ушёл ли с последним запросом заголовок <c>Authorization</c>.</summary>
    internal bool WithAuthorization { get; }
}

/// <summary>Итог одного обмена: значение, прочитанное из тела успешного ответа, либо классифицированная неудача.</summary>
internal sealed class HttpCallResult<T>
{
    private HttpCallResult(T value, int statusCode, int sends, HttpFailure? failure)
    {
        Value = value;
        StatusCode = statusCode;
        Sends = sends;
        Failure = failure;
    }

    internal static HttpCallResult<T> Ok(T value, int statusCode, int sends) => new(value, statusCode, sends, null);

    internal static HttpCallResult<T> Failed(HttpFailure failure) => new(default!, 0, failure.Attempts, failure);

    /// <summary>Обмен завершён успешно: тело прочитано потребителем.</summary>
    internal bool Succeeded => Failure is null;

    /// <summary>Значение, возвращённое потребителем тела.</summary>
    internal T Value { get; }

    /// <summary>Статус успешного ответа (200 или 206).</summary>
    internal int StatusCode { get; }

    /// <summary>Число HTTP-запросов обмена (попытки, redirect-переходы не считаются).</summary>
    internal int Sends { get; }

    /// <summary>Итог неудачи или <see langword="null"/>.</summary>
    internal HttpFailure? Failure { get; }
}

/// <summary>Временный сбой внутри обмена (статус 408/429/5xx, таймаут, обрыв): повторить по политике.</summary>
internal sealed class HttpCallTransientException : Exception
{
    internal HttpCallTransientException(int? httpStatus, string? retryAfter, string description, Exception? innerException)
        : base(description, innerException)
    {
        HttpStatus = httpStatus;
        RetryAfter = retryAfter;
    }

    /// <summary>Статус ответа или <see langword="null"/>, если ответа не было.</summary>
    internal int? HttpStatus { get; }

    /// <summary>Значение <c>Retry-After</c> ответа.</summary>
    internal string? RetryAfter { get; }
}

/// <summary>Ошибка протокола внутри обмена (TLS, некорректный redirect): итог — <see cref="HttpVerdict.ProtocolError"/>.</summary>
internal sealed class HttpCallProtocolException : Exception
{
    internal HttpCallProtocolException(int? httpStatus, string description, Exception? innerException)
        : base(description, innerException)
    {
        HttpStatus = httpStatus;
    }

    /// <summary>Статус ответа или <see langword="null"/>.</summary>
    internal int? HttpStatus { get; }
}

/// <summary>
/// Исполнитель одного логического HTTP-запроса — общее ядро <c>NuGetV3Client</c> и <c>ContentProber</c>
/// (задача 4, этап 2; ТЗ §4.4, §9.5–9.6): redirect вручную, одна попытка с credentials после 401, повторы
/// временных ошибок по <see cref="RetryPolicy"/>, чтение тела внутри цикла (обрыв тела — тоже временная ошибка).
/// Ходит в сеть только через <see cref="ITransport"/>.
/// </summary>
/// <remarks>
/// <para>Redirect (301, 302, 303, 307, 308; не больше 5 переходов) обрабатывается вручную: на каждом переходе
/// <see cref="RequestAuthenticator.Apply"/> заново решает, передавать ли заголовок — тот же origin сохраняет его,
/// другой origin получает только если доверенный. Переход https → http не выполняется никогда, redirect без
/// корректного <c>Location</c>, на адрес с userinfo или с превышением предела переходов — <see cref="HttpVerdict.ProtocolError"/>.</para>
/// <para>401: одна попытка с credentials, если они есть и 401 ответил origin настроенного источника — тот, куда шёл
/// первый запрос; повторный 401 — <see cref="HttpVerdict.AuthenticationFailed"/>, новых попыток нет. Попытка с
/// credentials и обычный GET после 416/405 не считаются попытками повтора и выполняются без задержки.</para>
/// <para>Таймаут, обрыв соединения и обрыв тела — <see cref="HttpVerdict.Retry"/>; ошибка TLS и некорректный
/// HTTP-ответ — <see cref="HttpVerdict.ProtocolError"/> с безопасным текстом. По исчерпании попыток итоговый
/// вердикт — <see cref="HttpVerdict.Retry"/> с числом попыток и статусом последнего ответа.</para>
/// </remarks>
internal sealed class HttpCallRunner
{
    /// <summary>Предел redirect-переходов одного запроса.</summary>
    internal const int MaxRedirects = 5;

    private const string RangeHeader = "range";

    private readonly ITransport _transport;
    private readonly RequestAuthenticator _authenticator;
    private readonly RetryPolicy _policy;
    private readonly Action<CollectLogEntry>? _log;

    /// <param name="transport">Транспорт — единственный канал в сеть.</param>
    /// <param name="authenticator">Решает, передавать ли заголовок <c>Authorization</c>.</param>
    /// <param name="policy">Политика повторов временных ошибок.</param>
    /// <param name="log">Приёмник строк журнала обменов с повторами (ТЗ §9.6) или <see langword="null"/> — обмены не
    /// журналируются. Вызывается из задач обмена; синхронизацию обеспечивает получатель.</param>
    internal HttpCallRunner(ITransport transport, RequestAuthenticator authenticator, RetryPolicy policy, Action<CollectLogEntry>? log = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _log = log;
    }

    /// <summary>
    /// Выполняет логический GET-запрос и читает тело успешного ответа через <paramref name="consume"/> внутри цикла.
    /// </summary>
    /// <param name="uri">Исходный абсолютный http(s)-адрес.</param>
    /// <param name="headers">Заголовки запроса (имена в любом регистре).</param>
    /// <param name="endpoint">Тип endpoint — задаёт классификацию статусов.</param>
    /// <param name="allowPlainGet">Допустим ли один обычный GET без Range после 416/405 (содержимое пакета).</param>
    /// <param name="consume">Читает тело; <see cref="InvalidResponseException"/> означает некорректный ответ
    /// (итог — ошибка протокола, без повтора), <see cref="TransportException"/> и <see cref="IOException"/> — обрыв
    /// (временная ошибка).</param>
    /// <param name="cancellationToken">Токен отмены: отменяет и запросы, и ожидания повторов.</param>
    /// <exception cref="ArgumentException">Адрес не абсолютный или не http(s).</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён.</exception>
    /// <remarks>Журнал (ТЗ §9.6): каждая попытка, после которой следует повтор, — строка с номером попытки, статусом и
    /// задержкой; обмен, шедший не с первой попытки, — строка окончательного результата, в том числе когда обмен
    /// прерван отменой (<see cref="CollectLogKind.Cancelled"/>): строка повтора никогда не остаётся без итога. Обмен,
    /// успешный с первой попытки, в журнал не попадает. Строки содержат адрес без userinfo, query и fragment и никогда —
    /// заголовки.</remarks>
    internal async Task<HttpCallResult<T>> SendAsync<T>(
        Uri uri,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        HttpEndpointKind endpoint,
        bool allowPlainGet,
        Func<Stream, CancellationToken, Task<T>> consume,
        CancellationToken cancellationToken)
    {
        var exchange = new ExchangeState();
        HttpCallResult<T> result;
        try
        {
            result = await SendCoreAsync(uri, headers, endpoint, allowPlainGet, consume, cancellationToken, exchange).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (_log is not null && (exchange.Retried || exchange.Credentials || exchange.PlainGet))
            {
                _log(new CollectLogEntry(CollectLogKind.Cancelled, endpoint, exchange.Sends, exchange.LastStatus, null, SafeUrl.Of(uri), null));
            }

            throw;
        }

        if (_log is not null && (exchange.Retried || exchange.Credentials || exchange.PlainGet))
        {
            var failure = result.Failure;
            _log(new CollectLogEntry(
                result.Succeeded ? CollectLogKind.Completed : CollectLogKind.Failed,
                endpoint,
                exchange.Sends,
                result.Succeeded ? result.StatusCode : failure!.HttpStatus,
                null,
                SafeUrl.Of(uri),
                failure?.Detail));
        }

        return result;
    }

    private async Task<HttpCallResult<T>> SendCoreAsync<T>(
        Uri uri,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        HttpEndpointKind endpoint,
        bool allowPlainGet,
        Func<Stream, CancellationToken, Task<T>> consume,
        CancellationToken cancellationToken,
        ExchangeState exchange)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(consume);
        if (!HttpAddress.IsHttp(uri))
        {
            throw new ArgumentException("Запрос к транспорту — абсолютный http- или https-адрес.", nameof(uri));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var requestHeaders = HeaderPairs.Normalize(headers, nameof(headers));
        var firstOrigin = HttpOrigin.FromUri(uri);
        var attempt = 1;
        var sends = 0;
        var credentialsTried = false;
        var plainGetTried = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sends++;
            exchange.Sends = sends;
            exchange.LastStatus = null;

            HttpSend? send = null;
            HttpCallTransientException? transient = null;
            var succeeded = false;
            var value = default(T);
            var status = 0;
            try
            {
                send = await SendOnceAsync(uri, requestHeaders, cancellationToken).ConfigureAwait(false);
                var response = send.Value.Response;
                status = response.StatusCode;
                exchange.LastStatus = status;
                switch (HttpClassifier.Classify(endpoint, status))
                {
                    case HttpVerdict.Ok:
                        try
                        {
                            value = await consume(response.Content, cancellationToken).ConfigureAwait(false);
                        }
                        catch (InvalidResponseException invalid)
                        {
                            return HttpCallResult<T>.Failed(Failure(new HttpVerdict.ProtocolError(), uri, endpoint, sends, status, invalid.Message));
                        }
                        catch (Exception exception) when (TryReadFailure(exception, out var readFailure))
                        {
                            if (readFailure is TransportFailure.TimedOut or TransportFailure.ConnectionFailed)
                            {
                                // Обрыв тела после заголовков — временная ошибка: ответа целиком нет, статуса у попытки тоже.
                                transient = new HttpCallTransientException(null, null, TransportErrors.Describe(exception), exception);
                                break;
                            }

                            return HttpCallResult<T>.Failed(Failure(
                                new HttpVerdict.ProtocolError(), uri, endpoint, sends, httpStatus: null, TransportErrors.Describe(exception)));
                        }

                        succeeded = true;
                        break;

                    case HttpVerdict.AuthenticationFailed
                        when !send.Value.WithAuthorization
                            && !credentialsTried
                            && send.Value.Origin == firstOrigin
                            && _authenticator.CanAuthenticateAfterChallenge(send.Value.Origin):

                        // Ровно одна попытка с credentials — с исходного адреса; redirect-переходы переиграются
                        // по правилам заголовка (чужой origin его не получит).
                        _authenticator.MarkTrusted(send.Value.Origin);
                        credentialsTried = true;
                        exchange.Credentials = true;
                        Log(CollectLogKind.Credentials, endpoint, sends, status, null, uri);
                        continue;

                    case HttpVerdict.AuthenticationFailed:
                        if (send.Value.WithAuthorization)
                        {
                            _authenticator.MarkRejected(send.Value.Origin);
                        }

                        return HttpCallResult<T>.Failed(Failure(new HttpVerdict.AuthenticationFailed(), uri, endpoint, sends, status, null));

                    case HttpVerdict.RetryPlainGet when allowPlainGet && !plainGetTried:
                        // Один раз обычный GET без Range тем же правилам.
                        plainGetTried = true;
                        exchange.PlainGet = true;
                        Log(CollectLogKind.PlainGet, endpoint, sends, status, null, uri);
                        requestHeaders = HeaderPairs.Without(requestHeaders, RangeHeader);
                        continue;

                    case HttpVerdict.RetryPlainGet:
                        return HttpCallResult<T>.Failed(Failure(
                            new HttpVerdict.ProtocolError(),
                            uri,
                            endpoint,
                            sends,
                            status,
                            plainGetTried ? "сервер отклоняет и Range-запрос, и обычный GET" : "сервер отклонил запрос методом или Range"));

                    case HttpVerdict.Retry:
                        transient = new HttpCallTransientException(status, response.Header("retry-after"), $"временная ошибка HTTP {status}", null);
                        break;

                    case var final:
                        return HttpCallResult<T>.Failed(Failure(final, uri, endpoint, sends, status, null));
                }
            }
            catch (HttpCallTransientException caught)
            {
                transient = caught;
            }
            catch (HttpCallProtocolException protocol)
            {
                return HttpCallResult<T>.Failed(
                    Failure(new HttpVerdict.ProtocolError(), uri, endpoint, sends, protocol.HttpStatus, protocol.Message));
            }
            finally
            {
                send?.Response.Content.Dispose();
            }

            if (succeeded)
            {
                return HttpCallResult<T>.Ok(value!, status, sends);
            }

            // Временная ошибка: повтор по политике либо остановка со статусом временной ошибки.
            var lastStatus = transient!.HttpStatus;
            if (attempt >= _policy.MaxAttempts)
            {
                return HttpCallResult<T>.Failed(Failure(
                    new HttpVerdict.Retry(), uri, endpoint, sends, lastStatus,
                    $"исчерпаны попытки ({_policy.MaxAttempts}): {transient.Message}"));
            }

            var delay = _policy.DelayBeforeRetry(attempt, transient.RetryAfter);
            if (delay is { } planned)
            {
                exchange.Retried = true;
                Log(CollectLogKind.Retry, endpoint, sends, lastStatus, planned, uri);
            }

            if (delay is null)
            {
                return HttpCallResult<T>.Failed(Failure(
                    new HttpVerdict.Retry(), uri, endpoint, sends, lastStatus,
                    $"Retry-After превышает предел {_policy.MaxRetryAfter.TotalSeconds:0.#} с, повтор не выполняется: {transient.Message}"));
            }

            await _policy.WaitAsync(delay.Value, cancellationToken).ConfigureAwait(false);
            attempt++;
        }
    }

    private async Task<HttpSend> SendOnceAsync(Uri start, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
    {
        var current = start;
        var hops = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = _authenticator.Apply(new HttpRequest(current, HttpMethod.Get, headers));
            HttpResponse response;
            try
            {
                response = await _transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (TryReadFailure(exception, out var failure))
            {
                if (failure is TransportFailure.TimedOut or TransportFailure.ConnectionFailed)
                {
                    throw new HttpCallTransientException(null, null, TransportErrors.Describe(exception), exception);
                }

                throw new HttpCallProtocolException(null, TransportErrors.Describe(exception), exception);
            }

            if (!HttpClassifier.IsRedirect(response.StatusCode))
            {
                return new HttpSend(response, current, request.HasHeader(RequestAuthenticator.AuthorizationHeader));
            }

            try
            {
                if (hops >= MaxRedirects)
                {
                    throw new HttpCallProtocolException(response.StatusCode, $"превышен предел перенаправлений ({MaxRedirects})", null);
                }

                current = RedirectTarget(current, response);
                hops++;
            }
            finally
            {
                response.Content.Dispose();
            }
        }
    }

    private static Uri RedirectTarget(Uri current, HttpResponse response)
    {
        var location = response.Header("location");
        if (string.IsNullOrWhiteSpace(location))
        {
            throw new HttpCallProtocolException(response.StatusCode, "redirect без заголовка Location", null);
        }

        // Управляющие символы и пробелы недопустимы в адресе; Uri прощает их и превращает в путь на том же origin.
        if (location!.Any(static character => char.IsControl(character) || character == ' '))
        {
            throw new HttpCallProtocolException(response.StatusCode, "redirect с некорректным заголовком Location", null);
        }

        if (!Uri.TryCreate(current, location, out var target) || !target.IsAbsoluteUri)
        {
            throw new HttpCallProtocolException(response.StatusCode, "redirect с некорректным заголовком Location", null);
        }

        if (!HttpAddress.IsHttp(target))
        {
            throw new HttpCallProtocolException(response.StatusCode, "redirect на адрес с недопустимой схемой не выполняется", null);
        }

        if (!string.IsNullOrEmpty(target.UserInfo))
        {
            throw new HttpCallProtocolException(response.StatusCode, "redirect на адрес с учётными данными не выполняется", null);
        }

        if (current.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp)
        {
            throw new HttpCallProtocolException(
                response.StatusCode,
                $"переход с понижением https до http не выполняется ({SafeUrl.Of(current)} → {SafeUrl.Of(target)})",
                null);
        }

        return target;
    }

    private static bool TryReadFailure(Exception exception, out TransportFailure failure)
    {
        switch (exception)
        {
            case TransportException transport:
                failure = transport.Failure;
                return true;
            case IOException:
                // Транспорт, не приведший сбой к TransportException: любое чтение тела — обрыв соединения.
                failure = TransportFailure.ConnectionFailed;
                return true;
            default:
                failure = default;
                return false;
        }
    }

    private void Log(CollectLogKind kind, HttpEndpointKind endpoint, int attempt, int? httpStatus, TimeSpan? delay, Uri uri) =>
        _log?.Invoke(new CollectLogEntry(kind, endpoint, attempt, httpStatus, delay, SafeUrl.Of(uri), null));

    private static HttpFailure Failure(
        HttpVerdict verdict,
        Uri uri,
        HttpEndpointKind endpoint,
        int attempts,
        int? httpStatus,
        string? detail) => new(verdict, endpoint, uri, attempts, httpStatus, detail);

    /// <summary>Номер последнего запроса обмена, статус его ответа и то, что было в обмене: повторы, запрос с
    /// credentials, обычный GET.</summary>
    private sealed class ExchangeState
    {
        internal int Sends { get; set; } = 1;

        internal int? LastStatus { get; set; }

        internal bool Retried { get; set; }

        internal bool Credentials { get; set; }

        internal bool PlainGet { get; set; }
    }
}
