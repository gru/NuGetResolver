using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using NuGetResolver.Collector;
using NuGetResolver.Tests.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Транспорт над <see cref="HttpClient"/> (задача 4, этап 2) на подставном обработчике — без сети и без реальных
/// ожиданий: заголовки ответа в нижнем регистре, тело не читается и не буферизируется, сбои приведены к
/// <see cref="TransportException"/>, отмена — <see cref="OperationCanceledException"/>, redirect выключен,
/// проверка сертификатов не отключается. Структурная проверка: в сеть ходит только транспорт.
/// </summary>
public sealed class HttpClientTransportTests
{
    private const string Package = "https://feed.example/download/a/1.0.0/a.1.0.0.nupkg";

    private static readonly Uri PackageUri = new(Package);

    private static HttpResponseMessage Respond(byte[] body, Stream? stream = null, params (string Name, string Value)[] responseHeaders)
    {
        var content = new StreamContent(stream ?? new MemoryStream(body));
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        foreach (var (name, value) in responseHeaders)
        {
            if (!response.Headers.TryAddWithoutValidation(name, value))
            {
                content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return response;
    }

    private static HttpRequest Get(Uri? uri = null, IReadOnlyList<KeyValuePair<string, string>>? headers = null) =>
        new(uri ?? PackageUri, HttpMethod.Get, headers ?? []);

    // ---- Ответ и тело ----

    [Fact]
    public async Task Response_headers_are_lower_cased_and_searchable_case_insensitively()
    {
        using var handler = new FakeHandler((_, _) =>
        {
            var response = Respond([], responseHeaders: [("Retry-After", "5"), ("Location", "/x")]);
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            response.Content.Headers.TryAddWithoutValidation("Content-Length", "0");
            return Task.FromResult(response);
        });
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var response = await transport.SendAsync(Get(), CancellationToken.None);

        Assert.Equal(["content-length", "content-type", "location", "retry-after"], response.Headers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("5", response.Header("RETRY-AFTER"));
        Assert.Equal("application/json", response.Header("Content-Type"));
        Assert.Equal(200, response.StatusCode);
    }

    [Fact]
    public async Task The_body_is_returned_unread_and_unbuffered_and_belongs_to_the_caller()
    {
        var stream = new TrackingStream(new byte[1024 * 1024]);
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([], stream)));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var response = await transport.SendAsync(Get(), CancellationToken.None);

        Assert.Equal(0, stream.ReadCalls);
        var buffer = new byte[4];
        Assert.Equal(4, await response.Content.ReadAsync(buffer, CancellationToken.None));
        Assert.Equal(4, stream.TotalRead);
        Assert.False(stream.Disposed);

        await response.Content.DisposeAsync();

        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task Request_headers_are_forwarded_as_given()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([])));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        await transport.SendAsync(
            Get(headers: [new("range", "bytes=0-16383"), new("authorization", "Basic " + CollectorTest.BasicToken)]),
            CancellationToken.None);

