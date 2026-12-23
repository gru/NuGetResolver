using System.Text;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Транспорт с запрограммированными ответами по адресу (задача 4, этап 2): сценарий — очередь ответов на
/// «метод адрес»; последний ответ очереди повторяется. Всё, чему сценарий не задан, получает ответ
/// <paramref name="fallback"/> (по умолчанию — 404). Каждый запрос попадает в журнал с заголовками.
/// </summary>
/// <remarks>
/// Ни сети, ни ожиданий: ответы создаются на месте, потоки — <see cref="TrackingStream"/>, сбои —
/// <see cref="TransportException"/> с нужным видом. Потокобезопасен: Collector задачи 4 собирает параллельно.
/// </remarks>
internal sealed class FakeTransport(Func<HttpRequest, HttpResponse>? fallback = null) : ITransport
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Queue<Func<HttpResponse>>> _scenarios = new(StringComparer.Ordinal);
    private readonly List<HttpRequest> _requests = [];
    private readonly List<TrackingStream> _streams = [];

    /// <summary>Задаёт очередь ответов на запросы «метод адрес», заменяя прежнюю; последний ответ повторяется.</summary>
    public void On(string method, string url, params Func<HttpResponse>[] steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        lock (_sync)
        {
            _scenarios[Key(method, url)] = new Queue<Func<HttpResponse>>(steps);
        }
    }

    /// <summary>То же для GET.</summary>
    public void OnGet(string url, params Func<HttpResponse>[] steps) => On("GET", url, steps);

    /// <summary>Журнал запросов в порядке отправки — с заголовками.</summary>
    public IReadOnlyList<HttpRequest> Requests
    {
        get
        {
            lock (_sync)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Все потоки, выданные ответами: сколько из них прочитано и освобождены ли они.</summary>
    public IReadOnlyList<TrackingStream> Streams
    {
        get
        {
            lock (_sync)
            {
                return [.. _streams];
            }
        }
    }

    /// <summary>Запросы по адресу в порядке отправки.</summary>
    public IReadOnlyList<HttpRequest> RequestsTo(string url) =>
        [.. Requests.Where(request => request.Uri == new Uri(url, UriKind.Absolute))];

    /// <summary>Значение заголовка Authorization последнего запроса к адресу или <see langword="null"/>.</summary>
    public string? AuthorizationTo(string url) => RequestsTo(url).LastOrDefault()?.Header(RequestAuthenticator.AuthorizationHeader);

    /// <summary>Число запросов данным методом.</summary>
    public int Count(HttpMethod method) => Requests.Count(request => request.Method == method);

    /// <summary>
    /// Журнал текстом для утверждений о секретах: метод, адрес и все заголовки со значениями.
    /// </summary>
    public string Dump() => string.Join(
        "\n",
        Requests.Select(request => request.Uri.AbsoluteUri + " | " + string.Join(
            "; ",
            request.Headers.Select(pair => pair.Key + "=" + pair.Value))));

    /// <inheritdoc />
    public Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        Func<HttpResponse> step;
        lock (_sync)
        {
            _requests.Add(request);
            if (_scenarios.TryGetValue(Key(request.Method.Method, request.Uri.AbsoluteUri), out var queue) && queue.Count > 0)
            {
                step = queue.Dequeue();
                if (queue.Count == 0)
                {
                    queue.Enqueue(step);
                }
            }
            else
            {
                step = fallback is { } respond
                    ? () => respond(request)
                    : FakeResponse.Status(StatusNotFound);
            }
        }

        var response = step();
        if (response.Content is TrackingStream tracking)
        {
            lock (_sync)
            {
                _streams.Add(tracking);
            }
        }

        return Task.FromResult(response);
    }

    private const int StatusNotFound = 404;

    private static string Key(string method, string url) => method + " " + url;
}

/// <summary>Фабрики ответов <see cref="FakeTransport"/>: каждый вызов создаёт новый ответ с новым потоком.</summary>
internal static class FakeResponse
{
    /// <summary>Байты, с которых начинается файл <c>.nupkg</c> (zip): сигнатура локального заголовка.</summary>
    public static readonly byte[] ZipSignature = [(byte)'P', (byte)'K', 0x03, 0x04];

    /// <summary>Ответ без тела с заголовками.</summary>
    public static Func<HttpResponse> Status(int status, params (string Name, string Value)[] headers) =>
        () => new HttpResponse(status, LowerCase(headers), new MemoryStream([]));

    /// <summary>Текстовый ответ.</summary>
    public static Func<HttpResponse> Text(int status, string text, params (string Name, string Value)[] headers) =>
        Bytes(status, Encoding.UTF8.GetBytes(text), headers);

    /// <summary>JSON-ответ.</summary>
    public static Func<HttpResponse> Json(int status, string json) => Text(status, json, ("content-type", "application/json"));

