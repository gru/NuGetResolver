using NuGetResolver.Collector;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Пробный GET содержимого пакета (ТЗ §9.4–9.6; задача 4, этап 2): T27, T28, T29, T31, T32, T33, T34, T39. Доказательство
/// каждого сценария — результат <see cref="DownloadAvailability"/>, журнал запросов транспорта и управляемые задержки.
/// </summary>
public sealed class ContentProberTests
{
    /// <summary>Адрес содержимого версии 1.0.0 пакета A в закрытом feed.</summary>
    public const string Package = "https://feed-a.example/download/a/1.0.0/a.1.0.0.nupkg";

    /// <summary>Адрес содержимого другой версии того же пакета.</summary>
    public const string OtherPackage = "https://feed-a.example/download/a/2.0.0/a.2.0.0.nupkg";

    private static readonly Uri PackageUri = new(Package);

    private static readonly AccessContext Context = CollectorTest.Alice;

    private static FakeClock Clock => new(CollectorTest.Now);

    private static async Task<DownloadAvailability> ProbeAsync(FakeTransport transport, RequestAuthenticator? authenticator = null, RetryPolicy? policy = null)
    {
        var clock = Clock;
        return await CollectorTest.Prober(transport, authenticator, policy, clock).ProbeAsync(PackageUri, Context, CancellationToken.None);
    }

    // ---- T27: 403 на .nupkg — штатная недоступность версии ----

