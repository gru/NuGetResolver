using System.IO.Compression;
using System.Text;
using NuGet.Frameworks;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Свой V3-клиент (задача 4, этап 2): service index, flat container и registration — только через
/// <see cref="ITransport"/>; некорректный ответ — итог <see cref="HttpVerdict.ProtocolError"/>, а не исключение.
/// </summary>
public sealed class NuGetV3ClientTests
{
    private static readonly PackageSource Source = new("feed-a", V3TestJson.ServiceIndexUrl);

    private static readonly PackageSource OtherSource = new("feed-b", "https://feed-b.example/v3/index.json");

    private static readonly PackageId Id = PackageId.Create(V3TestJson.Id);

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly SourcedPackageIdentity Identity = new(Source, Id, One);

    private static NuGetV3Client ClientFor(FakeTransport transport, RequestAuthenticator? authenticator = null, RetryPolicy? policy = null) =>
        CollectorTest.Client(transport, authenticator, policy, new FakeClock(CollectorTest.Now));

    /// <summary>Feed с service index, flat container и registration с одной версией 1.0.0 (запись — по умолчанию без зависимостей).</summary>
    private static FakeTransport Feed(string? entry = null)
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex()));
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, V3TestJson.Versions("1.0.0")));
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Json(200, V3TestJson.InlineRegistration("1.0.0", entry)));
        return transport;
    }

    private static IReadOnlyList<string> RequestUris(FakeTransport transport) =>
        [.. transport.Requests.Select(static request => request.Uri.AbsoluteUri)];

    // ---- Адреса ресурсов ----

    [Fact]
    public void Flat_container_and_registration_addresses_follow_the_V3_resource_shapes()
    {
        // Ресурс PackageBaseAddress устроен как {base}/{id}/index.json и {base}/{id}/{version}/{id}.{version}.nupkg:
        // именно так отвечает nuget.org (двойной сегмент ID — 404, то есть ложное «пакета нет»).
        var flat = new Uri(V3TestJson.FlatBase);
        var registration = new Uri(V3TestJson.RegistrationBase);
        var id = PackageId.Create("Serilog.Extensions.Logging");
        var identity = new SourcedPackageIdentity(Source, id, PackageVersion.Parse("1.0.0-Beta.1"));

        Assert.Equal(new Uri("https://feed-a.example/flat/serilog.extensions.logging/index.json"), NuGetV3Client.CreateFlatContainerIndexUri(flat, id));
        Assert.Equal(
            new Uri("https://feed-a.example/flat/serilog.extensions.logging/1.0.0-beta.1/serilog.extensions.logging.1.0.0-beta.1.nupkg"),
            NuGetV3Client.CreateFlatContainerPackageUri(flat, identity));
        Assert.Equal(new Uri("https://feed-a.example/reg/serilog.extensions.logging/index.json"), NuGetV3Client.CreateRegistrationIndexUri(registration, id));
    }

    // ---- Service index ----

    [Fact]
    public async Task Service_index_resources_are_taken_by_type()
    {
        var transport = Feed();

        var result = await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None);

        var index = Assert.IsType<ServiceIndexResult.Available>(result).Index;
        Assert.Equal(new Uri(V3TestJson.FlatBase), index.PackageBaseAddress);
        Assert.Equal(new Uri(V3TestJson.RegistrationBase), index.RegistrationsBaseUrl);
        Assert.Equal([V3TestJson.ServiceIndexUrl], RequestUris(transport));
        Assert.Equal("application/json", Assert.Single(transport.Requests).Header("Accept"));
        Assert.Equal(HttpMethod.Get, transport.Requests[0].Method);
    }

    [Theory]
    [InlineData("PackageBaseAddress/Versioned")]
    [InlineData("PackageBaseAddress/3.0.0")]
    public async Task Flat_container_base_comes_from_the_versioned_or_the_3_0_0_resource(string flatType)
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex(flatType: flatType)));

        var index = Assert.IsType<ServiceIndexResult.Available>(await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None)).Index;

        Assert.Equal(new Uri(V3TestJson.FlatBase), index.PackageBaseAddress);
    }

    [Theory]
    [InlineData("RegistrationsBaseUrl/Versioned", "versioned/")]
    [InlineData("RegistrationsBaseUrl/3.6.0", "3.6.0/")]
    [InlineData("RegistrationsBaseUrl/3.4.0", "3.4.0/")]
    [InlineData("RegistrationsBaseUrl/3.0.0-beta", "3.0.0-beta/")]
    public async Task Registration_base_comes_from_the_only_registration_resource(string type, string folder)
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex(registrationType: type, registrationsBase: V3TestJson.RegistrationBase + folder)));

        var index = Assert.IsType<ServiceIndexResult.Available>(await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None)).Index;

        Assert.Equal(new Uri(V3TestJson.RegistrationBase + folder), index.RegistrationsBaseUrl);
    }

    [Fact]
    public async Task Registration_base_is_the_highest_of_the_present_types_whatever_their_order()
    {
        (string Type, string Folder)[] preferred =
        [
            ("RegistrationsBaseUrl/3.0.0-beta", "3.0.0-beta/"),
            ("RegistrationsBaseUrl/3.4.0", "3.4.0/"),
            ("RegistrationsBaseUrl/3.6.0", "3.6.0/"),
        ];
        var transport = new FakeTransport();
        var client = ClientFor(transport);

        // Без 3.6.0 остаётся 3.4.0 — старшая из присутствующих.
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex(registrations: preferred[..2])));
        var older = Assert.IsType<ServiceIndexResult.Available>(await client.GetServiceIndexAsync(new PackageSource("older", V3TestJson.ServiceIndexUrl), CancellationToken.None)).Index;

        // Ресурсы объявлены от старшей к младшей и наоборот — выбирается старший из присутствующих.
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex(registrations: preferred)));
        var direct = Assert.IsType<ServiceIndexResult.Available>(await client.GetServiceIndexAsync(new PackageSource("direct", V3TestJson.ServiceIndexUrl), CancellationToken.None)).Index;

        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex(registrations: [.. preferred.Reverse()])));
        var reversed = Assert.IsType<ServiceIndexResult.Available>(await client.GetServiceIndexAsync(new PackageSource("reversed", V3TestJson.ServiceIndexUrl), CancellationToken.None)).Index;

        Assert.Equal(new Uri(V3TestJson.RegistrationBase + "3.4.0/"), older.RegistrationsBaseUrl);
        Assert.Equal(new Uri(V3TestJson.RegistrationBase + "3.6.0/"), direct.RegistrationsBaseUrl);
        Assert.Equal(new Uri(V3TestJson.RegistrationBase + "3.6.0/"), reversed.RegistrationsBaseUrl);
    }

    [Fact]
    public async Task Versioned_resources_win_over_older_ones_and_type_and_id_may_be_arrays()
    {
        var transport = new FakeTransport();
        transport.OnGet(
            V3TestJson.ServiceIndexUrl,
            FakeResponse.Json(
                200,
                """
                {"version":"3.0.0","resources":[
                  {"@id":["https://legacy.example/flat/","https://legacy.example/flat2/"],"@type":["PackageBaseAddress/3.0.0"]},
                  {"@id":"https://legacy.example/reg/","@type":"RegistrationsBaseUrl/3.6.0"},
                  {"@id":"https://feed-a.example/flat/","@type":"PackageBaseAddress/Versioned"},
                  {"@id":"https://feed-a.example/reg/","@type":["RegistrationsBaseUrl/Versioned","RegistrationsBaseUrl/3.6.0"]}]}
                """));

        var index = Assert.IsType<ServiceIndexResult.Available>(await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None)).Index;

        Assert.Equal(new Uri("https://feed-a.example/flat/"), index.PackageBaseAddress);
        Assert.Equal(new Uri("https://feed-a.example/reg/"), index.RegistrationsBaseUrl);
    }

    [Fact]
    public async Task Resource_base_addresses_always_end_with_a_slash()
    {
        var transport = new FakeTransport();
        transport.OnGet(
            V3TestJson.ServiceIndexUrl,
            FakeResponse.Json(200, V3TestJson.ServiceIndex(flatBase: "https://feed-a.example/flat", registrationsBase: "https://feed-a.example/reg//")));

        var index = Assert.IsType<ServiceIndexResult.Available>(await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None)).Index;

        Assert.Equal(new Uri("https://feed-a.example/flat/"), index.PackageBaseAddress);
        Assert.Equal(new Uri("https://feed-a.example/reg/"), index.RegistrationsBaseUrl);
    }

    [Theory]
    [InlineData("""{"version":"3.0.0","resources":[{"@id":"https://feed-a.example/flat/","@type":"PackageBaseAddress/Versioned"}]}""")]
    [InlineData("""{"version":"3.0.0","resources":[{"@id":"https://feed-a.example/reg/","@type":"RegistrationsBaseUrl/Versioned"}]}""")]
    [InlineData("""{"version":"3.0.0","resources":[]}""")]
    [InlineData("""{"version":"3.0.0","resources":[{"@type":"PackageBaseAddress/Versioned"},{"@type":"RegistrationsBaseUrl/Versioned"}]}""")]
    [InlineData("""{"version":"3.0.0","resources":[{"@id":"ftp://feed-a.example/flat/","@type":"PackageBaseAddress/Versioned"},{"@id":"https://feed-a.example/reg/","@type":"RegistrationsBaseUrl/Versioned"}]}""")]
    [InlineData("""{"version":"3.0.0","resources":[{"@id":"https://CANARY_USER:CANARY_PASSWORD@feed-a.example/flat/","@type":"PackageBaseAddress/Versioned"},{"@id":"https://feed-a.example/reg/","@type":"RegistrationsBaseUrl/Versioned"}]}""")]
    [InlineData("""{"version":"3.0.0"}""")]
    [InlineData("[]")]
    public async Task A_service_index_without_usable_resources_is_unavailable_with_SourceError(string json)
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, json));

        var result = await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None);

        var failure = Assert.IsType<ServiceIndexResult.Unavailable>(result).Failure;
        Assert.Equal(new HttpVerdict.ProtocolError(), failure.Verdict);
        Assert.Equal(SourceState.IsUnavailable(MetadataUnavailableReason.SourceError, failure.Describe()), result.ToSourceState());
        CollectorTest.AssertNoSecrets(failure.Describe());
    }

    [Fact]
    public async Task T21_The_service_index_is_requested_once_and_reused_for_the_lifetime_of_the_client()
    {
        var transport = Feed();
        var client = ClientFor(transport);

        await client.GetServiceIndexAsync(Source, CancellationToken.None);
        await client.GetVersionIndexAsync(Source, Id, CancellationToken.None);
        await client.GetVersionMetadataAsync(Source, Identity, CancellationToken.None);
        await client.GetServiceIndexAsync(Source, CancellationToken.None);

        Assert.Single(transport.RequestsTo(V3TestJson.ServiceIndexUrl));
    }

    [Theory]
    [InlineData(403, MetadataUnavailableReason.SourceAccessDenied)]
    [InlineData(404, MetadataUnavailableReason.SourceError)]
    [InlineData(410, MetadataUnavailableReason.SourceError)]
    public async Task T30_Service_index_403_404_410_give_the_unavailable_source_state_without_retries(int status, MetadataUnavailableReason reason)
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(status));

        var result = await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None);

        Assert.Equal(
            SourceState.IsUnavailable(reason, Assert.IsType<ServiceIndexResult.Unavailable>(result).Failure.Describe()),
            result.ToSourceState());
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T30_403_on_the_service_index_does_not_conclude_that_the_packages_are_absent()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(403));
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, V3TestJson.Versions("1.0.0")));

        var result = await ClientFor(transport).GetVersionIndexAsync(Source, Id, CancellationToken.None);

        // Не «пакета нет» (не пустой список): данные источника неполны, и список версий даже не запрашивался.
        var failure = Assert.IsType<VersionIndexResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceAccessDenied), failure.Verdict);
        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, failure.MetadataReason);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T30_403_on_one_service_index_does_not_stop_the_other_source()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(403));
        transport.OnGet(OtherSource.Url.AbsoluteUri, FakeResponse.Json(200, V3TestJson.ServiceIndex()));
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, V3TestJson.Versions("1.0.0")));

        var client = ClientFor(transport);
        var denied = await client.GetServiceIndexAsync(Source, CancellationToken.None);
        var available = await client.GetServiceIndexAsync(OtherSource, CancellationToken.None);

        Assert.True(denied.ToSourceState() is SourceState.Unavailable);
        Assert.True(available.ToSourceState() is SourceState.Available);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("<html><body>Login</body></html>")]
    [InlineData("null")]
    public async Task T23_Invalid_JSON_of_the_service_index_is_a_protocol_error_without_an_exception(string body)
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Text(200, body));

        var result = await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None);

        var failure = Assert.IsType<ServiceIndexResult.Unavailable>(result).Failure;
        Assert.Equal(new HttpVerdict.ProtocolError(), failure.Verdict);
        Assert.Equal(200, failure.HttpStatus);
        Assert.Equal(MetadataUnavailableReason.SourceError, failure.MetadataReason);
    }

    [Fact]
    public async Task T23_TLS_failure_on_the_service_index_is_a_source_error_without_retries()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Throws(TransportFailure.TlsFailed));

        var result = await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None);

        var failure = Assert.IsType<ServiceIndexResult.Unavailable>(result).Failure;
        Assert.Equal(new HttpVerdict.ProtocolError(), failure.Verdict);
        Assert.Null(failure.HttpStatus);
        Assert.Equal(MetadataUnavailableReason.SourceError, failure.MetadataReason);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T34_Exhausted_transient_failures_of_the_service_index_are_TemporaryFailure()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(503));

        var result = await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None);

        var failure = Assert.IsType<ServiceIndexResult.Unavailable>(result).Failure;
        Assert.Equal(new HttpVerdict.Retry(), failure.Verdict);
        Assert.Equal((3, 503), (failure.Attempts, failure.HttpStatus));
        Assert.Equal(SourceState.IsUnavailable(MetadataUnavailableReason.TemporaryFailure, failure.Describe()), result.ToSourceState());
    }

    [Fact]
    public async Task T29_401_on_the_service_index_without_credentials_is_AuthenticationFailed()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(401));

        var result = await ClientFor(transport).GetServiceIndexAsync(Source, CancellationToken.None);

        Assert.Equal(
            SourceState.IsUnavailable(MetadataUnavailableReason.AuthenticationFailed, Assert.IsType<ServiceIndexResult.Unavailable>(result).Failure.Describe()),
            result.ToSourceState());
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task T29_401_on_the_service_index_with_credentials_is_retried_once()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(401), FakeResponse.Json(200, V3TestJson.ServiceIndex()));

        var result = await ClientFor(transport, CollectorTest.Authenticator(CollectorTest.Credentials())).GetServiceIndexAsync(Source, CancellationToken.None);

        Assert.IsType<ServiceIndexResult.Available>(result);
        var requests = transport.RequestsTo(V3TestJson.ServiceIndexUrl);
        Assert.Null(requests[0].Header(RequestAuthenticator.AuthorizationHeader));
        Assert.Equal("Basic " + CollectorTest.BasicToken, requests[1].Header(RequestAuthenticator.AuthorizationHeader));
    }

    // ---- Flat container ----

    [Fact]
    public async Task The_version_index_is_requested_under_the_flat_container_base_with_the_id_in_lower_case()
    {
        var transport = Feed();

        var result = await ClientFor(transport).GetVersionIndexAsync(Source, PackageId.Create("SERILOG.EXTENSIONS.LOGGING"), CancellationToken.None);

        Assert.IsType<VersionIndexResult.Found>(result);
        Assert.Equal([V3TestJson.ServiceIndexUrl, V3TestJson.FlatIndexUrl], RequestUris(transport));
    }

    [Fact]
    public async Task The_version_list_is_parsed_by_NuGet_rules_sorted_and_unique()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, V3TestJson.Versions("2.9.0", "1.0.0", "2.10.0", "1.0.0", "1.0.0-Beta.1")));

        var result = await ClientFor(transport).GetVersionIndexAsync(Source, Id, CancellationToken.None);

        Assert.Equal(
            new[] { "1.0.0-Beta.1", "1.0.0", "2.9.0", "2.10.0" }.Select(PackageVersion.Parse),
            Assert.IsType<VersionIndexResult.Found>(result).Versions);
    }

    [Fact]
    public async Task An_empty_version_list_is_found()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, V3TestJson.Versions()));

        var result = await ClientFor(transport).GetVersionIndexAsync(Source, Id, CancellationToken.None);

        Assert.Empty(Assert.IsType<VersionIndexResult.Found>(result).Versions);
    }

    [Fact]
    public async Task T28_404_on_the_flat_container_is_confirmed_absence_of_the_package()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Status(404));

        var result = await ClientFor(transport).GetVersionIndexAsync(Source, Id, CancellationToken.None);

        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.NotFound), Assert.IsType<VersionIndexResult.Failed>(result).Failure.Verdict);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task T27_403_on_the_flat_container_is_Unavailable_Forbidden_of_the_package_not_of_the_source()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Status(403));

        var failure = Assert.IsType<VersionIndexResult.Failed>(await ClientFor(transport).GetVersionIndexAsync(Source, Id, CancellationToken.None)).Failure;

        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.Forbidden), failure.Verdict);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Theory]
    [InlineData("""{"versions":["1.0.0","not-a-version"]}""")]
    [InlineData("""{"versions":[1.0.0]}""")]
    [InlineData("""{"versions":null}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task T23_A_malformed_flat_container_is_a_protocol_error_without_an_exception(string json)
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, json));

        var result = await ClientFor(transport).GetVersionIndexAsync(Source, Id, CancellationToken.None);

        var failure = Assert.IsType<VersionIndexResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.ProtocolError(), failure.Verdict);
        Assert.Equal(V3TestJson.FlatIndexUrl, failure.RequestUri.AbsoluteUri);
    }

    [Fact]
    public async Task T34_Exhausted_transient_failures_of_the_version_list_are_TemporaryFailure()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Status(429));

        var result = await ClientFor(transport).GetVersionIndexAsync(Source, Id, CancellationToken.None);

        var failure = Assert.IsType<VersionIndexResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.Retry(), failure.Verdict);
        Assert.Equal(MetadataUnavailableReason.TemporaryFailure, failure.MetadataReason);
        Assert.Equal(4, transport.Requests.Count);
    }

    [Fact]
    public async Task T29_401_on_the_version_list_is_retried_once_with_credentials()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Status(401), FakeResponse.Json(200, V3TestJson.Versions("1.0.0")));

        var result = await ClientFor(transport, CollectorTest.Authenticator(CollectorTest.Credentials())).GetVersionIndexAsync(Source, Id, CancellationToken.None);

        Assert.IsType<VersionIndexResult.Found>(result);
        var requests = transport.RequestsTo(V3TestJson.FlatIndexUrl);
        Assert.Null(requests[0].Header(RequestAuthenticator.AuthorizationHeader));
        Assert.Equal("Basic " + CollectorTest.BasicToken, requests[1].Header(RequestAuthenticator.AuthorizationHeader));
    }

    // ---- Registration ----

    [Fact]
    public async Task Metadata_is_read_from_the_inline_catalog_entry_of_the_registration_page()
    {
        var transport = Feed();

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(Identity, Assert.IsType<VersionMetadataResult.Found>(result).Metadata.Identity);
        Assert.Equal([V3TestJson.ServiceIndexUrl, V3TestJson.RegistrationIndexUrl], RequestUris(transport));
    }

    [Fact]
    public async Task T15_Dependency_groups_of_every_TFM_are_kept_as_the_feed_gave_them()
    {
        var transport = Feed(
            V3TestJson.Entry(
                "1.0.0",
                groups:
                """
                [
                  {"targetFramework":"net472","dependencies":[{"id":"Serilog","range":"[2.10.0, )"}]},
                  {"targetFramework":"net6.0","dependencies":[{"id":"Serilog","range":"[2.12.0, )"},{"id":"Microsoft.Extensions.DependencyInjection","range":"[6.0.0, )"}]},
                  {"targetFramework":"net8.0","dependencies":[{"id":"Serilog","range":"[4.0.0, )"}]},
                  {"targetFramework":"net10.0","dependencies":[{"id":"Serilog","range":"[4.0.0, )"}]}
                ]
                """));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var groups = Assert.IsType<DependencyGroupSet.Known>(Assert.IsType<VersionMetadataResult.Found>(result).Metadata.DependencyGroups).Groups;
        Assert.Equal(["net10.0", "net472", "net6.0", "net8.0"], groups.Select(static group => group.FrameworkName).Order(StringComparer.Ordinal));
        var net472 = groups.Single(static group => group.FrameworkName == "net472");
        Assert.Equal(NuGetFramework.Parse("net472"), net472.Framework);
        Assert.Equal("[2.10.0, )", Assert.Single(net472.Dependencies).Range.ToString());
        Assert.Equal(PackageId.Create("Serilog"), net472.Dependencies[0].Id);
        var net6 = groups.Single(static group => group.FrameworkName == "net6.0");
        Assert.Equal(
            ["Microsoft.Extensions.DependencyInjection", "Serilog"],
            net6.Dependencies.Select(static dependency => dependency.Id.Value));
        Assert.Equal(NuGetFramework.Parse("net6.0"), net6.Dependencies[0].Framework);
        Assert.Equal("[4.0.0, )", Assert.Single(groups.Single(static group => group.FrameworkName == "net8.0").Dependencies).Range.ToString());
        Assert.Equal("[4.0.0, )", Assert.Single(groups.Single(static group => group.FrameworkName == "net10.0").Dependencies).Range.ToString());
    }

    // NuGet-семантика каталога (ТЗ §9.1 п. 3, §9.2, §8): поле dependencyGroups в catalog entry необязательное, и его
    // нет у пакетов без зависимостей (xunit.analyzers 0.0.1–2.4.0, xunit.abstractions 2.0.0 на nuget.org). Сам NuGet —
    // restore и DependencyInfoResourceV3 — читает отсутствие поля как «ноль групп», а не как неизвестные метаданные.
    // Неизвестные метаданные здесь навсегда блокировали бы доказанные статусы: повторному collect нечего до собрать.
    [Theory]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0"}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":null}""")]
    public async Task Absent_or_null_dependency_groups_mean_no_dependencies_as_in_NuGet(string entry)
    {
        var transport = Feed(entry);

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var metadata = Assert.IsType<VersionMetadataResult.Found>(result).Metadata;
        Assert.Equal(DependencyGroupSet.NoDependencies(), metadata.DependencyGroups);
        Assert.True(Assert.IsType<DependencyGroupSet.Known>(metadata.DependencyGroups).HasNoDependencies);
        foreach (var framework in new[] { "net8.0", "net472", "netstandard2.0" })
        {
            Assert.Equal(new ApplicableDependencyGroup.NoDependencies(), ApplicableGroupSelector.Select(metadata, TargetFrameworks.ParseInput(framework)).Group);
        }
    }

    [Theory]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0"}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":null}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[]}]}""")]
    public async Task A_group_without_dependencies_is_an_empty_group(string entry)
    {
        var transport = Feed(entry);

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var groups = Assert.IsType<DependencyGroupSet.Known>(Assert.IsType<VersionMetadataResult.Found>(result).Metadata.DependencyGroups);
        Assert.DoesNotContain(groups.Groups, static group => !group.IsEmpty);
    }

    [Theory]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"dependencies":[{"id":"Serilog","range":"[2.0.0, )"}]}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"","dependencies":[{"id":"Serilog","range":"[2.0.0, )"}]}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":null,"dependencies":[{"id":"Serilog","range":"[2.0.0, )"}]}]}""")]
    public async Task A_group_without_a_target_framework_is_the_any_group(string entry)
    {
        var transport = Feed(entry);

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(Assert.IsType<VersionMetadataResult.Found>(result).Metadata.DependencyGroups).Groups);
        Assert.Equal(NuGetFramework.AnyFramework, group.Framework);
        Assert.Equal("any", group.FrameworkName);
        Assert.Equal("[2.0.0, )", Assert.Single(group.Dependencies).Range.ToString());
    }

    [Theory]
    [InlineData(".NETCoreApp,Version=v8.0")]
    [InlineData("net8.0-windows10.0.19041.0")]
    [InlineData("net48")]
    public async Task The_framework_name_is_kept_as_the_feed_gave_it(string frameworkName)
    {
        var transport = Feed($$"""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"{{frameworkName}}","dependencies":[]}]}""");

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(Assert.IsType<VersionMetadataResult.Found>(result).Metadata.DependencyGroups).Groups);
        Assert.Equal(frameworkName, group.FrameworkName);
        Assert.Equal(TargetFrameworks.ParseFromFeed(frameworkName), group.Framework);
    }

    [Fact]
    public async Task A_dependency_may_name_its_id_with_the_at_id_key()
    {
        var transport = Feed("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"@id":"Serilog","range":"[2.0.0, )"}]}]}""");

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var group = Assert.Single(Assert.IsType<DependencyGroupSet.Known>(Assert.IsType<VersionMetadataResult.Found>(result).Metadata.DependencyGroups).Groups);
        Assert.Equal(PackageId.Create("Serilog"), Assert.Single(group.Dependencies).Id);
    }

    [Theory]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"id":"Serilog","range":"1.*"}]}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"id":"Serilog"}]}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"range":"[1.0.0, )"}]}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"id":"bad/id","range":"[1.0.0, )"}]}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":"net8.0"}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"id":"Serilog","range":"[1.0.0, )"},{"id":"serilog","range":"[2.0.0, )"}]}]}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[]},{"targetFramework":"net8.0","dependencies":[]}]}""")]
    public async Task T23_Invalid_dependency_metadata_is_a_protocol_error_for_the_version_without_an_exception(string entry)
    {
        var transport = Feed(entry);

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var failure = Assert.IsType<VersionMetadataResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.ProtocolError(), failure.Verdict);
        Assert.Equal(V3TestJson.RegistrationIndexUrl, failure.RequestUri.AbsoluteUri);
    }

    [Theory]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0"}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","listed":null}""")]
    public async Task An_absent_or_null_listed_means_listed(string entry)
    {
        var transport = Feed(entry);

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(ListedStatus.Listed, Assert.IsType<VersionMetadataResult.Found>(result).Metadata.Listed);
    }

    [Fact]
    public async Task listed_false_means_unlisted()
    {
        var transport = Feed("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","listed":false}""");

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(ListedStatus.Unlisted, Assert.IsType<VersionMetadataResult.Found>(result).Metadata.Listed);
    }

    [Fact]
    public async Task verbatimVersion_is_preferred_when_parsing_the_version()
    {
        var identity = new SourcedPackageIdentity(Source, Id, PackageVersion.Parse("1.0.0-beta.1"));
        var transport = Feed("""{"id":"Serilog.Extensions.Logging","version":"1.0.0-beta.1","verbatimVersion":"1.0.0-Beta.1+build.7"}""");
        transport.OnGet(V3TestJson.FlatIndexUrl, FakeResponse.Json(200, V3TestJson.Versions("1.0.0-beta.1")));
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(200, V3TestJson.RegistrationIndex(V3TestJson.Page("1.0.0-beta.1", "1.0.0-beta.1", V3TestJson.Item("1.0.0-beta.1", """{"id":"Serilog.Extensions.Logging","version":"1.0.0-beta.1","verbatimVersion":"1.0.0-Beta.1+build.7"}""")))));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, identity, CancellationToken.None);

        Assert.Equal(identity, Assert.IsType<VersionMetadataResult.Found>(result).Metadata.Identity);
    }

    [Theory]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"2.0.0"}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging"}""")]
    [InlineData("""{"id":"Serilog.Extensions.Logging","version":"not-a-version"}""")]
    public async Task An_inline_entry_of_another_or_unparseable_version_does_not_match_the_requested_version(string entry)
    {
        var transport = Feed(entry);

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        // Элемент не относится к запрошенной версии — её регистрации в feed нет.
        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.NotFound), Assert.IsType<VersionMetadataResult.Failed>(result).Failure.Verdict);
    }

    [Fact]
    public async Task A_catalog_entry_document_of_another_version_under_the_leaf_of_the_requested_one_is_a_protocol_error()
    {
        var leafUrl = V3TestJson.LeafUrl("1.0.0");
        const string entryUrl = "https://feed-a.example/catalog/data/2020/01/01/entry.json";
        var transport = Feed();
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(200, V3TestJson.RegistrationIndex(V3TestJson.Page("1.0.0", "1.0.0", V3TestJson.Item("1.0.0", leafUrl: leafUrl, catalogEntryUrl: entryUrl)))));
        transport.OnGet(leafUrl, FakeResponse.Json(200, $$"""{"@id":"{{leafUrl}}","catalogEntry":"{{entryUrl}}"}"""));
        transport.OnGet(entryUrl, FakeResponse.Json(200, V3TestJson.Entry("2.0.0")));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var failure = Assert.IsType<VersionMetadataResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.ProtocolError(), failure.Verdict);
        Assert.Equal(new Uri(entryUrl), failure.RequestUri);
    }

    [Fact]
    public async Task An_empty_registration_index_means_the_version_is_not_found()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Json(200, V3TestJson.RegistrationIndex()));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.NotFound), Assert.IsType<VersionMetadataResult.Failed>(result).Failure.Verdict);
    }

    [Fact]
    public async Task Assets_are_unknown_and_the_time_and_hash_come_from_the_feed_and_the_clock()
    {
        var transport = Feed("""{"id":"Serilog.Extensions.Logging","version":"1.0.0","packageHash":"QUJD","packageHashAlgorithm":"SHA512"}""");

        var metadata = Assert.IsType<VersionMetadataResult.Found>(await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None)).Metadata;

        Assert.Equal(new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), metadata.Assets);
        Assert.Equal(CollectorTest.Now, metadata.RetrievedAt);
        Assert.Equal("sha512-QUJD", metadata.ContentHash);
        Assert.Equal(new SourcedPackageIdentity(Source, Id, One), metadata.Identity);
    }

    [Fact]
    public async Task A_page_without_inline_items_is_fetched_by_its_id()
    {
        var pageUrl = V3TestJson.PageUrl("1.0.0", "2.0.0");
        var transport = Feed();
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(200, V3TestJson.RegistrationIndex(V3TestJson.Page("1.0.0", "2.0.0", pageUrl: pageUrl))));
        transport.OnGet(pageUrl, FakeResponse.Json(200, V3TestJson.Page("1.0.0", "2.0.0", V3TestJson.Item("1.0.0", V3TestJson.Entry("1.0.0")), pageUrl: pageUrl)));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.IsType<VersionMetadataResult.Found>(result);
        Assert.Equal([V3TestJson.ServiceIndexUrl, V3TestJson.RegistrationIndexUrl, pageUrl], RequestUris(transport));
    }

    [Fact]
    public async Task An_item_without_an_inline_catalog_entry_fetches_the_leaf_by_its_id()
    {
        var leafUrl = V3TestJson.LeafUrl("1.0.0");
        var transport = Feed();
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(
                200,
                V3TestJson.RegistrationIndex(V3TestJson.Page("1.0.0", "1.0.0", V3TestJson.Item("1.0.0", leafUrl: leafUrl, catalogEntryUrl: "https://feed-a.example/catalog/data/2020/01/01/entry.json", packageContent: null)))));
        transport.OnGet(
            leafUrl,
            FakeResponse.Json(
                200,
                "{\"@id\":\"" + leafUrl + "\",\"catalogEntry\":" + V3TestJson.Entry("1.0.0", groups: """[{"targetFramework":"net8.0","dependencies":[]}]""")
                + ",\"packageContent\":\"https://cdn.example/serilog.extensions.logging.1.0.0.nupkg\",\"listed\":true}"));
        var client = ClientFor(transport);

        var result = await client.GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(ListedStatus.Listed, Assert.IsType<VersionMetadataResult.Found>(result).Metadata.Listed);
        Assert.Equal([V3TestJson.ServiceIndexUrl, V3TestJson.RegistrationIndexUrl, leafUrl], RequestUris(transport));
        Assert.Equal(new Uri("https://cdn.example/serilog.extensions.logging.1.0.0.nupkg"), client.CreatePackageContentUri(Source, Identity, CancellationToken.None));
    }

    [Fact]
    public async Task A_leaf_that_only_points_to_a_catalog_entry_document_makes_the_client_fetch_that_document()
    {
        var leafUrl = V3TestJson.LeafUrl("1.0.0");
        const string entryUrl = "https://feed-a.example/catalog/data/2020/01/01/entry.json";
        var transport = Feed();
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(
                200,
                V3TestJson.RegistrationIndex(V3TestJson.Page("1.0.0", "1.0.0", V3TestJson.Item("1.0.0", leafUrl: leafUrl, catalogEntryUrl: entryUrl)))));
        transport.OnGet(
            leafUrl,
            FakeResponse.Json(200, $$"""{"@id":"{{leafUrl}}","catalogEntry":"{{entryUrl}}","listed":false,"packageContent":"https://cdn.example/serilog.extensions.logging.1.0.0.nupkg"}"""));
        transport.OnGet(entryUrl, FakeResponse.Json(200, V3TestJson.Entry("1.0.0", groups: """[{"targetFramework":"net8.0","dependencies":[{"id":"Serilog","range":"[2.0.0, )"}]}]""")));
        var client = ClientFor(transport);

        var result = await client.GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var metadata = Assert.IsType<VersionMetadataResult.Found>(result).Metadata;
        Assert.Equal(ListedStatus.Unlisted, metadata.Listed);
        Assert.Equal("[2.0.0, )", Assert.Single(Assert.Single(Assert.IsType<DependencyGroupSet.Known>(metadata.DependencyGroups).Groups).Dependencies).Range.ToString());
        Assert.Equal([V3TestJson.ServiceIndexUrl, V3TestJson.RegistrationIndexUrl, leafUrl, entryUrl], RequestUris(transport));
    }

    [Theory]
    [InlineData("1.5.0", "1.0.0/2.0.0")]
    [InlineData("3.0.0", "2.0.1/3.0.0")]
    public async Task The_page_containing_the_version_is_selected_by_its_lower_and_upper_bounds(string version, string expectedPage)
    {
        var identity = new SourcedPackageIdentity(Source, Id, PackageVersion.Parse(version));
        var firstPage = V3TestJson.PageUrl("1.0.0", "2.0.0");
        var secondPage = V3TestJson.PageUrl("2.0.1", "3.0.0");
        var transport = Feed();
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(
                200,
                V3TestJson.RegistrationIndex(
                    V3TestJson.Page("1.0.0", "2.0.0", pageUrl: firstPage),
                    V3TestJson.Page("2.0.1", "3.0.0", pageUrl: secondPage))));
        transport.OnGet(firstPage, FakeResponse.Json(200, V3TestJson.Page("1.0.0", "2.0.0", V3TestJson.Item("1.5.0", V3TestJson.Entry("1.5.0")), pageUrl: firstPage)));
        transport.OnGet(secondPage, FakeResponse.Json(200, V3TestJson.Page("2.0.1", "3.0.0", V3TestJson.Item("3.0.0", V3TestJson.Entry("3.0.0")), pageUrl: secondPage)));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, identity, CancellationToken.None);

        Assert.Equal(identity, Assert.IsType<VersionMetadataResult.Found>(result).Metadata.Identity);
        // Запрошена только та страница, чьи границы содержат версию.
        Assert.Equal([V3TestJson.ServiceIndexUrl, V3TestJson.RegistrationIndexUrl, V3TestJson.RegistrationBase + V3TestJson.LowerId + "/page/" + expectedPage + ".json"], RequestUris(transport));
    }

    [Fact]
    public async Task A_version_outside_every_page_is_NotFound()
    {
        var identity = new SourcedPackageIdentity(Source, Id, PackageVersion.Parse("2.0.5"));
        var transport = Feed();
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(
                200,
                V3TestJson.RegistrationIndex(
                    V3TestJson.Page("1.0.0", "2.0.0", V3TestJson.Item("1.0.0", V3TestJson.Entry("1.0.0"))),
                    V3TestJson.Page("2.0.6", "3.0.0", V3TestJson.Item("3.0.0", V3TestJson.Entry("3.0.0"))))));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, identity, CancellationToken.None);

        var failure = Assert.IsType<VersionMetadataResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.NotFound), failure.Verdict);
        Assert.Equal([V3TestJson.ServiceIndexUrl, V3TestJson.RegistrationIndexUrl], RequestUris(transport));
    }

    [Fact]
    public async Task A_version_missing_from_the_items_of_its_page_is_NotFound()
    {
        // Границы страницы содержат 1.0.0, но элемент страницы — другой версии.
        var transport = Feed();
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(200, V3TestJson.RegistrationIndex(V3TestJson.Page("1.0.0", "2.0.0", V3TestJson.Item("1.5.0", V3TestJson.Entry("1.5.0"))))));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.NotFound), Assert.IsType<VersionMetadataResult.Failed>(result).Failure.Verdict);
    }

    [Theory]
    [InlineData(404, AvailabilityReason.NotFound)]
    [InlineData(410, AvailabilityReason.Gone)]
    [InlineData(403, AvailabilityReason.Forbidden)]
    public async Task T28_A_missing_registration_resource_is_Unavailable_without_retries(int status, AvailabilityReason reason)
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Status(status));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var failure = Assert.IsType<VersionMetadataResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.Unavailable(reason), failure.Verdict);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{"items":"x"}""")]
    [InlineData("""{"items":[[]]}""")]
    [InlineData("""{"count":1}""")]
    public async Task T23_Invalid_JSON_of_the_registration_is_a_protocol_error_without_an_exception(string body)
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Text(200, body));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var failure = Assert.IsType<VersionMetadataResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.ProtocolError(), failure.Verdict);
        Assert.Equal(200, failure.HttpStatus);
    }

    [Fact]
    public async Task T34_Exhausted_transient_failures_of_the_registration_are_TemporaryFailure()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Throws(TransportFailure.ConnectionFailed));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var failure = Assert.IsType<VersionMetadataResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.Retry(), failure.Verdict);
        Assert.Equal(MetadataUnavailableReason.TemporaryFailure, failure.MetadataReason);
        Assert.Null(failure.HttpStatus);
        Assert.Equal(4, transport.Requests.Count);
    }

    [Fact]
    public async Task T29_401_on_the_registration_is_retried_once_with_credentials()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Status(401), FakeResponse.Json(200, V3TestJson.InlineRegistration("1.0.0")));

        var result = await ClientFor(transport, CollectorTest.Authenticator(CollectorTest.Credentials())).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.IsType<VersionMetadataResult.Found>(result);
        Assert.Equal("Basic " + CollectorTest.BasicToken, transport.Requests[^1].Header(RequestAuthenticator.AuthorizationHeader));
    }

    [Fact]
    public async Task T33_A_body_that_breaks_after_the_headers_is_retried_for_metadata_too()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Broken(200, bytesBeforeBreak: 0), FakeResponse.Json(200, V3TestJson.InlineRegistration("1.0.0")));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.IsType<VersionMetadataResult.Found>(result);
        Assert.Equal(3, transport.Requests.Count);
    }

    [Fact]
    public async Task T34_A_body_that_breaks_after_the_headers_on_every_attempt_is_TemporaryFailure()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Broken(200, bytesBeforeBreak: 128));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var failure = Assert.IsType<VersionMetadataResult.Failed>(result).Failure;
        Assert.Equal(new HttpVerdict.Retry(), failure.Verdict);
        Assert.Equal(MetadataUnavailableReason.TemporaryFailure, failure.MetadataReason);
        Assert.Null(failure.HttpStatus);
        Assert.Equal(4, transport.Requests.Count);
        Assert.All(transport.Streams, static stream => Assert.True(stream.Disposed));
    }

    [Fact]
    public async Task A_gzip_body_without_content_encoding_is_parsed()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Bytes(200, GZip(V3TestJson.InlineRegistration("1.0.0"))));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.IsType<VersionMetadataResult.Found>(result);
    }

    [Fact]
    public async Task A_corrupt_gzip_body_is_a_protocol_error()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Bytes(200, [0x1F, 0x8B, 0x00, 0x01, 0x02]));

        var result = await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(new HttpVerdict.ProtocolError(), Assert.IsType<VersionMetadataResult.Failed>(result).Failure.Verdict);
    }

    // ---- Адрес содержимого ----

    [Fact]
    public async Task Package_content_uri_is_packageContent_of_the_registration_once_metadata_was_read()
    {
        var transport = Feed();
        var client = ClientFor(transport);
        await client.GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.Equal(new Uri(V3TestJson.PackageContent), client.CreatePackageContentUri(Source, Identity, CancellationToken.None));
    }

    [Fact]
    public async Task Package_content_uri_falls_back_to_flat_container_in_lower_case_with_a_normalized_version()
    {
        var identity = new SourcedPackageIdentity(Source, PackageId.Create("Serilog.Extensions.Logging"), PackageVersion.Parse("1.0.0-Beta.1"));
        var transport = Feed();
        var client = ClientFor(transport);
        await client.GetServiceIndexAsync(Source, CancellationToken.None);

        var uri = client.CreatePackageContentUri(Source, identity, CancellationToken.None);

        Assert.Equal(
            "https://feed-a.example/flat/serilog.extensions.logging/1.0.0-beta.1/serilog.extensions.logging.1.0.0-beta.1.nupkg",
            uri.AbsoluteUri);
    }

    [Fact]
    public async Task Package_content_uri_after_failed_metadata_still_falls_back_to_the_flat_container_address()
    {
        var transport = Feed();
        transport.OnGet(V3TestJson.RegistrationIndexUrl, FakeResponse.Status(404));
        var client = ClientFor(transport);
        await client.GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        var uri = client.CreatePackageContentUri(Source, Identity, CancellationToken.None);

        Assert.Equal(new Uri("https://feed-a.example/flat/serilog.extensions.logging/1.0.0/serilog.extensions.logging.1.0.0.nupkg"), uri);
    }

    [Fact]
    public void Package_content_uri_requires_the_service_index_to_be_known()
    {
        var client = ClientFor(new FakeTransport());

        Assert.Throws<InvalidOperationException>(() => client.CreatePackageContentUri(Source, Identity, CancellationToken.None));
    }

    [Fact]
    public async Task Package_content_uri_is_refused_while_the_service_index_is_unavailable()
    {
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Status(403));
        var client = ClientFor(transport);
        await client.GetServiceIndexAsync(Source, CancellationToken.None);

        Assert.Throws<InvalidOperationException>(() => client.CreatePackageContentUri(Source, Identity, CancellationToken.None));
    }

    [Fact]
    public void Package_content_uri_rejects_an_identity_of_another_source()
    {
        var other = new SourcedPackageIdentity(OtherSource, Id, One);

        Assert.Throws<ArgumentException>(() => ClientFor(new FakeTransport()).CreatePackageContentUri(Source, other, CancellationToken.None));
    }

    [Fact]
    public async Task Metadata_of_an_identity_of_another_source_is_an_argument_error()
    {
        var other = new SourcedPackageIdentity(OtherSource, Id, One);

        await Assert.ThrowsAsync<ArgumentException>(() => ClientFor(Feed()).GetVersionMetadataAsync(Source, other, CancellationToken.None));
    }

    [Fact]
    public async Task T22_Metadata_of_one_identity_from_two_feeds_are_never_merged()
    {
        var secondIdentity = new SourcedPackageIdentity(OtherSource, Id, One);
        const string secondPackageContent = "https://feed-b.example/flat/serilog.extensions.logging/1.0.0/serilog.extensions.logging.1.0.0.nupkg";
        var transport = new FakeTransport();
        transport.OnGet(V3TestJson.ServiceIndexUrl, FakeResponse.Json(200, V3TestJson.ServiceIndex()));
        transport.OnGet(
            V3TestJson.RegistrationIndexUrl,
            FakeResponse.Json(200, V3TestJson.InlineRegistration("1.0.0", V3TestJson.Entry("1.0.0", groups: """[{"targetFramework":"net8.0","dependencies":[{"id":"Serilog","range":"[2.0.0, )"}]}]"""))));
        transport.OnGet(OtherSource.Url.AbsoluteUri, FakeResponse.Json(200, """{"resources":[{"@id":"https://feed-b.example/flat/","@type":"PackageBaseAddress/Versioned"},{"@id":"https://feed-b.example/reg/","@type":"RegistrationsBaseUrl/Versioned"}]}"""));
        transport.OnGet(
            "https://feed-b.example/reg/serilog.extensions.logging/index.json",
            FakeResponse.Json(
                200,
                """
                {"@id":"https://feed-b.example/reg/serilog.extensions.logging/index.json","items":[
                  {"@id":"https://feed-b.example/reg/serilog.extensions.logging/page/1.0.0/1.0.0.json","lower":"1.0.0","upper":"1.0.0","items":[
                    {"@id":"https://feed-b.example/reg/serilog.extensions.logging/1.0.0.json",
                     "catalogEntry":{"id":"Serilog.Extensions.Logging","version":"1.0.0","dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"id":"Serilog","range":"[4.0.0, )"}]}]},
                     "packageContent":"https://feed-b.example/flat/serilog.extensions.logging/1.0.0/serilog.extensions.logging.1.0.0.nupkg",
                     "registration":"https://feed-b.example/reg/serilog.extensions.logging/page/1.0.0/1.0.0.json"}]}]}
                """));
        var client = ClientFor(transport);

        var fromA = Assert.IsType<VersionMetadataResult.Found>(await client.GetVersionMetadataAsync(Source, Identity, CancellationToken.None)).Metadata;
        var fromB = Assert.IsType<VersionMetadataResult.Found>(await client.GetVersionMetadataAsync(OtherSource, secondIdentity, CancellationToken.None)).Metadata;

        Assert.Equal("[2.0.0, )", Assert.Single(Assert.Single(Assert.IsType<DependencyGroupSet.Known>(fromA.DependencyGroups).Groups).Dependencies).Range.ToString());
        Assert.Equal("[4.0.0, )", Assert.Single(Assert.Single(Assert.IsType<DependencyGroupSet.Known>(fromB.DependencyGroups).Groups).Dependencies).Range.ToString());
        Assert.Equal(Source, fromA.Identity.Source);
        Assert.Equal(OtherSource, fromB.Identity.Source);
        Assert.Equal(new Uri(V3TestJson.PackageContent), client.CreatePackageContentUri(Source, Identity, CancellationToken.None));
        Assert.Equal(new Uri(secondPackageContent), client.CreatePackageContentUri(OtherSource, secondIdentity, CancellationToken.None));
    }

    // ---- Только транспорт и токен ----

    [Fact]
    public async Task Every_request_is_a_GET_with_the_JSON_accept_header()
    {
        var transport = Feed();

        await ClientFor(transport).GetVersionMetadataAsync(Source, Identity, CancellationToken.None);

        Assert.NotEmpty(transport.Requests);
        Assert.All(transport.Requests, static request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.All(transport.Requests, static request => Assert.Equal("application/json", request.Header("Accept")));
    }

    [Fact]
    public async Task Cancellation_before_the_call_sends_nothing()
    {
        var transport = Feed();
        using var cancellation = Cancelled();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClientFor(transport).GetServiceIndexAsync(Source, cancellation.Token));

        Assert.Empty(transport.Requests);
    }

    private static CancellationTokenSource Cancelled()
    {
        var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        return cancellation;
    }

    internal static byte[] GZip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(text));
        }

        return output.ToArray();
    }
}

/// <summary>JSON-документы V3 для тестов клиента — в форме, какую отдают настоящие feeds.</summary>
internal static class V3TestJson
{
    public const string Id = "Serilog.Extensions.Logging";

    public const string LowerId = "serilog.extensions.logging";

    public const string FlatBase = "https://feed-a.example/flat/";

    public const string RegistrationBase = "https://feed-a.example/reg/";

    public const string ServiceIndexUrl = "https://feed-a.example/v3/index.json";

    public const string FlatIndexUrl = FlatBase + LowerId + "/index.json";

    public const string RegistrationIndexUrl = RegistrationBase + LowerId + "/index.json";

    /// <summary>Адрес содержимого 1.0.0 по flat container.</summary>
    public const string PackageContent = FlatBase + LowerId + "/1.0.0/" + LowerId + ".1.0.0.nupkg";

    /// <summary>Service index с ресурсами flat container и registration.</summary>
    public static string ServiceIndex(
        string flatType = "PackageBaseAddress/Versioned",
        string flatBase = FlatBase,
        string registrationType = "RegistrationsBaseUrl/Versioned",
        string registrationsBase = RegistrationBase,
        (string Type, string Folder)[]? registrations = null)
    {
        var registrationResources = registrations is null
            ? Resource(registrationsBase, registrationType)
            : string.Join(",", registrations.Select(static resource => Resource(RegistrationBase + resource.Folder, resource.Type)));
        return "{\"version\":\"3.0.0\",\"resources\":[" + Resource(flatBase, flatType) + "," + registrationResources + "]}";
    }

    public static string Versions(params string[] versions) =>
        "{\"versions\":[" + string.Join(",", versions.Select(static version => "\"" + version + "\"")) + "]}";

    /// <summary>Полный <c>catalogEntry</c>: id, version и перечисленные поля.</summary>
    public static string Entry(string version, string? groups = null, bool? listed = null, string? verbatimVersion = null, string? packageHash = null)
    {
        var fields = new List<string> { "\"id\":\"" + Id + "\"", "\"version\":\"" + version + "\"" };
        if (verbatimVersion is not null)
        {
            fields.Add("\"verbatimVersion\":\"" + verbatimVersion + "\"");
        }

        if (groups is not null)
        {
            fields.Add("\"dependencyGroups\":" + groups);
        }

        if (listed is not null)
        {
            fields.Add("\"listed\":" + (listed.Value ? "true" : "false"));
        }

        if (packageHash is not null)
        {
            fields.Add("\"packageHash\":\"" + packageHash + "\",\"packageHashAlgorithm\":\"SHA512\"");
        }

        return "{" + string.Join(",", fields) + "}";
    }

    /// <summary>Элемент регистрации: встроенный <c>catalogEntry</c> (<paramref name="inlineEntry"/>) либо адрес листа и документа catalog entry.</summary>
    public static string Item(string version, string? inlineEntry = null, string? leafUrl = null, string? catalogEntryUrl = null, string? packageContent = PackageContent) =>
        "{\"@id\":\"" + (leafUrl ?? LeafUrl(version)) + "\",\"catalogEntry\":"
        + (inlineEntry ?? "\"" + (catalogEntryUrl ?? CatalogEntryUrl(version)) + "\"")
        + ",\"packageContent\":\"" + packageContent + "\",\"registration\":\"" + PageUrl(version, version) + "\"}";

    /// <summary>Страница registration: границы, адрес и — если страница встроена — её элементы.</summary>
    public static string Page(string lower, string upper, string? items = null, string? pageUrl = null) =>
        "{\"@id\":\"" + (pageUrl ?? PageUrl(lower, upper)) + "\",\"lower\":\"" + lower + "\",\"upper\":\"" + upper + "\""
        + (items is null ? string.Empty : ",\"items\":[" + items + "]") + "}";

    public static string RegistrationIndex(params string[] pages) =>
        "{\"@id\":\"" + RegistrationIndexUrl + "\",\"items\":[" + string.Join(",", pages) + "]}";

    /// <summary>Registration index с одной встроенной страницей и элементом версии.</summary>
    public static string InlineRegistration(string version, string? entry = null) =>
        RegistrationIndex(Page(version, version, Item(version, entry ?? Entry(version))));

    public static string PageUrl(string lower, string upper) => RegistrationBase + LowerId + "/page/" + lower + "/" + upper + ".json";

    public static string LeafUrl(string version) => RegistrationBase + LowerId + "/" + version + ".json";

    private static string CatalogEntryUrl(string version) => "https://feed-a.example/catalog/data/2020/01/01/" + version + ".json";

    private static string Resource(string baseUrl, string type) => "{\"@id\":\"" + baseUrl + "\",\"@type\":\"" + type + "\"}";
}
