using System.Net;
using System.Net.Http;
using System.Security.Authentication;

namespace NuGetResolver.Collector;

/// <summary>
/// Транспорт над <see cref="HttpClient"/> (задача 4, этап 2): redirect выключен (3xx возвращается как есть —
/// переходы и заголовок авторизации контролирует вызывающий), тело ответа не читается и не буферизуется,
/// заголовки ответа — в нижнем регистре, таймаут запроса настраивается и отзывается токеном, проверка сертификатов
/// не отключается.
/// </summary>
/// <remarks>
/// <para>Сбои сети приводятся к <see cref="TransportException"/> с видом <see cref="TransportFailure"/>: таймаут,
/// обрыв соединения (в том числе при чтении тела), ошибка TLS (текст безопасен — адрес без userinfo, query и
/// fragment), некорректный HTTP-ответ. Отмена токеном вызывающего — <see cref="OperationCanceledException"/>.</para>
/// <para>Проверка сертификатов остаётся системной: <c>SslOptions.RemoteCertificateValidationCallback</c> не задаётся
/// и никогда не подменяется (ТЗ §9.5).</para>
/// </remarks>
public sealed class HttpClientTransport : ITransport, IDisposable
{
    /// <summary>Таймаут запроса по умолчанию — 30 секунд.</summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _client;
    private readonly HttpMessageHandler _handler;
    private readonly bool _ownsHandler;

    /// <summary>Создаёт транспорт над настоящим сетевым обработчиком.</summary>
    /// <param name="requestTimeout">Таймаут запроса (положительный; <see langword="null"/> — 30 секунд).</param>
    /// <exception cref="ArgumentOutOfRangeException">Таймаут не положителен или больше 24,8 дня.</exception>
    public HttpClientTransport(TimeSpan? requestTimeout = null)
        : this(CreateHandler(), requestTimeout, ownsHandler: true)
    {
    }

    /// <summary>
    /// Создаёт транспорт над заданным обработчиком — для тестов и специальных конфигураций сети.
    /// </summary>
    /// <param name="handler">Обработчик HTTP.</param>
    /// <param name="requestTimeout">Таймаут запроса (положительный; <see langword="null"/> — 30 секунд).</param>
    /// <param name="ownsHandler">Освобождать ли обработчик вместе с транспортом.</param>
    /// <exception cref="ArgumentOutOfRangeException">Таймаут не положителен или больше 24,8 дня.</exception>
    public HttpClientTransport(HttpMessageHandler handler, TimeSpan? requestTimeout = null, bool ownsHandler = true)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var timeout = requestTimeout ?? DefaultRequestTimeout;
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(int.MaxValue))
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout), requestTimeout, "Таймаут запроса должен быть положительным и не больше int.MaxValue миллисекунд.");
        }

        RequestTimeout = timeout;
        _handler = handler;
        _ownsHandler = ownsHandler;
        _client = new HttpClient(handler, disposeHandler: false) { Timeout = timeout };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd($"nuget-resolver/{typeof(HttpClientTransport).Assembly.GetName().Version!.Major}");
    }

    /// <summary>Таймаут запроса.</summary>
    public TimeSpan RequestTimeout { get; }

    /// <summary>
    /// Отправляет запрос и возвращает ответ; тело не читается и не буферизуется — поток принадлежит вызывающему.
    /// </summary>
    /// <exception cref="ArgumentException">Адрес не абсолютный, не http(s) или содержит userinfo.</exception>
    /// <exception cref="TransportException">Сбой сети, таймаут, TLS, некорректный ответ.</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён токеном.</exception>
    public async Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var uri = request.Uri;
        if (!HttpAddress.IsHttp(uri))
        {
            throw new ArgumentException("Транспорт выполняет только абсолютные http- и https-запросы.", nameof(request));
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("Адрес запроса не должен содержать учётные данные.", nameof(request));
        }

        // Токен с таймаутом живёт, пока вызывающий читает тело: он отменяет и запрос, и чтение; освобождает его поток.
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellation.CancelAfter(RequestTimeout);
        var token = cancellation.Token;
        try
        {
            using var message = new HttpRequestMessage(request.Method, uri);
            foreach (var (name, value) in request.Headers)
            {
                if (!message.Headers.TryAddWithoutValidation(name, value))
                {
                    throw new ArgumentException($"Недопустимый заголовок «{name}».", nameof(request));
                }
            }

            var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            try
            {
                var content = response.Content is null ? Stream.Null : await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                return new HttpResponse(
                    (int)response.StatusCode,
                    LowerCaseHeaders(response),
                    new TransportStream(content, response, cancellation, cancellationToken, uri));
            }
            catch (Exception exception)
            {
                response.Dispose();
                throw TransportErrors.Translate(exception, uri, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            cancellation.Dispose();
            throw TransportErrors.Translate(exception, uri, cancellationToken);
        }
    }

    /// <summary>Освобождает клиент и, если транспорту принадлежит, обработчик.</summary>
    public void Dispose()
    {
        _client.Dispose();
        if (_ownsHandler)
        {
            _handler.Dispose();
        }
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        // Redirect обрабатывается вручную: на каждом переходе заново решается, можно ли передать Authorization.
        AllowAutoRedirect = false,

        // Сжатые по Content-Encoding ответы (registration, service index) разбирает HttpClient; байты .nupkg
        // запрашиваются с Accept-Encoding: identity, поэтому проверка сигнатуры видит содержимое как есть.
        AutomaticDecompression = DecompressionMethods.All,

        // Регулярное пересоздание подключений подхватывает изменение DNS долгого сбора.
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),

        // Проверка сертификатов — системная (SslOptions не настраивается): проверка не отключается никогда.
    };

    private static IReadOnlyDictionary<string, string> LowerCaseHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers)
        {
            headers[name.ToLowerInvariant()] = string.Join(", ", values);
        }

        if (response.Content is not null)
        {
            foreach (var (name, values) in response.Content.Headers)
            {
                headers.TryAdd(name.ToLowerInvariant(), string.Join(", ", values));
            }
        }

        return headers;
    }
}