    /// <summary>Redirect с заголовком Location.</summary>
    public static Func<HttpResponse> Redirect(int status, string location) => Status(status, ("location", location));

    /// <summary>Двоичный ответ.</summary>
    public static Func<HttpResponse> Bytes(int status, byte[] bytes, params (string Name, string Value)[] headers) =>
        () => new HttpResponse(status, LowerCase(headers), new TrackingStream(bytes));

    /// <summary>Начало пакета: сигнатура zip и <paramref name="size"/> байт заполнителя.</summary>
    public static Func<HttpResponse> Package(int status, int size = 32 * 1024)
    {
        var bytes = new byte[size];
        ZipSignature.CopyTo(bytes, 0);
        return Bytes(status, bytes, ("content-type", "application/octet-stream"));
    }

    /// <summary>Страница логина с HTTP 200: тело — HTML.</summary>
    public static Func<HttpResponse> Html(int status = 200) =>
        Text(status, "<html><body><form action=\"/login\">Sign in</form></body></html>", ("content-type", "text/html"));

    /// <summary>Сбой транспорта (таймаут, обрыв, TLS) вместо ответа.</summary>
    public static Func<HttpResponse> Throws(TransportFailure failure) =>
        () => throw new TransportException($"сбой транспорта: {failure}", failure);

    /// <summary>Ответ с заголовками, но поток обрывается, отдав не более <paramref name="bytesBeforeBreak"/> байт
    /// пакета (0 — обрыв сразу после заголовков, до данных).</summary>
    public static Func<HttpResponse> Broken(int status, int bytesBeforeBreak)
    {
        var bytes = new byte[8192];
        ZipSignature.CopyTo(bytes, 0);
        return () => new HttpResponse(
            status,
            LowerCase([("content-type", "application/octet-stream")]),
            new TrackingStream(bytes, bytesBeforeBreak, new TransportException("соединение оборвалось", TransportFailure.ConnectionFailed)));
    }

    private static IReadOnlyDictionary<string, string> LowerCase((string Name, string Value)[] headers) =>
        headers.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Поток ответа, который помнит, сколько из него прочитано и освобождён ли он; после
/// <paramref name="bytesBeforeBreak"/> байт бросает <paramref name="breakWith"/> (обрыв соединения).
/// </summary>
internal sealed class TrackingStream(byte[] data, int bytesBeforeBreak = int.MaxValue, Exception? breakWith = null) : Stream
{
    /// <summary>Всего прочитано байт.</summary>
    public int TotalRead { get; private set; }

    /// <summary>Наибольший запрошенный размер чтения.</summary>
    public int MaxRequested { get; private set; }

    /// <summary>Число вызовов чтения.</summary>
    public int ReadCalls { get; private set; }

    /// <summary>Был ли брошен обрыв.</summary>
    public bool Broken { get; private set; }

    /// <summary>Освобождён ли поток.</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc />
    public override bool CanRead => !Disposed;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        MaxRequested = Math.Max(MaxRequested, buffer.Length);
        ReadCalls++;
        if (TotalRead >= bytesBeforeBreak && breakWith is { } failure)
        {
            Broken = true;
            throw failure;
        }

        var count = Math.Min(Math.Min(buffer.Length, data.Length - TotalRead), bytesBeforeBreak - TotalRead);
        data.AsSpan(TotalRead, count).CopyTo(buffer);
        TotalRead += count;
        return count;
    }

    /// <inheritdoc />
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer.AsSpan(offset, count)));

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        base.Dispose(disposing);
    }
}

/// <summary>Управляемые часы: «сейчас» задаёт тест.</summary>
internal sealed class FakeClock(DateTimeOffset now)
{
    /// <summary>Текущее время.</summary>
    public DateTimeOffset Now { get; set; } = now;

    /// <summary>Читает часы как <see cref="Func{DateTimeOffset}"/>.</summary>
    public DateTimeOffset Read() => Now;
}

/// <summary>
/// Управляемое ожидание вместо настоящего: запоминает задержки и сразу завершается; в режиме
/// <see cref="BlockUntilCancelled"/> ждёт только отмены токена — так проверяется отмена во время задержки (T39).
/// </summary>
internal sealed class FakeDelay
{
    private readonly object _sync = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _blockUntilCancelled;

    /// <summary>Задержки, которые политика запросила, в порядке запроса.</summary>
    public IReadOnlyList<TimeSpan> Delays
    {
        get
        {
            lock (_sync)
            {
                return [.. _delays];
            }
        }
    }

    /// <summary>Завершается, когда политика впервые запросила ожидание — момент, с которого тест может отменять токен.</summary>
    public Task Entered => _entered.Task;

    /// <summary>Ждать отмены токена вместо немедленного завершения.</summary>
    public bool BlockUntilCancelled
    {
        get
        {
            lock (_sync)
            {
                return _blockUntilCancelled;
            }
        }

        set
        {
            lock (_sync)
            {
                _blockUntilCancelled = value;
            }
        }
    }