    [Fact]
    public async Task T27_Package_403_is_Unavailable_Forbidden_with_one_attempt_and_no_retries()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(403));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T27_Package_403_does_not_stop_the_collection_of_other_versions()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(403));
        transport.OnGet(OtherPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, policy: CollectorTest.Policy(clock: Clock), clock: Clock);

        var forbidden = await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);
        var available = await prober.ProbeAsync(new Uri(OtherPackage), Context, CancellationToken.None);

        Assert.True(forbidden.IsUnavailable);
        Assert.True(available.IsConfirmed);
    }

    [Fact]
    public async Task T27_Package_403_is_not_an_authentication_failure_of_the_whole_source()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(403));

        var availability = await ProbeAsync(transport);

        Assert.Equal(AvailabilityStatus.Unavailable, availability.Status);
        Assert.NotEqual(AvailabilityReason.AuthenticationFailed, availability.Reason);
        Assert.NotEqual(AvailabilityReason.SourceAccessDenied, availability.Reason);
    }

    // ---- T28: package-level 404/410 ----

    [Theory]
    [InlineData(404, AvailabilityReason.NotFound)]
    [InlineData(410, AvailabilityReason.Gone)]
    public async Task T28_Package_404_or_410_is_Unavailable_without_retries(int status, AvailabilityReason reason)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(status));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unavailable(reason, 1, status, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T28_Missing_transitive_version_does_not_affect_the_root_version_of_the_same_feed()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(404));
        transport.OnGet(OtherPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, policy: CollectorTest.Policy(clock: Clock), clock: Clock);

        var transitive = await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);
        var root = await prober.ProbeAsync(new Uri(OtherPackage), Context, CancellationToken.None);

        Assert.Equal(AvailabilityReason.NotFound, transitive.Reason);
        Assert.True(root.IsConfirmed);
    }

    // ---- T29: 401 ----

    [Fact]
    public async Task T29_401_without_credentials_is_AuthenticationFailed_after_one_request()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(401));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.AuthenticationFailed, 1, 401, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T29_401_is_never_a_missing_version()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(401));

        var availability = await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials()));

        Assert.Equal(AvailabilityStatus.Unknown, availability.Status);
        Assert.False(availability.IsUnavailable);
    }

    [Fact]
    public async Task T29_401_with_credentials_is_retried_once_with_the_Basic_header()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(401), FakeResponse.Package(206));

        var availability = await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials()));

        Assert.Equal(DownloadAvailability.Available(2, 206, CollectorTest.Now, Context), availability);
        Assert.Equal(
            new[]
            {
                ContentProber.ProbeHeaders,
                Authenticated(ContentProber.ProbeHeaders),
            },
            transport.Requests.Select(request => request.Headers).ToArray());
    }

    [Fact]
    public async Task T29_Repeated_401_is_AuthenticationFailed_without_further_attempts()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(401));

        var availability = await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials()));

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.AuthenticationFailed, 2, 401, CollectorTest.Now, Context), availability);
        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal("Basic " + CollectorTest.BasicToken, transport.Requests[1].Header(RequestAuthenticator.AuthorizationHeader));
    }

    // ---- T31: Range → 206 или 200 полным потоком ----

    [Fact]
    public async Task T31_Range_request_with_206_confirms_availability()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Package(206));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(1, 206, CollectorTest.Now, Context), availability);
        Assert.Equal("bytes=0-16383", Assert.Single(transport.Requests).Header("Range"));
        Assert.Equal("identity", transport.Requests[0].Header("Accept-Encoding"));
    }

    [Theory]
    [InlineData(206)]
    [InlineData(200)]
    public async Task T31_Only_a_small_part_of_the_body_is_read_and_the_stream_is_released(int status)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Package(status, size: 4 * 1024 * 1024));

        var availability = await ProbeAsync(transport);

        Assert.True(availability.IsConfirmed);
        var stream = Assert.Single(transport.Streams);
        Assert.InRange(stream.TotalRead, 2, ContentProber.ProbeSize);
        Assert.True(stream.MaxRequested <= ContentProber.ProbeSize);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task T31_Server_answering_200_with_the_full_stream_confirms_with_status_200()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Package(200));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(1, 200, CollectorTest.Now, Context), availability);
    }

    [Fact]
    public async Task T31_The_probe_never_sends_HEAD()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Package(206));

        await ProbeAsync(transport);

        Assert.Equal(0, transport.Count(HttpMethod.Head));
        Assert.All(transport.Requests, static request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    // ---- T32: Range отклонён; HEAD успешен, GET запрещён ----

    [Theory]
    [InlineData(416)]
    [InlineData(405)]
    public async Task T32_Rejected_Range_falls_back_to_one_plain_get_without_range(int rejection)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(rejection), FakeResponse.Package(206));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(2, 206, CollectorTest.Now, Context), availability);
        Assert.Equal([true, false], transport.Requests.Select(request => request.HasHeader("Range")).ToArray());
    }

    [Theory]
    [InlineData(416)]
    [InlineData(405)]
    public async Task T32_Second_rejection_of_the_plain_get_is_a_protocol_error(int rejection)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(rejection));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 2, rejection, CollectorTest.Now, Context), availability);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task T32_Transient_error_after_the_plain_get_fallback_is_retried_without_range()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(416), FakeResponse.Status(503), FakeResponse.Package(200));

        var availability = await ProbeAsync(transport);

        Assert.True(availability.IsConfirmed);
        Assert.Equal(3, transport.Requests.Count);
        Assert.Equal([true, false, false], transport.Requests.Select(request => request.HasHeader("Range")).ToArray());
    }

    [Fact]
    public async Task T32_Successful_HEAD_with_forbidden_GET_does_not_confirm_availability()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(403));
        transport.On("HEAD", Package, FakeResponse.Status(200));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CollectorTest.Now, Context), availability);
        Assert.Equal(0, transport.Count(HttpMethod.Head));
    }

    // ---- T33: 429 с Retry-After, 503, таймаут, обрыв, затем успех ----

    [Fact]
    public async Task T33_429_with_Retry_After_waits_for_the_server_delay_and_then_succeeds()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(429, ("Retry-After", "3")), FakeResponse.Package(206));
        var delay = new FakeDelay();

        var availability = await ProbeAsync(transport, policy: CollectorTest.Policy(clock: Clock, random: 0.0, delay: delay));

        Assert.Equal(DownloadAvailability.Available(2, 206, CollectorTest.Now, Context), availability);
        Assert.Equal([TimeSpan.FromSeconds(3)], delay.Delays);
    }

    [Fact]
    public async Task T33_503_is_retried_with_exponential_backoff_and_then_succeeds()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(503), FakeResponse.Status(503), FakeResponse.Package(206));
        var delay = new FakeDelay();

        var availability = await ProbeAsync(transport, policy: CollectorTest.Policy(clock: Clock, random: 0.0, delay: delay));

        Assert.Equal(DownloadAvailability.Available(3, 206, CollectorTest.Now, Context), availability);
        Assert.Equal([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)], delay.Delays);
    }

    [Fact]
    public async Task T33_Timeout_is_retried_and_then_succeeds()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Throws(TransportFailure.TimedOut), FakeResponse.Package(206));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(2, 206, CollectorTest.Now, Context), availability);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task T33_Broken_stream_after_headers_is_retried_and_then_succeeds()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Broken(200, bytesBeforeBreak: 0), FakeResponse.Package(206));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(2, 206, CollectorTest.Now, Context), availability);
        Assert.True(Assert.Single(transport.Streams, stream => stream.Broken).Disposed);
    }

    [Fact]
    public async Task T33_429_503_timeout_and_break_each_retry_and_then_succeed()
    {
        var transport = new FakeTransport();
        transport.OnGet(
            Package,
            FakeResponse.Status(429, ("Retry-After", "2")),
            FakeResponse.Status(503),
            FakeResponse.Throws(TransportFailure.TimedOut),
            FakeResponse.Broken(200, bytesBeforeBreak: 0),
            FakeResponse.Package(206));
        var delay = new FakeDelay();

        var availability = await ProbeAsync(transport, policy: CollectorTest.Policy(clock: Clock, random: 0.0, delay: delay, maxAttempts: 5));

        Assert.Equal(DownloadAvailability.Available(5, 206, CollectorTest.Now, Context), availability);
        Assert.Equal(
            [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delay.Delays);
    }

    // ---- T34: исчерпание попыток → Unknown/TemporaryFailure ----

    public static TheoryData<int> ExhaustingStatuses()
    {
        var data = new TheoryData<int>();
        foreach (var status in HttpClassifier.TransientStatusCodes)
        {
            data.Add(status);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ExhaustingStatuses))]
    public async Task T34_Transient_status_exhausts_attempts_as_Unknown_TemporaryFailure_never_Unavailable(int status)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(status));
        var delay = new FakeDelay();

        var availability = await ProbeAsync(transport, policy: CollectorTest.Policy(clock: Clock, random: 0.0, delay: delay));

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, status, CollectorTest.Now, Context), availability);
        Assert.False(availability.IsUnavailable);
        Assert.Equal(3, transport.Requests.Count);
        Assert.Equal(2, delay.Delays.Count);
    }

    [Theory]
    [InlineData(TransportFailure.TimedOut)]
    [InlineData(TransportFailure.ConnectionFailed)]
    public async Task T34_Timeout_or_broken_connection_exhausts_attempts_as_Unknown_TemporaryFailure(TransportFailure failure)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Throws(failure));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, null, CollectorTest.Now, Context), availability);
        Assert.False(availability.IsUnavailable);
        Assert.Equal(3, transport.Requests.Count);
    }

    [Fact]
    public async Task T34_Stream_breaks_on_every_attempt_as_Unknown_TemporaryFailure()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Broken(200, bytesBeforeBreak: 0));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, null, CollectorTest.Now, Context), availability);
        Assert.False(availability.IsUnavailable);
    }

    [Fact]
    public async Task T34_Retry_After_above_the_limit_stops_as_TemporaryFailure_without_retrying_early()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(429, ("Retry-After", "120")));
        var delay = new FakeDelay();

        var availability = await ProbeAsync(transport, policy: CollectorTest.Policy(clock: Clock, random: 0.0, delay: delay));

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 1, 429, CollectorTest.Now, Context), availability);
        Assert.Empty(delay.Delays);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T34_A_later_permanent_answer_after_retries_is_reported_as_such()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(503), FakeResponse.Status(403));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 2, 403, CollectorTest.Now, Context), availability);
    }

    // ---- Прочие ответы: ProtocolError ----

    [Theory]
    [InlineData(400)]
    [InlineData(407)]
    [InlineData(501)]
    public async Task Other_client_and_server_errors_are_Unknown_ProtocolError_without_retries(int status)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(status));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, status, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData(TransportFailure.TlsFailed)]
    [InlineData(TransportFailure.InvalidResponse)]
    public async Task T23_Tls_or_protocol_failure_of_the_transport_is_Unknown_ProtocolError_without_retries(TransportFailure failure)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Throws(failure));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, null, CollectorTest.Now, Context), availability);
        Assert.False(availability.IsUnavailable);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T39_Http_200_with_an_html_login_page_is_not_availability()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Html(200));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 200, CollectorTest.Now, Context), availability);
        Assert.False(availability.IsConfirmed);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T39_Http_200_without_body_is_not_availability()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(200));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 200, CollectorTest.Now, Context), availability);
    }

    [Fact]
    public async Task T39_A_single_byte_body_is_not_availability()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Bytes(206, [.. FakeResponse.ZipSignature.Take(1)]));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 206, CollectorTest.Now, Context), availability);
    }

    [Fact]
    public async Task T39_A_body_starting_with_other_bytes_is_not_package_content()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Bytes(206, [0x50, 0x5A, 0x03, 0x04]));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 206, CollectorTest.Now, Context), availability);
    }

    [Fact]
    public async Task A_package_signature_arriving_byte_by_byte_is_confirmed()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, () => new HttpResponse(206, new Dictionary<string, string>(), new ByteByByteStream(FakeResponse.ZipSignature)));

        var availability = await ProbeAsync(transport);

        Assert.True(availability.IsConfirmed);
    }

    // ---- T39: отмена во время задержки ----

    [Fact]
    public async Task T39_Cancellation_during_the_retry_delay_ends_the_wait_and_sends_no_further_requests()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(503), FakeResponse.Package(206));
        var delay = new FakeDelay { BlockUntilCancelled = true };
        using var cancellation = new CancellationTokenSource();
        var prober = CollectorTest.Prober(transport, policy: CollectorTest.Policy(clock: Clock, random: 0.0, delay: delay), clock: Clock);

        var probing = prober.ProbeAsync(PackageUri, Context, cancellation.Token);
        await delay.Entered;
        cancellation.Cancel();

        var completed = await Task.WhenAny(probing, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(probing, completed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probing);
        Assert.Single(transport.Requests);
        Assert.Single(delay.Delays);
    }

    [Fact]
    public async Task Cancellation_before_the_probe_sends_nothing()
    {
        var transport = new FakeTransport();
        using var cancellation = Cancelled();
        var prober = CollectorTest.Prober(transport);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prober.ProbeAsync(PackageUri, Context, cancellation.Token));

        Assert.Empty(transport.Requests);
    }

    // ---- T36–T38: доступность считается отдельно для каждого адреса и не кешируется на уровне HTTP ----

    [Fact]
    public async Task T36_The_same_version_is_Unavailable_in_one_feed_and_Available_in_another()
    {
        const string onFeedB = "https://feed-b.example/download/a/1.0.0/a.1.0.0.nupkg";
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(403));
        transport.OnGet(onFeedB, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, clock: new FakeClock(CollectorTest.Now));

        var onA = await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);
        var onB = await prober.ProbeAsync(new Uri(onFeedB), Context, CancellationToken.None);

        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CollectorTest.Now, Context), onA);
        Assert.Equal(DownloadAvailability.Available(1, 206, CollectorTest.Now, Context), onB);
    }

    [Fact]
    public async Task T36_Availability_of_one_feed_is_not_carried_over_to_another_feed_of_the_same_version()
    {
        const string onFeedB = "https://feed-b.example/download/a/1.0.0/a.1.0.0.nupkg";
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Package(206));
        transport.OnGet(onFeedB, FakeResponse.Throws(TransportFailure.TimedOut));
        var prober = CollectorTest.Prober(transport, clock: new FakeClock(CollectorTest.Now));

        var confirmed = await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);
        var unknown = await prober.ProbeAsync(new Uri(onFeedB), Context, CancellationToken.None);

        Assert.True(confirmed.IsConfirmed);
        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, null, CollectorTest.Now, Context), unknown);
        Assert.False(unknown.IsConfirmed);
    }

    [Fact]
    public async Task T37_Probing_again_reflects_the_changed_availability_of_the_feed()
    {
        // Сам пробный GET ничего не кеширует: повторная проверка всегда спрашивает feed, актуальность записей — дело кеша.
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, clock: new FakeClock(CollectorTest.Now));

        var before = await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);
        transport.OnGet(Package, FakeResponse.Status(410));
        var after = await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);

        Assert.True(before.IsConfirmed);
        Assert.Equal(DownloadAvailability.Unavailable(AvailabilityReason.Gone, 1, 410, CollectorTest.Now, Context), after);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task T38_Unconfirmed_availability_of_a_transitive_version_is_Unknown_and_leaves_the_root_version_confirmed()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(503));
        transport.OnGet(OtherPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, clock: new FakeClock(CollectorTest.Now));

        var transitive = await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);
        var root = await prober.ProbeAsync(new Uri(OtherPackage), Context, CancellationToken.None);

        Assert.False(transitive.IsConfirmed);
        Assert.False(transitive.IsUnavailable);
        Assert.Equal(AvailabilityReason.TemporaryFailure, transitive.Reason);
        Assert.True(root.IsConfirmed);
    }

    // ---- Аргументы ----

    [Theory]
    [InlineData("ftp://feed-a.example/a.nupkg")]
    [InlineData("/relative/a.nupkg")]
    public async Task An_address_that_is_not_http_is_an_argument_error(string url)
    {
        var prober = CollectorTest.Prober(new FakeTransport());

        await Assert.ThrowsAsync<ArgumentException>(() => prober.ProbeAsync(new Uri(url, UriKind.RelativeOrAbsolute), Context, CancellationToken.None));
    }

    [Fact]
    public async Task An_address_with_userinfo_is_an_argument_error_without_the_secret_in_the_message()
    {
        var prober = CollectorTest.Prober(new FakeTransport());
        var uri = new Uri($"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed-a.example/a.nupkg");

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => prober.ProbeAsync(uri, Context, CancellationToken.None));

        CollectorTest.AssertNoSecrets(exception.ToString());
    }

    private static CancellationTokenSource Cancelled()
    {
        var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        return cancellation;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> Authenticated(IReadOnlyList<KeyValuePair<string, string>> headers) =>
        [.. headers, new(RequestAuthenticator.AuthorizationHeader, "Basic " + CollectorTest.BasicToken)];

    /// <summary>Поток, который отдаёт по одному байту за чтение.</summary>
    private sealed class ByteByByteStream(byte[] data) : Stream
    {
        private int _position;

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

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = data[_position++];
            return ValueTask.FromResult(1);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
