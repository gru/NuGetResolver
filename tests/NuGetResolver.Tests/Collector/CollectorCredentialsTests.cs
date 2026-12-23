using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Solver;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// T35 (ТЗ §13; задача 4, этап 3, уровень Collector'а): два закрытых feeds, одна пара username/password и публичный
/// feed — единая пара применяется к нужным запросам, публичный feed работает без неё, секреты не уходят на
/// недоверенный redirect и отсутствуют в кеше, отчёте и журнале транспорта. Значения-маячки <see cref="CollectorTest.CanaryUser"/>
/// и <see cref="CollectorTest.CanaryPassword"/> ищутся во всех выводах вместе со своим Base64-заголовком.
/// </summary>
public sealed class CollectorCredentialsTests
{
    private const string Foreign = "https://foreign.example/download/a/1.0.0/a.1.0.0.nupkg";

    private static readonly PackageVersion One = PackageVersion.Parse("1.0.0");

    private static readonly PackageSource FeedA = new("feed-a", "https://feed-a.example/v3/index.json");

    private static readonly PackageSource FeedB = new("feed-b", "https://feed-b.example/v3/index.json");

    private static string Basic => "Basic " + CollectorTest.BasicToken;

    private static string? Header(HttpRequest request) => request.Header(RequestAuthenticator.AuthorizationHeader);

    // ---- Единая пара ----

    [Fact]
    public async Task T35_The_single_pair_is_applied_to_both_closed_feeds_and_the_public_feed_works_without_it()
    {
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();

        var report = await CollectorScenario.Collect(Requirements(), Options(directory.CacheRoot, feed));

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.Equal([FeedA, FeedB, CollectorScenario.NuGetOrg], report.Result.Graph!.Packages.Select(static package => package.Identity.Source).ToArray());
        Assert.NotEmpty(RequestsTo(feed, "feed-a.example"));
        Assert.NotEmpty(RequestsTo(feed, "feed-b.example"));
        Assert.NotEmpty(RequestsTo(feed, "api.nuget.org"));
        Assert.All(RequestsTo(feed, "feed-a.example"), request => Assert.Equal(Basic, Header(request)));
        Assert.All(RequestsTo(feed, "feed-b.example"), request => Assert.Equal(Basic, Header(request)));
        Assert.All(RequestsTo(feed, "api.nuget.org"), request => Assert.Null(Header(request)));
    }

    [Fact]
    public async Task T35_The_pair_goes_to_every_kind_of_request_of_the_closed_feeds()
    {
        // Service index, список версий, registration и содержимое — везде одна пара к доверенному origin.
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();

        var report = await CollectorScenario.Collect(Requirements(), Options(directory.CacheRoot, feed));

        Assert.Equal(Basic, Header(Assert.Single(feed.RequestsTo(feed.ServiceIndexUrl("feed-a")))));
        Assert.Equal(Basic, Header(Assert.Single(feed.RequestsTo(feed.FlatIndexUrl("feed-a", "A")))));
        Assert.Equal(Basic, Header(Assert.Single(feed.RequestsTo(feed.RegistrationIndexUrl("feed-a", "A")))));
        Assert.Equal(Basic, Header(Assert.Single(feed.RequestsTo(feed.ContentUrl("feed-a", "A", "1.0.0")))));
        Assert.Equal(Basic, Header(Assert.Single(feed.RequestsTo(feed.ContentUrl("feed-b", "B", "1.0.0")))));

        // Каждый ID запрашивается в каждом источнике (9 списков версий), registration — у трёх перечисленных версий.
        Assert.Equal(new RequestCounts(3, 12, 3), report.Requests);
        Assert.Equal(feed.Count, report.Requests.Total);
    }

    // ---- Недоверенный redirect ----