    /// <summary>Ожидание, которое подставляется в <see cref="RetryPolicy"/>.</summary>
    public Task Wait(TimeSpan delay, CancellationToken cancellationToken)
    {
        Task completion;
        lock (_sync)
        {
            _delays.Add(delay);
            // Никакого таймера и никакого реального ожидания: либо сразу завершено, либо только по отмене.
            completion = _blockUntilCancelled ? Task.Delay(Timeout.Infinite, cancellationToken) : Task.CompletedTask;
            _entered.TrySetResult();
        }

        return completion;
    }
}

/// <summary>
/// Общие данные тестов этапа 2: адреса feeds, маячки credentials, управляемые политики и компоненты, проверка
/// «ни одного секрета в выводах».
/// </summary>
internal static class CollectorTest
{
    /// <summary>Маячок имени пользователя: ищется во всех выводах.</summary>
    public const string CanaryUser = "CANARY_USER";

    /// <summary>Маячок пароля: ищется во всех выводах.</summary>
    public const string CanaryPassword = "CANARY_PASSWORD";

    /// <summary>Закрытый feed A.</summary>
    public static readonly Uri FeedA = new("https://feed-a.example/v3/index.json");

    /// <summary>Закрытый feed B.</summary>
    public static readonly Uri FeedB = new("https://feed-b.example/v3/index.json");

    /// <summary>Публичный feed.</summary>
    public static readonly Uri PublicFeed = new("https://api.nuget.org/v3/index.json");

    /// <summary>Чужой хост: адрес redirect.</summary>
    public static readonly Uri Foreign = new("https://foreign.example/download/a.nupkg");

    /// <summary>Время проверки в тестах.</summary>
    public static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Контекст доступа закрытого feed.</summary>
    public static readonly AccessContext Alice = AccessContext.Create("user:alice");

    /// <summary>Значение заголовка Authorization, построенное из маячков.</summary>
    public static string BasicToken => Convert.ToBase64String(Encoding.UTF8.GetBytes(CanaryUser + ":" + CanaryPassword));

    /// <summary>Общая пара учётных данных из маячков.</summary>
    public static Credentials Credentials() => new(CanaryUser, CanaryPassword);

    /// <summary>Политика повторов на управляемых часах, управляемом генераторе и управляемом ожидании.</summary>
    public static RetryPolicy Policy(
        FakeClock? clock = null,
        double? random = null,
        FakeDelay? delay = null,
        int maxAttempts = 3,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        TimeSpan? maxRetryAfter = null) =>
        new(
            maxAttempts,
            initialDelay ?? default,
            maxDelay ?? default,
            maxRetryAfter ?? default,
            clock is null ? null : clock.Read,
            random is { } sample ? (Func<double>)(() => sample) : null,
            (delay ?? new FakeDelay()).Wait);

    /// <summary>Аутентификатор с заданными источниками; помечает аутентифицированными feed A и/или B.</summary>
    public static RequestAuthenticator Authenticator(Credentials? credentials = null, bool feedA = false, bool feedB = false, bool publicFeed = false)
    {
        List<Uri> authenticated = [];
        if (feedA)
        {
            authenticated.Add(FeedA);
        }

        if (feedB)
        {
            authenticated.Add(FeedB);
        }

        if (publicFeed)
        {
            authenticated.Add(PublicFeed);
        }

        return new RequestAuthenticator(credentials, [FeedA, FeedB, PublicFeed], authenticated);
    }

    /// <summary>Пробный GET над транспортом с управляемыми зависимостями.</summary>
    public static ContentProber Prober(FakeTransport transport, RequestAuthenticator? authenticator = null, RetryPolicy? policy = null, FakeClock? clock = null) =>
        new(transport, authenticator ?? Authenticator(), policy ?? Policy(clock: clock), clock is null ? null : clock.Read);

    /// <summary>V3-клиент над транспортом с управляемыми зависимостями.</summary>
    public static NuGetV3Client Client(FakeTransport transport, RequestAuthenticator? authenticator = null, RetryPolicy? policy = null, FakeClock? clock = null) =>
        new(transport, authenticator ?? Authenticator(), policy ?? Policy(clock: clock), clock is null ? null : clock.Read);

    /// <summary>
    /// Ни один из текстов не содержит секретов: ни маячков, ни их Base64-формы (значение заголовка
    /// <c>Authorization</c> без схемы).
    /// </summary>
    public static void AssertNoSecrets(params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (text is null)
            {
                continue;
            }

            Assert.DoesNotContain(CanaryUser, text, StringComparison.Ordinal);
            Assert.DoesNotContain(CanaryPassword, text, StringComparison.Ordinal);
            Assert.DoesNotContain(BasicToken, text, StringComparison.Ordinal);
        }
    }
}
