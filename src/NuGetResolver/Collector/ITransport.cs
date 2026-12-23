using System.Globalization;

namespace NuGetResolver.Collector;

/// <summary>
/// HTTP-запрос к транспорту (задача 4, этап 2): адрес, метод и заголовки. Заголовки передаются списком пар
/// «имя — значение»; имена приводятся к нижнему регистру, каждое имя встречается не более одного раза.
/// </summary>
/// <remarks>
/// <see cref="ToString"/> печатает адрес без userinfo, query и fragment и только имена заголовков: значение
/// заголовка <c>Authorization</c> — секрет и не попадает ни в диагностику, ни в исключения (ТЗ §4.4).
/// </remarks>
public sealed class HttpRequest
{
    private readonly IReadOnlyList<KeyValuePair<string, string>> _headers;

    /// <summary>Создаёт запрос с заголовками.</summary>
    /// <exception cref="ArgumentException">Пустое имя, повтор имени или недопустимое значение заголовка.</exception>
    public HttpRequest(Uri uri, HttpMethod method, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(headers);

        Uri = uri;
        Method = method;
        _headers = HeaderPairs.Normalize(headers, nameof(headers));
    }

    /// <summary>Создаёт запрос без заголовков.</summary>
    public HttpRequest(Uri uri, HttpMethod method)
        : this(uri, method, [])
    {
    }

    /// <summary>Адрес запроса.</summary>
    public Uri Uri { get; }

    /// <summary>Метод запроса.</summary>
    public HttpMethod Method { get; }

    /// <summary>Заголовки с именами в нижнем регистре, в порядке задания.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers => _headers;

    /// <summary>Есть ли заголовок с таким именем (без учёта регистра).</summary>
    public bool HasHeader(string name) => TryGetHeader(name, out _);

    /// <summary>Значение заголовка (без учёта регистра имени) или <see langword="null"/>, если заголовка нет.</summary>
    public string? Header(string name) => TryGetHeader(name, out var value) ? value : null;

    /// <summary>Тот же адрес и метод без заголовка с таким именем (без учёта регистра); если заголовка не было,
    /// возвращается этот же запрос.</summary>
    public HttpRequest WithoutHeader(string name)
    {
        var kept = HeaderPairs.Without(_headers, name);
        return kept.Count == _headers.Count ? this : new HttpRequest(Uri, Method, kept);
    }

    /// <summary>Ищет заголовок по имени (без учёта регистра) и отдаёт его значение.</summary>
    public bool TryGetHeader(string name, out string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        foreach (var (headerName, headerValue) in _headers)
        {
            if (string.Equals(headerName, name, StringComparison.OrdinalIgnoreCase))
            {
                value = headerValue;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    /// <summary>Метод, безопасный адрес (без userinfo, query и fragment) и имена заголовков — без значений.</summary>
    public override string ToString() =>
        $"{Method.Method} {SafeUrl.Of(Uri)} [{string.Join(", ", _headers.Select(static pair => pair.Key))}]";
}

/// <summary>HTTP-ответ транспорта: статус, заголовки с именами в нижнем регистре и тело.</summary>
/// <remarks>
/// <para>Поток <see cref="Content"/> принадлежит вызывающему: транспорт его не закрывает и не буферизует —
/// вызывающий читает ровно столько, сколько нужно, и освобождает поток.</para>
/// <para><see cref="ToString"/> печатает только статус и имена заголовков: значения (например <c>Set-Cookie</c>,
/// <c>WWW-Authenticate</c>) могут содержать токены.</para>
/// </remarks>
public sealed class HttpResponse
{
    private readonly IReadOnlyDictionary<string, string> _headers;

    /// <summary>Создаёт ответ.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Статус вне диапазона 100–999.</exception>
    /// <exception cref="ArgumentException">Пустое имя заголовка либо два заголовка с одним именем после приведения
    /// к нижнему регистру.</exception>
    public HttpResponse(int statusCode, IReadOnlyDictionary<string, string> headers, Stream content)
    {
        if (statusCode is < 100 or > 999)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "HTTP-статус должен быть в диапазоне 100–999.");
        }

        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(content);

        StatusCode = statusCode;
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Имя заголовка ответа должно быть непустой строкой.", nameof(headers));
            }

            if (value is null)
            {
                throw new ArgumentException("Значение заголовка ответа не должно быть null.", nameof(headers));
            }

            var key = name.ToLower(CultureInfo.InvariantCulture);
            if (!normalized.TryAdd(key, value))
            {
                throw new ArgumentException($"Заголовок ответа «{key}» встречается более одного раза.", nameof(headers));
            }
        }

        _headers = normalized;
        Content = content;
    }

    /// <summary>HTTP-статус.</summary>
    public int StatusCode { get; }

    /// <summary>Заголовки ответа: имена в нижнем регистре, поиск без учёта регистра.</summary>
    public IReadOnlyDictionary<string, string> Headers => _headers;

    /// <summary>Тело ответа — поток, принадлежащий вызывающему.</summary>
    public Stream Content { get; }

    /// <summary>Значение заголовка (без учёта регистра имени) или <see langword="null"/>, если заголовка нет.</summary>
    public string? Header(string name) => _headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>Статус и имена заголовков — без значений и без тела.</summary>
    public override string ToString() =>
        $"{StatusCode} [{string.Join(", ", _headers.Keys.OrderBy(static key => key, StringComparer.Ordinal))}]";
}