    [Fact]
    public async Task T35_The_pair_is_not_forwarded_to_a_foreign_redirect_target()
    {
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();
        feed.OnGet(feed.ContentUrl("feed-a", "A", "1.0.0"), FakeResponse.Redirect(302, Foreign));
        feed.OnGet(Foreign, FakeResponse.Package(206));

        var report = await CollectorScenario.Collect(Requirements(), Options(directory.CacheRoot, feed));

        Assert.Equal(Basic, Header(Assert.Single(feed.RequestsTo(feed.ContentUrl("feed-a", "A", "1.0.0")))));
        Assert.Null(Header(Assert.Single(feed.RequestsTo(Foreign))));
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.True(report.Result.Graph!.Find(PackageId.Create("A"))!.Availability.IsConfirmed);
    }

    // ---- Секреты в кеше, отчёте, журнале ----

    [Fact]
    public async Task T35_The_cache_holds_the_access_context_id_and_the_authenticated_flag_but_never_the_pair()
    {
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();

        var report = await CollectorScenario.Collect(Requirements(), Options(directory.CacheRoot, feed));

        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        Assert.True(Directory.Exists(Path.Combine(directory.CacheRoot, "availability", "user%3aalice")), "ключ контекста — безопасный идентификатор, не секрет");
        Assert.False(Directory.Exists(Path.Combine(directory.CacheRoot, "availability", "anonymous")));
        var manifest = File.ReadAllText(Path.Combine(directory.CacheRoot, "manifest.json"));
        Assert.Contains("\"authenticated\": true", manifest, StringComparison.Ordinal);
        Assert.Contains("\"authenticated\": false", manifest, StringComparison.Ordinal);
        var records = Directory.GetFiles(Path.Combine(directory.CacheRoot, "availability", "user%3aalice"), "*", SearchOption.AllDirectories);
        Assert.NotEmpty(records);
        Assert.All(records, path => Assert.Contains("\"accessContext\": \"user:alice\"", File.ReadAllText(path), StringComparison.Ordinal));

        // Ни одного секрета во всём каталоге теста — не только в кеше.
        CollectorScenario.AssertNoSecretsInCache(directory.TestRoot);
    }

