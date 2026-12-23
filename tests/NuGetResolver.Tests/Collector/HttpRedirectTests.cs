using NuGetResolver.Collector;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Redirect обрабатывается вручную (ТЗ §4.4; задача 4, этап 2): 301, 302, 303, 307, 308, не больше 5 переходов;
/// тот же origin сохраняет заголовок <c>Authorization</c>, другой origin получает его только если доверенный;
/// https → http не выполняется. Доказательство — журнал запросов транспорта.
/// </summary>
public sealed class HttpRedirectTests
{
    /// <summary>Адрес содержимого в feed A.</summary>
    public const string Package = "https://feed-a.example/download/a/1.0.0/a.1.0.0.nupkg";

    /// <summary>Адрес на том же origin.</summary>
    public const string SameOriginTarget = "https://feed-a.example/mirror/a/1.0.0/a.1.0.0.nupkg";

    /// <summary>Адрес на чужом хосте.</summary>
    public const string ForeignTarget = "https://foreign.example/download/a/1.0.0/a.1.0.0.nupkg";

    private static readonly Uri PackageUri = new(Package);

    private static readonly AccessContext Context = CollectorTest.Alice;

    private static async Task<DownloadAvailability> ProbeAsync(FakeTransport transport, RequestAuthenticator? authenticator = null) =>
        await CollectorTest.Prober(transport, authenticator, clock: new FakeClock(CollectorTest.Now)).ProbeAsync(PackageUri, Context, CancellationToken.None);