/// <summary>
/// Поток тела ответа: читает поток <see cref="HttpClient"/>, не буферизуя; сбои чтения приводит к
/// <see cref="TransportException"/>, а освобождение потока освобождает ответ и токен таймаута (закрывает соединение,
/// если тело не дочитано).
/// </summary>
internal sealed class TransportStream : Stream
{
    private readonly Stream _inner;
    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationToken _callerToken;
    private readonly Uri _uri;
    private bool _disposed;

    internal TransportStream(
        Stream inner,
        HttpResponseMessage response,
        CancellationTokenSource cancellation,
        CancellationToken callerToken,
        Uri uri)
    {
        _inner = inner;
        _response = response;
        _cancellation = cancellation;
        _callerToken = callerToken;
        _uri = uri;
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        try
        {
            return _inner.Read(buffer, offset, count);
        }
        catch (Exception exception)
        {
            throw TransportErrors.Translate(exception, _uri, _callerToken);
        }
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        try
        {
            return await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw TransportErrors.Translate(exception, _uri, _callerToken);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw TransportErrors.Translate(exception, _uri, _callerToken);
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try
            {
                _inner.Dispose();
            }
            finally
            {
                _response.Dispose();
                _cancellation.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _response.Dispose();
                _cancellation.Dispose();
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Приведение сбоев <see cref="HttpClient"/> к видам <see cref="TransportFailure"/> и безопасный текст ошибки
/// (ТЗ §9.5: таймаут и обрыв — временные; TLS и некорректный ответ — ошибка протокола; без адреса с секретом).
/// </summary>
internal static class TransportErrors
{
    /// <summary>Вид сбоя исключения транспорта.</summary>
    internal static TransportFailure KindOf(Exception exception) => exception switch
    {
        TransportException transport => transport.Failure,
        HttpRequestException http => KindOf(http),
        HttpProtocolException => TransportFailure.InvalidResponse,
        HttpIOException httpIo => IsProtocol(httpIo.HttpRequestError) ? TransportFailure.InvalidResponse : TransportFailure.ConnectionFailed,
        IOException => TransportFailure.ConnectionFailed,
        OperationCanceledException => TransportFailure.TimedOut,
        _ => TransportFailure.ConnectionFailed,
    };

    /// <summary>Безопасный текст сбоя транспорта (для диагностики; без заголовков и без userinfo/query адреса).</summary>
    internal static string Describe(Exception exception) => exception switch
    {
        TransportException transport => transport.Message,
        HttpRequestException => $"({Text(KindOf(exception))}) {Chain(exception)}",
        OperationCanceledException => Text(TransportFailure.TimedOut),
        _ => $"{Text(KindOf(exception))}: {exception.Message}",
    };

    internal static Exception Translate(Exception exception, Uri uri, CancellationToken callerToken)
    {
        switch (exception)
        {
            case TransportException:
                return exception;
            case OperationCanceledException when !callerToken.IsCancellationRequested:
                return new TransportException(
                    $"Таймаут запроса {SafeUrl.Of(uri)} ({exception.Message}).", TransportFailure.TimedOut, exception);
            case OperationCanceledException canceled:
                return new OperationCanceledException("Запрос отменён.", canceled, callerToken);
            case Exception when callerToken.IsCancellationRequested:
                // Отмена пришла, пока выполнялся запрос: любой сбой на этом фоне — отмена, а не ошибка сети.
                return new OperationCanceledException("Запрос отменён.", exception, callerToken);
            case HttpRequestException:
            case IOException:
                return new TransportException($"{Text(KindOf(exception))} ({SafeUrl.Of(uri)}): {Chain(exception)}", KindOf(exception), exception);
            default:
                return exception;
        }
    }

    private static TransportFailure KindOf(HttpRequestException exception)
    {
        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError || exception.InnerException is AuthenticationException)
        {
            return TransportFailure.TlsFailed;
        }

        return IsProtocol(exception.HttpRequestError) ? TransportFailure.InvalidResponse : TransportFailure.ConnectionFailed;
    }

    private static bool IsProtocol(HttpRequestError error) => error is HttpRequestError.InvalidResponse
        or HttpRequestError.HttpProtocolError
        or HttpRequestError.ProxyTunnelError
        or HttpRequestError.UserAuthenticationError
        or HttpRequestError.ExtendedConnectNotSupported;

    private static string Chain(Exception exception) =>
        exception.Message + (exception.InnerException is { } inner ? $" — {inner.Message}" : string.Empty);

    private static string Text(TransportFailure failure) => failure switch
    {
        TransportFailure.TimedOut => "истёк таймаут запроса",
        TransportFailure.ConnectionFailed => "соединение не установлено или оборвалось",
        TransportFailure.TlsFailed => "ошибка TLS: защищённое соединение не установлено, сертификат не прошёл проверку",
        _ => "некорректный HTTP-ответ сервера или прокси",
    };
}