    [Fact]
    public async Task T35_The_pair_appears_in_the_transport_log_only_in_requests_to_trusted_origins()
    {
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();
        feed.OnGet(feed.ContentUrl("feed-a", "A", "1.0.0"), FakeResponse.Redirect(302, Foreign));
        feed.OnGet(Foreign, FakeResponse.Package(206));

        await CollectorScenario.Collect(Requirements(), Options(directory.CacheRoot, feed));

        var lines = feed.Transport.Dump().Split('\n');
        Assert.Contains(lines, static line => line.Contains("foreign.example", StringComparison.Ordinal));
        foreach (var line in lines)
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
    public async Task T35_Canaries_appear_in_no_report_failure_or_exception_message()
    {
        using var directory = new CacheTestDirectory();
        var texts = new List<string>();
        var credentials = CollectorTest.Credentials();
        var sources = AuthenticatedSources(ClosedFeeds());
        var transport = new FakeTransport();

        // Настройки: учётные данные без явного идентификатора контекста, «anonymous» при заданных учётных данных,
        // идентификатор без учётных данных, закрытый источник по http, адрес с учётными данными в URL.
        texts.Add(Assert.Throws<ArgumentException>(() => new CollectorOptions(directory.CacheRoot, sources, transport, credentials, accessContext: null)).ToString());
        texts.Add(Assert.Throws<ArgumentException>(() => new CollectorOptions(directory.CacheRoot, sources, transport, credentials, AccessContext.Anonymous)).ToString());
        texts.Add(Assert.Throws<ArgumentException>(() => new CollectorOptions(directory.CacheRoot, sources, transport, accessContext: CollectorScenario.Alice)).ToString());
        texts.Add(Assert.Throws<ArgumentException>(() => new CollectorOptions(
            directory.CacheRoot,
            [new SourceConfig("feed-a", new Uri("http://feed-a.example/v3/index.json"), Authenticated: true)],
            transport,
            credentials,
            CollectorScenario.Alice)).ToString());
        texts.Add(Assert.Throws<ArgumentException>(() => new CollectorOptions(
            directory.CacheRoot,
            [new SourceConfig("feed-a", new Uri($"ftp://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feed-a.example/v3/index.json"), Authenticated: true)],
            transport,
            credentials,
            CollectorScenario.Alice)).ToString());

        // Сбор с неудачами: 403 на service index, 401 на содержимом, исчерпанные повторы.
        var feed = ClosedFeeds();
        feed.OnGet(feed.ServiceIndexUrl("feed-b"), FakeResponse.Status(403));
        feed.OnGet(feed.ContentUrl("feed-a", "A", "1.0.0"), FakeResponse.Status(401));
        feed.OnGet(feed.ContentUrl("nuget.org", "C", "1.0.0"), FakeResponse.Status(503));
        var report = await CollectorScenario.Collect(Requirements(), Options(directory.CacheRoot, feed));

        Assert.NotEqual(SearchStatus.Optimal, report.Result.Status);
        Assert.NotEmpty(report.Failures);
        Assert.NotEmpty(report.Result.Incompleteness);
        texts.Add(report.ToString());
        texts.AddRange(report.Failures.Select(static failure => failure.ToString()));
        texts.AddRange(report.Sources.Select(static source => source.ToString()));
        texts.AddRange(report.Result.Diagnostics.Select(static diagnostic => diagnostic.ToString()));
        texts.AddRange(report.Result.Incompleteness.Select(static item => item.ToString()));
        texts.Add(report.Result.ToString());
        CollectorScenario.AssertNoSecretsInCache(directory.TestRoot);
        CollectorTest.AssertNoSecrets([.. texts]);
    }

    // ---- Доверие после 401 и отклонённая пара ----

    [Fact]
    public async Task T35_A_pair_that_no_feed_marked_authenticated_is_sent_only_after_a_401()
    {
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();
        var options = CollectorScenario.Options(directory.CacheRoot, feed, feed.SourceConfigs, credentials: CollectorTest.Credentials(), accessContext: CollectorScenario.Alice);

        var report = await CollectorScenario.Collect(Requirements(), options);

        // Первый запрос к origin закрытого feed — анонимный, ответ 401 — ровно одна попытка с парой; дальше origin
        // доверенный, и его ресурсы получают заголовок с первого запроса. Публичный feed его не получает никогда.
        Assert.Equal(SearchStatus.Optimal, report.Result.Status);
        // (пустая строка — заголовка не было)
        Assert.Equal([string.Empty, Basic], feed.RequestsTo(feed.ServiceIndexUrl("feed-a")).Select(request => Header(request) ?? string.Empty));
        Assert.Equal([string.Empty, Basic], feed.RequestsTo(feed.ServiceIndexUrl("feed-b")).Select(request => Header(request) ?? string.Empty));
        Assert.Equal([Basic], feed.RequestsTo(feed.FlatIndexUrl("feed-a", "A")).Select(Header));
        Assert.Equal([Basic], feed.RequestsTo(feed.ContentUrl("feed-b", "B", "1.0.0")).Select(Header));
        Assert.All(RequestsTo(feed, "api.nuget.org"), request => Assert.Null(Header(request)));
    }

    [Fact]
    public async Task T35_A_pair_rejected_by_one_closed_feed_is_not_spammed_at_it_and_the_others_continue()
    {
        using var directory = new CacheTestDirectory();
        var feed = ClosedFeeds();
        feed.OnGet(feed.ServiceIndexUrl("feed-b"), FakeResponse.Status(401));

        var report = await CollectorScenario.Collect(Requirements(), Options(directory.CacheRoot, feed));

        // Явно аутентифицированный источник: заголовок уходит сразу, повторный 401 — пара отклонена, новых попыток нет;
        // пакет B есть только в этом feed, поэтому решения нет — и это неполнота, а не «пакета нет».
        Assert.Equal(Basic, Header(Assert.Single(feed.RequestsTo(feed.ServiceIndexUrl("feed-b")))));
        Assert.Single(feed.RequestsTo(feed.ServiceIndexUrl("feed-b")));
        Assert.Equal(MetadataUnavailableReason.AuthenticationFailed, Assert.IsType<SourceState.Unavailable>(report.Sources[1].State).Reason);
        Assert.True(feed.WasRequested("feed-a", "A"));
        Assert.True(feed.WasRequested("nuget.org", "C"));
        Assert.Equal(SearchStatus.IncompleteMetadata, report.Result.Status);
        Assert.Equal("AuthenticationFailed", Assert.Single(report.Failures, static failure => failure.Stage == CollectStage.ServiceIndex).Reason);
        CollectorScenario.AssertNoSecretsInCache(directory.TestRoot);
    }

    // ---- Контекст доступа ----

    [Fact]
    public async Task T35_Results_of_another_access_context_are_not_used_and_are_stored_apart()
    {
        using var directory = new CacheTestDirectory();
        var anonymousRoot = Path.Combine(directory.CacheRoot, "availability", "anonymous");
        var aliceRoot = Path.Combine(directory.CacheRoot, "availability", "user%3aalice");
        var first = new FakeV3Feed(FeedRepository());
        await CollectorScenario.Collect(Requirements(), CollectorScenario.Options(directory.CacheRoot, first, first.SourceConfigs, credentials: null, accessContext: null));
        var anonymousRecords = directory.TreeImage(anonymousRoot);

        // Те же feeds с учётными данными: они и не требуют пары, но результаты анонимного контекста не считаются
        // своими — каждая версия проверяется заново и хранится под своим идентификатором.
        var later = new FakeV3Feed(FeedRepository());
        var options = Options(directory.CacheRoot, later);
        var credentialed = await CollectorScenario.Collect(Requirements(), options);

        // Метаданные переиспользованы (только списки версий), все три проверки выполнены заново.
        Assert.Equal(new RequestCounts(3, 9, 3), credentialed.Requests);
        Assert.Equal(SearchStatus.Optimal, credentialed.Result.Status);
        Assert.Equal(anonymousRecords, directory.TreeImage(anonymousRoot));
        Assert.Equal(3, directory.FilesUnder(aliceRoot).Count);
        Assert.Equal(CollectorScenario.Alice, CollectorScenario.Open(directory.CacheRoot, options).GetAvailability(new SourcedPackageIdentity(FeedA, PackageId.Create("A"), One)).AccessContext);
    }

    // ---- Помощники: два закрытых feeds и публичный ----

    // A (feed-a) → B (feed-b); C — публичный nuget.org; корни A и C.
    private static Requirements Requirements() => TestRequirements.Roots(("A", "[1.0.0]"), ("C", "[1.0.0]")).Build();

    private static FixtureRepository FeedRepository() =>
        new SnapshotBuilder("net8.0")
            .Source("feed-a", "https://feed-a.example/v3/index.json")
            .Source("feed-b", "https://feed-b.example/v3/index.json")
            .Source(FixtureDefaults.NuGetOrg)
            .Package("A", p => p.From("feed-a", block => block.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)"))))
            .Package("B", p => p.From("feed-b", block => block.Version("1.0.0")))
            .Package("C", p => p.From(FixtureDefaults.NuGetOrg, block => block.Version("1.0.0")))
            .BuildRepository();

    // Оба закрытых feed требуют заголовок; каждый пакет живёт в своём источнике.
    private static FakeV3Feed ClosedFeeds()
    {
        var feed = new FakeV3Feed(FeedRepository());
        feed.RequireAuthentication("feed-a");
        feed.RequireAuthentication("feed-b");
        return feed;
    }

    private static IReadOnlyList<SourceConfig> AuthenticatedSources(FakeV3Feed feed) =>
        [.. feed.SourceConfigs.Select(source => source with { Authenticated = source.Name != FixtureDefaults.NuGetOrg })];

    private static CollectorOptions Options(string cacheRoot, FakeV3Feed feed) =>
        CollectorScenario.Options(cacheRoot, feed, AuthenticatedSources(feed), credentials: CollectorTest.Credentials(), accessContext: CollectorScenario.Alice);

    private static IReadOnlyList<HttpRequest> RequestsTo(FakeV3Feed feed, string host) =>
        [.. feed.Transport.Requests.Where(request => request.Uri.Host == host)];
}
