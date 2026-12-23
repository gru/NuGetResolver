using NuGetResolver.Collector;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Аутентификатор решает по каждому запросу, добавлять ли <c>Authorization: Basic</c> (ТЗ §4.4; задача 4, этап 2):
/// заголовок уходит только на https и только доверенному origin; доверение после 401 и отклонение credentials
/// проверяются через пробный GET по журналу транспорта.
/// </summary>
public sealed class RequestAuthenticatorTests
{
    private const string FeedAPackage = "https://feed-a.example/download/a/1.0.0/a.1.0.0.nupkg";

    [Fact]
    public void An_authenticated_https_origin_gets_the_Basic_header()
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true);

        var applied = authenticator.Apply(new HttpRequest(CollectorTest.FeedA, HttpMethod.Get));

        Assert.Equal("Basic " + CollectorTest.BasicToken, applied.Header(RequestAuthenticator.AuthorizationHeader));
    }

    [Theory]
    [InlineData("https://feed-b.example/download/b.nupkg")]
    [InlineData("https://api.nuget.org/v3-flatcontainer/a/index.json")]
    [InlineData("https://feed-a.example:8443/download/a.nupkg")]
    [InlineData("http://feed-a.example/download/a.nupkg")]
    public void Another_origin_never_gets_the_header_even_on_the_same_host(string url)
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true);

        var applied = authenticator.Apply(new HttpRequest(new Uri(url), HttpMethod.Get));

        Assert.False(applied.HasHeader(RequestAuthenticator.AuthorizationHeader));
    }

    [Fact]
    public void Without_credentials_no_request_gets_a_header_even_for_authenticated_sources()
    {
        var authenticator = CollectorTest.Authenticator(null, feedA: true, feedB: true);

        var applied = authenticator.Apply(new HttpRequest(CollectorTest.FeedA, HttpMethod.Get));

        Assert.False(applied.HasHeader(RequestAuthenticator.AuthorizationHeader));
        Assert.False(authenticator.HasCredentials);
    }

    [Fact]
    public void A_source_not_marked_authenticated_gets_no_header_preemptively()
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials());

        var applied = authenticator.Apply(new HttpRequest(CollectorTest.FeedA, HttpMethod.Get));

        Assert.False(applied.HasHeader(RequestAuthenticator.AuthorizationHeader));
    }

    [Fact]
    public void Apply_keeps_the_caller_headers_and_adds_authorization_once()
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true);
        var request = new HttpRequest(CollectorTest.FeedA, HttpMethod.Get, [new("Range", "bytes=0-16383")]);

        var applied = authenticator.Apply(authenticator.Apply(request));

        Assert.Equal(
            new[]
            {
                new KeyValuePair<string, string>("range", "bytes=0-16383"),
                new KeyValuePair<string, string>("authorization", "Basic " + CollectorTest.BasicToken),
            },
            applied.Headers);
        Assert.False(request.HasHeader(RequestAuthenticator.AuthorizationHeader));
    }

    [Fact]
    public void Apply_does_not_replace_an_authorization_header_set_by_the_caller()
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true);
        var request = new HttpRequest(CollectorTest.FeedA, HttpMethod.Get, [new("Authorization", "Bearer caller")]);

        Assert.Same(request, authenticator.Apply(request));
    }

    [Fact]
    public void An_authenticated_source_over_http_with_credentials_is_an_error_and_the_message_is_safe()
    {
        var http = new Uri("http://feed-a.example/v3/index.json?token=QUERY-SECRET");

        var exception = Assert.Throws<ArgumentException>(
            () => new RequestAuthenticator(CollectorTest.Credentials(), [http], [http]));

        // Секрет не передаётся по http, и адрес с секретом не попадает в сообщение.
        CollectorTest.AssertNoSecrets(exception.ToString());
        Assert.DoesNotContain("QUERY-SECRET", exception.ToString(), StringComparison.Ordinal);
        Assert.Contains("https", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_authenticated_source_over_http_without_credentials_is_allowed()
    {
        var http = new Uri("http://feeds.internal/v3/index.json");
        var authenticator = new RequestAuthenticator(null, [http], [http]);

        Assert.False(authenticator.HasCredentials);
        Assert.True(authenticator.IsTrustedOrigin(http));
    }

    [Fact]
    public void Constructor_rejects_null_and_relative_source_addresses()
    {
        Assert.Throws<ArgumentNullException>(() => new RequestAuthenticator(null, null!, []));
        Assert.Throws<ArgumentNullException>(() => new RequestAuthenticator(null, [], null!));
        Assert.Throws<ArgumentException>(() => new RequestAuthenticator(null, [new Uri("/relative", UriKind.Relative)], []));
    }

    [Fact]
    public void Trust_and_configuration_are_reported_by_origin()
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true);

        Assert.True(authenticator.IsTrustedOrigin(new Uri("https://feed-a.example/anything")));
        Assert.True(authenticator.IsTrustedOrigin(new Uri("https://FEED-A.EXAMPLE:443/anything")));
        Assert.False(authenticator.IsTrustedOrigin(new Uri("http://feed-a.example/anything")));
        Assert.False(authenticator.IsTrustedOrigin(CollectorTest.FeedB));
        Assert.True(authenticator.IsConfiguredSource(CollectorTest.FeedB));
        Assert.False(authenticator.IsConfiguredSource(new Uri("https://elsewhere.example/")));
        Assert.False(authenticator.IsRejectedOrigin(CollectorTest.FeedA));
    }

    // ---- Через исполнитель запроса: доверие после 401 и отклонение credentials ----

    [Fact]
    public async Task An_explicitly_authenticated_origin_receives_the_header_with_the_first_request()
    {
        var transport = new FakeTransport();
        transport.OnGet(FeedAPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true));

        var availability = await prober.ProbeAsync(new Uri(FeedAPackage), AccessContext.Anonymous, CancellationToken.None);

        Assert.True(availability.IsConfirmed);
        Assert.Equal("Basic " + CollectorTest.BasicToken, transport.AuthorizationTo(FeedAPackage));
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task A_successful_credentials_retry_makes_the_origin_trusted_for_later_requests()
    {
        const string otherPackage = "https://feed-a.example/download/a/2.0.0/a.2.0.0.nupkg";
        var transport = new FakeTransport();
        transport.OnGet(FeedAPackage, FakeResponse.Status(401), FakeResponse.Package(206));
        transport.OnGet(otherPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, CollectorTest.Authenticator(CollectorTest.Credentials()));

        var first = await prober.ProbeAsync(new Uri(FeedAPackage), AccessContext.Anonymous, CancellationToken.None);
        var second = await prober.ProbeAsync(new Uri(otherPackage), AccessContext.Anonymous, CancellationToken.None);

        Assert.True(first.IsConfirmed);
        Assert.True(second.IsConfirmed);
        // Первый обмен: анонимно → 401 → одна попытка с заголовком; после успеха origin доверенный — заголовок уходит сразу.
        Assert.Equal([null, "Basic " + CollectorTest.BasicToken], Requests(transport, FeedAPackage));
        Assert.Equal(["Basic " + CollectorTest.BasicToken], Requests(transport, otherPackage));
    }

    [Fact]
    public async Task Rejected_credentials_are_not_sent_to_that_origin_again()
    {
        var transport = new FakeTransport();
        transport.OnGet(FeedAPackage, FakeResponse.Status(401));
        transport.OnGet("https://feed-a.example/download/a/2.0.0/a.2.0.0.nupkg", FakeResponse.Status(401));
        var prober = CollectorTest.Prober(transport, CollectorTest.Authenticator(CollectorTest.Credentials()));

        var first = await prober.ProbeAsync(new Uri(FeedAPackage), AccessContext.Anonymous, CancellationToken.None);
        var second = await prober.ProbeAsync(new Uri("https://feed-a.example/download/a/2.0.0/a.2.0.0.nupkg"), AccessContext.Anonymous, CancellationToken.None);

        Assert.Equal(AvailabilityReason.AuthenticationFailed, first.Reason);
        Assert.Equal(AvailabilityReason.AuthenticationFailed, second.Reason);
        // Первый обмен: анонимно, затем одна попытка с заголовком; второй — отклонённые credentials больше не уходят.
        Assert.Equal([null, "Basic " + CollectorTest.BasicToken], Requests(transport, FeedAPackage));
        Assert.Equal([null], Requests(transport, "https://feed-a.example/download/a/2.0.0/a.2.0.0.nupkg"));
    }

    [Fact]
    public async Task T35_The_access_context_of_the_result_is_the_one_passed_in_and_never_derives_from_credentials()
    {
        var transport = new FakeTransport();
        transport.OnGet(FeedAPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true));

        var availability = await prober.ProbeAsync(new Uri(FeedAPackage), CollectorTest.Alice, CancellationToken.None);

        Assert.Equal(CollectorTest.Alice, availability.AccessContext);
        Assert.Equal("Available/Confirmed", availability.ToString());
        CollectorTest.AssertNoSecrets(availability.ToString());
    }

    [Fact]
    public async Task Parallel_requests_share_the_authenticator_without_losing_or_mixing_headers()
    {
        // Feed отвечает 401 только анонимному запросу: каждый параллельный пробный GET либо сам делает попытку
        // с credentials, либо застаёт origin уже доверенным — и в обоих случаях подтверждает доступность.
        var transport = new FakeTransport(request => request.HasHeader(RequestAuthenticator.AuthorizationHeader)
            ? FakeResponse.Package(206)()
            : FakeResponse.Status(401)());
        var prober = CollectorTest.Prober(transport, CollectorTest.Authenticator(CollectorTest.Credentials()), clock: new FakeClock(CollectorTest.Now));
        var addresses = Enumerable.Range(0, 32)
            .Select(index => new Uri($"https://feed-a.example/download/p{index}/1.0.0/p{index}.1.0.0.nupkg"))
            .ToArray();

        var results = await Task.WhenAll(addresses.Select(address => prober.ProbeAsync(address, AccessContext.Anonymous, CancellationToken.None)));

        Assert.All(results, static availability => Assert.True(availability.IsConfirmed));
        Assert.InRange(transport.Requests.Count, 32, 64);
        Assert.All(
            transport.Requests.Where(static request => request.HasHeader(RequestAuthenticator.AuthorizationHeader)),
            static request => Assert.Equal("Basic " + CollectorTest.BasicToken, request.Header(RequestAuthenticator.AuthorizationHeader)));
    }

    private static IReadOnlyList<string?> Requests(FakeTransport transport, string url) =>
        [.. transport.RequestsTo(url).Select(request => request.Header(RequestAuthenticator.AuthorizationHeader))];
}