        Assert.Equal("bytes=0-16383", handler.Request!.Headers.GetValues("Range").Single());
        Assert.Equal("Basic " + CollectorTest.BasicToken, handler.Request.Headers.GetValues("Authorization").Single());
        Assert.Equal(PackageUri, handler.Request.RequestUri);
        Assert.Equal(HttpMethod.Get, handler.Request.Method);
    }

    [Fact]
    public async Task Response_ToString_names_the_headers_but_never_their_values()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([], responseHeaders: [("Set-Cookie", "COOKIE-SECRET"), ("WWW-Authenticate", "TOKEN-SECRET")])));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var response = await transport.SendAsync(Get(), CancellationToken.None);

        Assert.Contains("200", response.ToString(), StringComparison.Ordinal);
        Assert.Contains("www-authenticate", response.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", response.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Request_ToString_drops_userinfo_and_query_and_names_the_headers_but_never_their_values()
    {
        var request = Get(
            new Uri($"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed.example:8443/pkg/a.nupkg?sig=QUERY-SECRET"),
            [new("Authorization", "HEADER-SECRET")]);

        var text = request.ToString();

        Assert.Equal("GET https://feed.example:8443/pkg/a.nupkg [authorization]", text);
        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(text);
    }

    // ---- Сбои транспорта ----

    [Fact]
    public async Task T23_A_TLS_failure_is_TransportException_TlsFailed_with_safe_text()
    {
        using var handler = new FakeHandler((_, _) => throw new HttpRequestException(
            "The SSL connection could not be established, see inner exception.",
            new AuthenticationException("RemoteCertificateNameMismatch, RemoteCertificateChainErrors")));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var exception = await Assert.ThrowsAsync<TransportException>(
            () => transport.SendAsync(Get(new Uri(Package + "?sig=QUERY-SECRET")), CancellationToken.None));

        Assert.Equal(TransportFailure.TlsFailed, exception.Failure);
        Assert.Contains("TLS", exception.Message, StringComparison.Ordinal);
        Assert.Contains("feed.example/download/a/1.0.0/a.1.0.0.nupkg", exception.Message, StringComparison.Ordinal);
        Assert.Contains("RemoteCertificateNameMismatch", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("QUERY-SECRET", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task T23_A_secure_connection_error_code_is_recognized_as_a_TLS_failure()
    {
        // HttpClient помечает сбой handshake кодом SecureConnectionError — он и распознаётся как TLS.
        var inner = new HttpRequestException("The SSL connection could not be established, see inner exception.", new IOException());
        typeof(HttpRequestException)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(field => field.FieldType == typeof(HttpRequestError))
            .SetValue(inner, HttpRequestError.SecureConnectionError);
        using var handler = new FakeHandler((_, _) => throw inner);
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var exception = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Get(), CancellationToken.None));

        Assert.Equal(TransportFailure.TlsFailed, exception.Failure);
    }

    [Fact]
    public async Task A_timeout_reported_by_HttpClient_is_TransportException_TimedOut()
    {
        using var handler = new FakeHandler((_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout elapsing."));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var exception = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Get(), CancellationToken.None));

        Assert.Equal(TransportFailure.TimedOut, exception.Failure);
    }

    [Theory]
    [InlineData(SocketError.HostNotFound)]
    [InlineData(SocketError.ConnectionRefused)]
    [InlineData(SocketError.ConnectionReset)]
    public async Task A_connection_failure_is_TransportException_ConnectionFailed(SocketError error)
    {
        using var handler = new FakeHandler((_, _) => throw new HttpRequestException("Unable to connect to the remote server", new SocketException((int)error)));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var exception = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Get(), CancellationToken.None));

        Assert.Equal(TransportFailure.ConnectionFailed, exception.Failure);
        Assert.Contains(Package, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpRequestError.InvalidResponse)]
    [InlineData(HttpRequestError.HttpProtocolError)]
    [InlineData(HttpRequestError.ProxyTunnelError)]
    public async Task A_malformed_Http_response_or_a_proxy_refusal_is_TransportException_InvalidResponse(HttpRequestError error)
    {
        using var handler = new FakeHandler((_, _) => throw new HttpIOException(error, "bad response"));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var exception = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Get(), CancellationToken.None));

        Assert.Equal(TransportFailure.InvalidResponse, exception.Failure);
    }

    [Fact]
    public async Task A_prematurely_ended_response_is_TransportException_ConnectionFailed()
    {
        using var handler = new FakeHandler((_, _) => throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely."));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var exception = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Get(), CancellationToken.None));

        Assert.Equal(TransportFailure.ConnectionFailed, exception.Failure);
    }

    [Fact]
    public async Task T33_A_body_broken_while_reading_is_TransportException_ConnectionFailed()
    {
        var stream = new BreakingStream(new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely."));
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([], stream)));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var response = await transport.SendAsync(Get(), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<TransportException>(() => response.Content.ReadAsync(new byte[16], CancellationToken.None).AsTask());
        Assert.Equal(TransportFailure.ConnectionFailed, exception.Failure);
    }

    [Fact]
    public async Task T34_Malformed_framing_of_the_body_is_TransportException_InvalidResponse_not_a_transient_break()
    {
        var stream = new BreakingStream(new HttpIOException(HttpRequestError.HttpProtocolError, "HEADERS_INVALID"));
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([], stream)));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);

        var response = await transport.SendAsync(Get(), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<TransportException>(() => response.Content.ReadAsync(new byte[16], CancellationToken.None).AsTask());
        Assert.Equal(TransportFailure.InvalidResponse, exception.Failure);
    }

    [Fact]
    public async Task T39_Cancellation_by_the_caller_token_is_OperationCanceledException_with_that_token()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new FakeHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return null!;
        });
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);
        var sending = transport.SendAsync(Get(), cancellation.Token);

        await handler.Entered;
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task T39_Cancellation_while_reading_the_body_is_OperationCanceledException()
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new BlockingStream(cancellation.Token);
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([], stream)));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);
        var response = await transport.SendAsync(Get(), cancellation.Token);
        var reading = response.Content.ReadAsync(new byte[16], CancellationToken.None).AsTask();
        await stream.Entered;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    // ---- Аргументы ----

    [Fact]
    public async Task A_uri_with_userinfo_is_rejected_without_the_secret_in_the_message()
    {
        using var transport = new HttpClientTransport(TimeSpan.FromSeconds(10));
        var uri = new Uri($"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed.example/a.nupkg");

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(Get(uri), CancellationToken.None));

        CollectorTest.AssertNoSecrets(exception.ToString());
    }

    [Theory]
    [InlineData("ftp://feed.example/a.nupkg")]
    [InlineData("/relative/a.nupkg")]
    public async Task A_non_http_uri_is_rejected(string url)
    {
        using var transport = new HttpClientTransport(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<ArgumentException>(
            () => transport.SendAsync(Get(new Uri(url, UriKind.RelativeOrAbsolute)), CancellationToken.None));
    }

    [Fact]
    public async Task A_null_request_is_rejected()
    {
        using var transport = new HttpClientTransport(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<ArgumentNullException>(() => transport.SendAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task An_invalid_header_name_is_rejected_without_its_value_in_the_message()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([])));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);
        var request = Get(headers: [new("Range", "bytes=0-16383"), new("bad name", "HEADER-SECRET")]);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => transport.SendAsync(request, CancellationToken.None));

        Assert.Contains("bad name", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_canceled_token_cancels_before_any_request()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Respond([])));
        using var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false);
        using var cancellation = Cancelled();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(Get(), cancellation.Token));

        Assert.Equal(0, handler.Calls);
    }

    // ---- Таймаут ----

    [Fact]
    public void The_default_request_timeout_is_thirty_seconds()
    {
        using var transport = new HttpClientTransport();

        Assert.Equal(TimeSpan.FromSeconds(30), transport.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), Client(transport).Timeout);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(1)]
    public void The_request_timeout_is_configurable_and_reaches_HttpClient(int seconds)
    {
        using var transport = new HttpClientTransport(TimeSpan.FromSeconds(seconds));

        Assert.Equal(TimeSpan.FromSeconds(seconds), transport.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(seconds), Client(transport).Timeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_non_positive_timeout_is_rejected(int seconds)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new HttpClientTransport(TimeSpan.FromSeconds(seconds)));

    // ---- Структура: redirect выключен, сертификаты не отключаются, в сеть ходит только транспорт ----

    [Fact]
    public void The_production_transport_does_not_redirect_and_keeps_the_system_certificate_validation()
    {
        using var transport = new HttpClientTransport();
        var handler = Assert.IsType<SocketsHttpHandler>(
            typeof(HttpClientTransport).GetField("_handler", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(transport));

        Assert.False(handler.AllowAutoRedirect);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Null(handler.SslOptions.LocalCertificateSelectionCallback);
        Assert.Equal(DecompressionMethods.All, handler.AutomaticDecompression);
    }

    [Fact]
    public void Collector_never_touches_certificate_validation()
    {
        var references = IlMemberReferences.OfNamespace(typeof(HttpClientTransport).Assembly, "NuGetResolver.Collector");

        Assert.NotEmpty(references);
        Assert.DoesNotContain(references, static reference => reference.Contains("CertificateValidationCallback", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.Contains("DangerousAcceptAnyServerCertificateValidator", StringComparison.Ordinal));
        Assert.DoesNotContain(references, static reference => reference.Contains("ServerCertificateCustomValidationCallback", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_transport_itself_references_HttpClient_everything_else_goes_through_ITransport()
    {
        var assembly = typeof(HttpClientTransport).Assembly;
        var transportReferences =
            IlMemberReferences.OfType(assembly, "NuGetResolver.Collector.HttpClientTransport")
            .Concat(IlMemberReferences.OfType(assembly, "NuGetResolver.Collector.TransportStream"))
            .Concat(IlMemberReferences.OfType(assembly, "NuGetResolver.Collector.TransportErrors"))
            .ToHashSet(StringComparer.Ordinal);
        var others = IlMemberReferences.OfNamespace(assembly, "NuGetResolver.Collector")
            .Where(reference => !transportReferences.Contains(reference))
            .ToArray();

        Assert.Contains("System.Net.Http.HttpClient::.ctor", transportReferences);
        Assert.Contains("NuGetResolver.Collector.ITransport::SendAsync", others);
        Assert.DoesNotContain(
            others,
            static reference => reference.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal)
                || reference.StartsWith("System.Net.Http.SocketsHttpHandler", StringComparison.Ordinal)
                || reference.StartsWith("System.Net.Http.HttpRequestMessage", StringComparison.Ordinal)
                || reference.StartsWith("System.Net.Http.HttpResponseMessage", StringComparison.Ordinal)
                || reference.StartsWith("System.Net.WebRequest", StringComparison.Ordinal)
                || reference.StartsWith("System.Net.WebClient", StringComparison.Ordinal));
    }

    [Fact]
    public void Disposing_the_transport_releases_the_client_and_an_owned_handler()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Respond([])));

        new HttpClientTransport(handler, TimeSpan.FromSeconds(10)).Dispose();

        Assert.True(handler.Disposed);
    }

    [Fact]
    public void Disposing_the_transport_leaves_a_borrowed_handler_alive()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Respond([])));

        new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false).Dispose();

        Assert.False(handler.Disposed);
    }

    private static CancellationTokenSource Cancelled()
    {
        var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        return cancellation;
    }

    private static HttpClient Client(HttpClientTransport transport) =>
        (HttpClient)typeof(HttpClientTransport).GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(transport)!;

    /// <summary>Поток, который бросает исключение при первом чтении.</summary>
    private sealed class BreakingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;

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

        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            throw failure;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Поток, который ждёт отмены токена при чтении — как повисшее соединение.</summary>
    private sealed class BlockingStream(CancellationToken cancellationToken) : Stream
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public override bool CanRead => true;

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

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Подставной обработчик HTTP: отвечает или бросает как настоящий, запоминает последний запрос.</summary>
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpRequestMessage? Request { get; private set; }

        public int Calls { get; private set; }

        public bool Disposed { get; private set; }

        public Task Entered => _entered.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Calls++;
            _entered.TrySetResult();
            return await send(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