/// <summary>
/// Транспорт — единственное место, из которого Collector обращается к сети (ТЗ §8, §9; задача 4, этап 2).
/// Выполняет ровно один HTTP-обмен и отдаёт ответ как есть.
/// </summary>
/// <remarks>
/// <para>Redirect транспортом не выполняется: ответ 3xx возвращается вызывающему, который обрабатывает переходы
/// вручную и на каждом переходе заново решает, можно ли передать заголовок <c>Authorization</c> (ТЗ §4.4).</para>
/// <para>Сбои транспорта описывает <see cref="TransportException"/>; отмена — <see cref="OperationCanceledException"/>.
/// Классифицирует ответы и повторы не транспорт, а <c>HttpClassifier</c> и <c>RetryPolicy</c>.</para>
/// </remarks>
public interface ITransport
{
    /// <summary>Выполняет запрос и возвращает ответ; тело не читается и не буферизуется.</summary>
    /// <exception cref="TransportException">Сбой на уровне транспорта (сеть, таймаут, TLS, некорректный ответ).</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён токеном <paramref name="cancellationToken"/>.</exception>
    Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Вид сбоя на уровне транспорта — не HTTP-статус, а невозможность получить ответ (ТЗ §9.5: «таймаут, временный
/// сетевой сбой, обрыв до получения данных», «ошибка TLS», «некорректный ответ»).
/// </summary>
public enum TransportFailure
{
    /// <summary>Истёк таймаут запроса.</summary>
    TimedOut = 0,

    /// <summary>Соединение не установлено или оборвалось до конца ответа: DNS, отказ, сброс, обрыв потока.</summary>
    ConnectionFailed = 1,

    /// <summary>Ошибка TLS: сертификат не прошёл проверку, защищённое соединение не установлено.</summary>
    TlsFailed = 2,

    /// <summary>Сервер или прокси ответили не по протоколу HTTP (или отказали в туннеле).</summary>
    InvalidResponse = 3,
}

/// <summary>
/// Сбой на уровне транспорта (задача 4, этап 2). Сообщение безопасно: адрес — без userinfo, query и fragment,
/// без заголовков; исходное исключение доступно через <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class TransportException : Exception
{
    /// <summary>Создаёт ошибку транспорта.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Неизвестный вид сбоя.</exception>
    public TransportException(string message, TransportFailure failure, Exception? innerException = null)
        : base(message, innerException)
    {
        if (!Enum.IsDefined(failure))
        {
            throw new ArgumentOutOfRangeException(nameof(failure), failure, "Неизвестный вид сбоя транспорта.");
        }

        Failure = failure;
    }

    /// <summary>Вид сбоя.</summary>
    public TransportFailure Failure { get; }
}

/// <summary>
/// Адрес для диагностики (ТЗ §4.4: URL с секретами не попадает в сообщения ошибок и логи): схема, хост, порт
/// и путь; userinfo, query и fragment отбрасываются.
/// </summary>
internal static class SafeUrl
{
    /// <summary>Схема, хост, порт и путь адреса — без userinfo, query и fragment.</summary>
    public static string Of(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            // Относительный адрес не имеет authority, но может нести query — он отбрасывается.
            var cut = uri.OriginalString.AsSpan();
            var query = cut.IndexOfAny('?', '#');
            return query < 0 ? uri.OriginalString : uri.OriginalString[..query];
        }

        var path = uri.GetComponents(UriComponents.Path | UriComponents.KeepDelimiter, UriFormat.UriEscaped);
        return uri.Scheme + "://" + uri.Authority + path;
    }
}

/// <summary>Адреса, по которым транспорт и исполнитель запроса согласны ходить: абсолютные http(s) без учётных данных.</summary>
internal static class HttpAddress
{
    /// <summary>Абсолютный http- или https-адрес.</summary>
    public static bool IsHttp(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>Абсолютный http(s)-адрес без userinfo: userinfo — секрет в URL (ТЗ §4.4).</summary>
    public static bool IsUsable(Uri uri) => IsHttp(uri) && string.IsNullOrEmpty(uri.UserInfo);
}

/// <summary>Заголовки запроса: имена в нижнем регистре, без повторов, значения без переводов строки.</summary>
internal static class HeaderPairs
{
    /// <summary>
    /// Копирует заголовки с именами в нижнем регистре. Отвергает пустое имя, повтор имени и значение с переводом
    /// строки; значение в сообщение не попадает — это может быть секрет.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Normalize(
        IEnumerable<KeyValuePair<string, string>> headers,
        string? argumentName)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var list = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Имя заголовка должно быть непустой строкой.", argumentName);
            }

            var key = name.ToLower(CultureInfo.InvariantCulture);
            if (value is null || value.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                throw new ArgumentException($"Недопустимое значение заголовка «{key}».", argumentName);
            }

            if (!seen.Add(key))
            {
                throw new ArgumentException($"Заголовок «{key}» указан более одного раза.", argumentName);
            }

            list.Add(new(key, value));
        }

        return list.AsReadOnly();
    }

    /// <summary>Все заголовки, кроме заголовка с таким именем (без учёта регистра).</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Without(
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string name)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(name);
        return [.. headers.Where(pair => !string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))];
    }
}
