using System.Net.Http;
using System.Security.Authentication;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// T35 (ТЗ §13; задача 4, этап 2, уровень HTTP): два закрытых feeds, одна пара username/password и публичный feed —
/// единая пара применяется к нужным запросам, публичный feed работает без неё, секреты не уходят на недоверенный
/// redirect и не встречаются ни в одном исключении и сообщении.
/// </summary>
public sealed class CredentialsScenariosTests
{
    /// <summary>Содержимое в закрытом feed A.</summary>
    public const string ContentOnA = "https://feed-a.example/download/a/1.0.0/a.1.0.0.nupkg";

    /// <summary>Содержимое в закрытом feed B.</summary>
    public const string ContentOnB = "https://feed-b.example/download/b/1.0.0/b.1.0.0.nupkg";

    /// <summary>Содержимое в публичном feed.</summary>
    public const string PublicPackage = "https://api.nuget.org/v3-flatcontainer/serilog/4.0.0/serilog.4.0.0.nupkg";

    /// <summary>Flat container публичного feed.</summary>
    public const string PublicFlat = "https://api.nuget.org/v3-flatcontainer/serilog/index.json";

    private static string Basic => "Basic " + CollectorTest.BasicToken;

    private static RequestAuthenticator PairForClosedFeeds() => CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true, feedB: true);

    private static FakeClock Clock => new(CollectorTest.Now);

    private static string? Header(HttpRequest request) => request.Header(RequestAuthenticator.AuthorizationHeader);

    [Fact]
    public async Task T35_The_single_pair_is_applied_to_both_closed_feeds()
    {
        var transport = new FakeTransport();
        transport.OnGet(ContentOnA, FakeResponse.Package(206));
        transport.OnGet(ContentOnB, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, PairForClosedFeeds(), clock: Clock);

        var onA = await prober.ProbeAsync(new Uri(ContentOnA), CollectorTest.Alice, CancellationToken.None);
        var onB = await prober.ProbeAsync(new Uri(ContentOnB), CollectorTest.Alice, CancellationToken.None);

        Assert.True(onA.IsConfirmed);
        Assert.True(onB.IsConfirmed);
        Assert.Equal([Basic], transport.RequestsTo(ContentOnA).Select(Header));
        Assert.Equal([Basic], transport.RequestsTo(ContentOnB).Select(Header));
    }

    [Fact]
    public async Task T35_The_public_feed_works_without_the_pair()
    {
        var transport = new FakeTransport();
        transport.OnGet(PublicPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, PairForClosedFeeds(), clock: Clock);

        var availability = await prober.ProbeAsync(new Uri(PublicPackage), CollectorTest.Alice, CancellationToken.None);

        Assert.Equal(DownloadAvailability.Available(1, 206, CollectorTest.Now, CollectorTest.Alice), availability);
        Assert.Null(transport.AuthorizationTo(PublicPackage));
    }

    [Fact]
    public async Task T35_The_pair_reaches_the_service_index_and_metadata_of_the_authenticated_feed()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex()));
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, V3TestJson.Versions("1.0.0")));
        var client = CollectorTest.Client(transport, PairForClosedFeeds(), clock: Clock);

        await client.GetServiceIndexAsync(new PackageSource("feed-a", V3TestJson.ServiceIndexUrl), CancellationToken.None);
        await client.GetVersionIndexAsync(new PackageSource("feed-a", V3TestJson.ServiceIndexUrl), PackageId.Create(V3TestJson.Id), CancellationToken.None);

        Assert.Equal([Basic, Basic], transport.Requests.Select(Header));
    }

    [Fact]
    public async Task T35_The_public_feed_receives_no_pair_in_any_request_even_between_authenticated_ones()
    {
        var transport = new FakeTransport();
        transport.OnGet(ContentOnA, FakeResponse.Package(206));
        transport.OnGet(PublicPackage, FakeResponse.Package(206));
        transport.OnGet(CollectorTest.PublicFeed.AbsoluteUri, FakeResponse.Json(200, V3TestJson.ServiceIndex(flatBase: "https://api.nuget.org/v3-flatcontainer/", registrationsBase: "https://api.nuget.org/v3-registration5-gz-semver2/")));
        transport.OnGet(PublicFlat, FakeResponse.Json(200, V3TestJson.Versions("4.0.0")));
        var prober = CollectorTest.Prober(transport, PairForClosedFeeds(), clock: Clock);
        var client = CollectorTest.Client(transport, PairForClosedFeeds(), clock: Clock);
        var publicSource = new PackageSource("nuget.org", CollectorTest.PublicFeed);

        await prober.ProbeAsync(new Uri(ContentOnA), CollectorTest.Alice, CancellationToken.None);
        await client.GetServiceIndexAsync(publicSource, CancellationToken.None);
        await client.GetVersionIndexAsync(publicSource, PackageId.Create("Serilog"), CancellationToken.None);
        await prober.ProbeAsync(new Uri(PublicPackage), CollectorTest.Alice, CancellationToken.None);

        var publicRequests = transport.Requests.Where(static request => request.Uri.Host == "api.nuget.org").ToArray();
        Assert.Equal(3, publicRequests.Length);
        Assert.All(publicRequests, static request => Assert.Null(request.Header(RequestAuthenticator.AuthorizationHeader)));
    }

    [Fact]
    public async Task T35_A_pair_rejected_by_one_closed_feed_is_not_spammed_at_it()
    {
        var transport = new FakeTransport();
        transport.OnGet(ContentOnA, FakeResponse.Status(401));
        transport.OnGet(ContentOnB, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, PairForClosedFeeds(), clock: Clock);

        var onA = await prober.ProbeAsync(new Uri(ContentOnA), CollectorTest.Alice, CancellationToken.None);
        var onB = await prober.ProbeAsync(new Uri(ContentOnB), CollectorTest.Alice, CancellationToken.None);

        Assert.Equal(AvailabilityReason.AuthenticationFailed, onA.Reason);
        Assert.True(onB.IsConfirmed);
        Assert.Single(transport.RequestsTo(ContentOnA));
        Assert.Equal([Basic], transport.RequestsTo(ContentOnB).Select(Header));
    }

    [Fact]
    public async Task T35_In_the_transport_log_the_pair_appears_only_in_requests_to_trusted_origins()
    {
        var transport = new FakeTransport();
        transport.OnGet(ContentOnA, FakeResponse.Redirect(302, "https://foreign.example/download/a/1.0.0/a.1.0.0.nupkg"));
        transport.OnGet("https://foreign.example/download/a/1.0.0/a.1.0.0.nupkg", FakeResponse.Package(206));
        transport.OnGet(ContentOnB, FakeResponse.Package(206));
        transport.OnGet(PublicPackage, FakeResponse.Package(206));
        var prober = CollectorTest.Prober(transport, PairForClosedFeeds(), clock: Clock);
        foreach (var url in new[] { ContentOnA, ContentOnB, PublicPackage })
        {
            await prober.ProbeAsync(new Uri(url), CollectorTest.Alice, CancellationToken.None);
        }

        Assert.Equal(4, transport.Requests.Count);
        foreach (var line in transport.Dump().Split('\n'))
        {
            if (line.StartsWith("https://feed-a.example", StringComparison.Ordinal) || line.StartsWith("https://feed-b.example", StringComparison.Ordinal))
            {
                Assert.Contains(CollectorTest.BasicToken, line, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain(CollectorTest.BasicToken, line, StringComparison.Ordinal);
            }

            // Сырые маячки не встречаются нигде: в журнале значение заголовка — только в Base64.
            CollectorTest.AssertNoSecrets(line.Replace(CollectorTest.BasicToken, string.Empty, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task T35_Canaries_appear_in_no_exception_or_message()
    {
        var texts = new List<string>();
        var credentials = CollectorTest.Credentials();
        texts.Add(credentials.ToString());

        // Источник по http с credentials: ошибка конфигурации.
        var http = new Uri($"http://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed-a.example/v3/index.json");
        texts.Add(Assert.Throws<ArgumentException>(() => new RequestAuthenticator(credentials, [http], [http])).ToString());

        // Запросы и ответы: имена заголовков без значений, адрес без userinfo и query.
        var request = new RequestAuthenticator(credentials, [CollectorTest.FeedA], [CollectorTest.FeedA])
            .Apply(new HttpRequest(new Uri(ContentOnA + "?sig=QUERY-SECRET"), HttpMethod.Get));
        texts.Add(request.ToString());
        texts.Add(new HttpResponse(401, new Dictionary<string, string> { ["www-authenticate"] = "Basic realm=SECRET" }, Stream.Null).ToString());

        // Транспорт: TLS, таймаут, обрыв.
        using (var handler = new FakeHandler((message, _) => throw new HttpRequestException(
            "The SSL connection could not be established, see inner exception.",
            new AuthenticationException("RemoteCertificateNameMismatch"))))
        using (var transport = new HttpClientTransport(handler, TimeSpan.FromSeconds(10), ownsHandler: false))
        {
            texts.Add((await Assert.ThrowsAsync<TransportException>(
                () => transport.SendAsync(new HttpRequest(new Uri(ContentOnA + "?sig=QUERY-SECRET"), HttpMethod.Get), CancellationToken.None))).ToString());
            texts.Add((await Assert.ThrowsAsync<ArgumentException>(
                () => transport.SendAsync(new HttpRequest(new Uri($"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed-a.example/a.nupkg"), HttpMethod.Get), CancellationToken.None))).ToString());
        }

        // Результаты клиента и пробного GET на все случаи: 401, 403, 404, исчерпанные повторы, TLS, некорректный JSON, redirect.
        var transport2 = new FakeTransport();
        transport2.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(401));
        transport2.OnGet(CollectorTest.FeedB.AbsoluteUri, FakeResponse.Status(403));
        transport2.OnGet(CollectorTest.PublicFeed.AbsoluteUri, FakeResponse.Json(200, "{ not json"));
        transport2.OnGet(ContentOnA, FakeResponse.Status(401));
        transport2.OnGet(ContentOnB, FakeResponse.Status(403));
        transport2.OnGet(PublicPackage, FakeResponse.Html(200));
        var authenticator = CollectorTest.Authenticator(credentials, feedA: true, feedB: true);
        var client = CollectorTest.Client(transport2, authenticator, clock: Clock);
        var prober = CollectorTest.Prober(transport2, authenticator, clock: Clock);
        texts.Add((await client.GetServiceIndexAsync(new PackageSource("feed-a", V3TestJson.ServiceIndexUrl), CancellationToken.None)).ToString());
        texts.Add((await client.GetServiceIndexAsync(new PackageSource("feed-b", CollectorTest.FeedB.AbsoluteUri), CancellationToken.None)).ToString());
        texts.Add((await client.GetServiceIndexAsync(new PackageSource("nuget.org", CollectorTest.PublicFeed.AbsoluteUri), CancellationToken.None)).ToString());
        texts.Add((await client.GetVersionIndexAsync(new PackageSource("feed-a", V3TestJson.ServiceIndexUrl), PackageId.Create("Serilog"), CancellationToken.None)).ToString());
        texts.Add((await prober.ProbeAsync(new Uri(ContentOnA), CollectorTest.Alice, CancellationToken.None)).ToString());
        texts.Add((await prober.ProbeAsync(new Uri(ContentOnB), CollectorTest.Alice, CancellationToken.None)).ToString());
        texts.Add((await prober.ProbeAsync(new Uri(PublicPackage), CollectorTest.Alice, CancellationToken.None)).ToString());
        transport2.OnGet(ContentOnA, FakeResponse.Redirect(302, $"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@foreign.example/a.nupkg"));
        texts.Add((await prober.ProbeAsync(new Uri(ContentOnA), CollectorTest.Alice, CancellationToken.None)).ToString());

        CollectorTest.AssertNoSecrets([.. texts]);
    }

    [Fact]
    public void T35_An_authenticated_feed_over_http_is_an_error_rather_than_sending_the_secret()
    {
        var http = new Uri("http://feed-a.example/v3/index.json");

        var exception = Assert.Throws<ArgumentException>(
            () => new RequestAuthenticator(CollectorTest.Credentials(), [http, CollectorTest.FeedB], [http, CollectorTest.FeedB]));

        CollectorTest.AssertNoSecrets(exception.ToString());
        Assert.DoesNotContain(CollectorTest.FeedB.AbsoluteUri, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T35_A_source_url_with_userinfo_is_rejected_without_the_secret_in_the_message()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new PackageSource("feed", $"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed-a.example/v3/index.json"));

        CollectorTest.AssertNoSecrets(exception.ToString());
    }

    [Fact]
    public void T35_Credentials_without_an_explicitly_authenticated_feed_are_still_never_sent_preemptively()
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials());

        Assert.Null(Header(authenticator.Apply(new HttpRequest(CollectorTest.FeedA, HttpMethod.Get))));
        Assert.Null(Header(authenticator.Apply(new HttpRequest(CollectorTest.PublicFeed, HttpMethod.Get))));
    }

    /// <summary>Подставной обработчик HTTP.</summary>
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