    private static string? AuthorizationOf(HttpRequest request) => request.Header(RequestAuthenticator.AuthorizationHeader);

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Redirect_is_followed_manually_to_the_package(int status)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(status, SameOriginTarget));
        transport.OnGet(SameOriginTarget, FakeResponse.Package(206));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(1, 206, CollectorTest.Now, Context), availability);
        Assert.Equal([Package, SameOriginTarget], transport.Requests.Select(request => request.Uri.AbsoluteUri).ToArray());
    }

    [Fact]
    public async Task Redirect_with_a_relative_Location_is_resolved_against_the_current_address()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, "../../../mirror/a/1.0.0/a.1.0.0.nupkg"));
        transport.OnGet(SameOriginTarget, FakeResponse.Package(206));

        var availability = await ProbeAsync(transport);

        Assert.True(availability.IsConfirmed);
        Assert.Equal([Package, SameOriginTarget], transport.Requests.Select(request => request.Uri.AbsoluteUri).ToArray());
    }

    [Fact]
    public async Task A_chain_of_five_redirects_is_followed()
    {
        // Пять переходов: исходный адрес → hop 1 → hop 2 → hop 3 → hop 4 → hop 5 (пакет).
        var transport = new FakeTransport();
        for (var hop = 1; hop <= 4; hop++)
        {
            transport.OnGet($"https://feed-a.example/hop/{hop}/a.nupkg", FakeResponse.Redirect(302, $"https://feed-a.example/hop/{hop + 1}/a.nupkg"));
        }

        transport.OnGet(Package, FakeResponse.Redirect(302, "https://feed-a.example/hop/1/a.nupkg"));
        transport.OnGet("https://feed-a.example/hop/5/a.nupkg", FakeResponse.Package(200));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(1, 200, CollectorTest.Now, Context), availability);
        Assert.Equal(6, transport.Requests.Count);
    }

    [Fact]
    public async Task The_sixth_redirect_is_a_protocol_error()
    {
        // Пять переходов приводят на hop 5, который снова отвечает redirect, — шестой переход не выполняется.
        var transport = new FakeTransport();
        for (var hop = 1; hop <= 6; hop++)
        {
            transport.OnGet($"https://feed-a.example/hop/{hop}/a.nupkg", FakeResponse.Redirect(302, $"https://feed-a.example/hop/{hop + 1}/a.nupkg"));
        }

        transport.OnGet(Package, FakeResponse.Redirect(302, "https://feed-a.example/hop/1/a.nupkg"));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 302, CollectorTest.Now, Context), availability);
        Assert.Equal(6, transport.Requests.Count);
        Assert.DoesNotContain(transport.Requests, request => request.Uri.AbsoluteUri.Contains("/hop/6/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Redirect_to_the_same_origin_keeps_the_authorization_header()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, SameOriginTarget));
        transport.OnGet(SameOriginTarget, FakeResponse.Package(206));

        await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true));

        Assert.Equal(
            new string?[] { "Basic " + CollectorTest.BasicToken, "Basic " + CollectorTest.BasicToken },
            transport.Requests.Select(AuthorizationOf).ToArray());
    }

    [Fact]
    public async Task Redirect_to_another_trusted_origin_keeps_the_authorization_header()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, "https://feed-b.example/mirror/a/1.0.0/a.1.0.0.nupkg"));
        transport.OnGet("https://feed-b.example/mirror/a/1.0.0/a.1.0.0.nupkg", FakeResponse.Package(206));

        await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true, feedB: true));

        Assert.All(transport.Requests, request => Assert.Equal("Basic " + CollectorTest.BasicToken, AuthorizationOf(request)));
    }

    [Fact]
    public async Task T35_Redirect_to_a_foreign_host_never_carries_the_header()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, ForeignTarget));
        transport.OnGet(ForeignTarget, FakeResponse.Package(206));

        var availability = await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true));

        Assert.True(availability.IsConfirmed);
        Assert.Equal("Basic " + CollectorTest.BasicToken, AuthorizationOf(transport.Requests[0]));
        Assert.Null(AuthorizationOf(transport.Requests[1]));
    }

    [Fact]
    public async Task T35_A_foreign_redirect_target_answering_401_never_gets_credentials()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, ForeignTarget));
        transport.OnGet(ForeignTarget, FakeResponse.Status(401));

        var availability = await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true));

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.AuthenticationFailed, 1, 401, CollectorTest.Now, Context), availability);
        Assert.Equal(2, transport.Requests.Count);
        Assert.Null(AuthorizationOf(transport.Requests[1]));
    }

    [Fact]
    public async Task T35_A_foreign_redirect_target_answering_401_does_not_make_its_origin_trusted_for_later_requests()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, ForeignTarget));
        transport.OnGet(ForeignTarget, FakeResponse.Status(401));
        transport.OnGet("https://foreign.example/other/b.nupkg", FakeResponse.Status(401));
        var prober = CollectorTest.Prober(transport, CollectorTest.Authenticator(CollectorTest.Credentials()), clock: new FakeClock(CollectorTest.Now));

        await prober.ProbeAsync(PackageUri, Context, CancellationToken.None);
        await prober.ProbeAsync(new Uri("https://foreign.example/other/b.nupkg"), Context, CancellationToken.None);

        Assert.All(transport.Requests, request => Assert.Null(AuthorizationOf(request)));
    }

    [Fact]
    public async Task A_401_from_the_same_origin_after_a_redirect_gets_one_credentials_retry()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, SameOriginTarget));
        transport.OnGet(SameOriginTarget, FakeResponse.Status(401), FakeResponse.Package(206));

        var availability = await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials()));

        Assert.Equal(DownloadAvailability.Available(2, 206, CollectorTest.Now, Context), availability);
        Assert.Equal(
            new string?[] { null, null, "Basic " + CollectorTest.BasicToken, "Basic " + CollectorTest.BasicToken },
            transport.Requests.Select(AuthorizationOf).ToArray());
    }

    [Fact]
    public async Task Https_to_http_redirect_is_not_followed()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, "http://feed-a.example/download/a/1.0.0/a.1.0.0.nupkg"));

        var availability = await ProbeAsync(transport, CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true));

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 302, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task Https_to_http_redirect_is_not_followed_even_without_credentials()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(301, "http://feed-a.example/plain/a.nupkg"));
        transport.OnGet("http://feed-a.example/plain/a.nupkg", FakeResponse.Package(200));

        var availability = await ProbeAsync(transport);

        Assert.Equal(AvailabilityReason.ProtocolError, availability.Reason);
        Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData("ftp://feed-a.example/a.nupkg")]
    [InlineData("file:///etc/passwd")]
    [InlineData("mailto:user@example.com")]
    public async Task Redirect_to_a_non_http_scheme_is_not_followed(string location)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, location));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 302, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task Redirect_with_userinfo_in_the_Location_is_not_followed()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, $"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed-a.example/a.nupkg"));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 302, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
        CollectorTest.AssertNoSecrets(availability.ToString());
    }

    [Theory]
    [InlineData(302, null)]
    [InlineData(302, "")]
    [InlineData(302, "   ")]
    [InlineData(301, "://not a url")]
    [InlineData(301, "http://[::1")]
    [InlineData(302, "https://exa mple.com/x")]
    [InlineData(302, "/a\tb")]
    public async Task Redirect_without_a_usable_Location_is_a_protocol_error(int status, string? location)
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, location is null ? FakeResponse.Status(status) : FakeResponse.Redirect(status, location));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, status, CollectorTest.Now, Context), availability);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task The_range_header_is_kept_on_every_hop_of_a_redirect()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Redirect(302, SameOriginTarget));
        transport.OnGet(SameOriginTarget, FakeResponse.Package(206));

        await ProbeAsync(transport);

        Assert.All(transport.Requests, request => Assert.Equal("bytes=0-16383", request.Header("Range")));
    }

    [Fact]
    public async Task A_redirect_after_the_plain_get_fallback_stays_plain()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(416), FakeResponse.Redirect(302, SameOriginTarget));
        transport.OnGet(SameOriginTarget, FakeResponse.Package(200));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Available(2, 200, CollectorTest.Now, Context), availability);
        Assert.Equal([true, false, false], transport.Requests.Select(request => request.HasHeader("Range")).ToArray());
    }

    [Fact]
    public async Task A_304_not_modified_is_not_a_redirect_and_is_a_protocol_error()
    {
        var transport = new FakeTransport();
        transport.OnGet(Package, FakeResponse.Status(304));

        var availability = await ProbeAsync(transport);

        Assert.Equal(DownloadAvailability.Unknown(AvailabilityReason.ProtocolError, 1, 304, CollectorTest.Now, Context), availability);
    }
}
