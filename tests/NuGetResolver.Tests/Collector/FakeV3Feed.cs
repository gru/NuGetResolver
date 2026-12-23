using System.Text;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Tests.Solver;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Как feed отдаёт registration: элементы страниц со встроенным <c>catalogEntry</c>, листы по <c>@id</c> или листы,
/// отсылающие к отдельному документу catalog entry. Коллектор обязан получить одни и те же метаданные при любой
/// раскладке.
/// </summary>
public enum RegistrationLayout
{
    /// <summary>Страница встроена в индекс, в каждом элементе — <c>catalogEntry</c>.</summary>
    InlineItems = 0,

    /// <summary>Индекс перечисляет страницы без элементов; страница отдаёт элементы без <c>catalogEntry</c>; лист
    /// содержит <c>catalogEntry</c> встроенным.</summary>
    LeafDocuments = 1,

    /// <summary>Как <see cref="LeafDocuments"/>, но лист отсылает к документу catalog entry по адресу.</summary>
    CatalogDocuments = 2,
}

/// <summary>
/// Имитация набора NuGet V3 feeds, построенная по синтетическому репозиторию (задача 4, этап 3): service index, flat
/// container, registration и байты <c>.nupkg</c> — со сценариями сбоев. Сам транспорт: запросы попадают в журнал
/// <see cref="Transport"/>, сценарии по адресу (<see cref="OnGet"/>) имеют приоритет над содержимым репозитория.
/// </summary>
/// <remarks>
/// <para>Адреса ресурсов источника строятся от его service index: <c>…/flat/</c> и <c>…/reg/</c>; для nuget.org —
/// настоящие базы <c>v3-flatcontainer</c> и <c>v3-registration5-gz-semver2</c>.</para>
/// <para>Содержимое репозитория читается как состояние feed: версии блока источника — список flat container (пустой
/// блок или блока нет — пакет в этом feed отсутствует, 404); состояние источника — ответ service index (доступен,
/// 403, 401, 503, 404); результат проверки версии — ответ на пробный GET содержимого (206 с байтами пакета, 403/404/410,
/// 503, HTML с HTTP 200, 401); <c>listed: false</c> — unlisted-версия, которую flat container перечисляет. Изменение
/// состояния feed между запусками — новый <see cref="FakeV3Feed"/> по другому репозиторию.</para>
/// <para>Ни сети, ни ожиданий: как и <see cref="FakeTransport"/>, отвечает на месте.</para>
/// </remarks>
internal sealed class FakeV3Feed : ITransport
{
    private const string JsonContentType = "application/json";

    private readonly FixtureRepository _repository;
    private readonly Dictionary<string, FeedSource> _sources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _authenticated = new(StringComparer.Ordinal);
    private readonly HashSet<(string Source, string Id, string Version)> _unregistered = [];

    public FakeV3Feed(FixtureRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        foreach (var entry in repository.Sources)
        {
            var url = entry.Source.Url.AbsoluteUri;
            var prefix = url[..(url.LastIndexOf('/') + 1)];
            var isNuGetOrg = url == SourceConfig.NuGetOrgUrl;
            _sources[entry.Source.Name] = new FeedSource(
                entry.Source,
                isNuGetOrg ? "https://api.nuget.org/v3-flatcontainer/" : prefix + "flat/",
                isNuGetOrg ? "https://api.nuget.org/v3-registration5-gz-semver2/" : prefix + "reg/");
        }

        Transport = new FakeTransport(Respond);
    }

    /// <summary>Журнал запросов и сценарии сбоев по адресу.</summary>
    public FakeTransport Transport { get; }

    /// <summary>Раскладка registration; по умолчанию элементы со встроенным <c>catalogEntry</c>.</summary>
    public RegistrationLayout Layout { get; set; } = RegistrationLayout.InlineItems;

    /// <summary>
    /// Форма каталога nuget.org: у версии без зависимостей поля <c>dependencyGroups</c> нет вовсе (поле в каталоге
    /// необязательное; у xunit.analyzers и xunit.abstractions 2.0.0 его нет). По умолчанию имитация, как и прочие
    /// feeds, отдаёт пустой массив.
    /// </summary>
    public bool OmitEmptyDependencyGroups { get; set; }

    /// <summary>Источники feed как настройки Collector'а (без аутентификации), в порядке приоритета репозитория.</summary>
    public IReadOnlyList<SourceConfig> SourceConfigs =>
        [.. _repository.Sources.Select(static entry => new SourceConfig(entry.Source.Name, entry.Source.Url, Authenticated: false))];

    /// <summary>Источник feed по имени — доменный <see cref="PackageSource"/> репозитория.</summary>
    public PackageSource Source(string name) => _sources[name].PackageSource;

    /// <summary>Задаёт очередь ответов на GET по адресу, заменяя содержимое репозитория; последний ответ повторяется.</summary>
    public void OnGet(string url, params Func<HttpResponse>[] steps) => Transport.OnGet(url, steps);

    /// <summary>Запросы к ресурсам источника без заголовка <c>Authorization</c> получают 401 — закрытый feed.</summary>
    public void RequireAuthentication(string sourceName)
    {
        if (!_authenticated.Add(sourceName))
        {
            throw new InvalidOperationException($"Источник «{sourceName}» уже помечен закрытым.");
        }
    }

    /// <summary>Версия, которую flat container перечисляет, но registration не отдаёт (404 на лист).</summary>
    public void WithoutRegistration(string sourceName, string id, string version) =>
        _unregistered.Add((sourceName, id.ToLowerInvariant(), Lower(PackageVersion.Parse(version))));

    /// <summary>Все запросы к feed в порядке отправки: «METHOD адрес».</summary>
    public IReadOnlyList<string> RequestLog => [.. Transport.Requests.Select(static request => request.Method.Method + " " + request.Uri.AbsoluteUri)];

    /// <summary>Адреса запросов к feed в порядке отправки.</summary>
    public IReadOnlyList<string> RequestUrls => [.. Transport.Requests.Select(static request => request.Uri.AbsoluteUri)];

    /// <summary>Число запросов к feed.</summary>
    public int Count => Transport.Requests.Count;

    /// <summary>Запросы по адресу.</summary>
    public IReadOnlyList<HttpRequest> RequestsTo(string url) => Transport.RequestsTo(url);

    /// <summary>Число запросов по адресу.</summary>
    public int RequestCount(string url) => Transport.RequestsTo(url).Count;

    /// <summary>Число запросов к ресурсам пакета в источнике.</summary>
    public int PackageRequestCount(string sourceName, string id) => PackageRequests(sourceName, id).Count;

    /// <summary>Запросы к ресурсам пакета в источнике: список версий, registration и содержимое.</summary>
    public IReadOnlyList<string> PackageRequests(string sourceName, string id)
    {
        var marker = "/" + id.ToLowerInvariant() + "/";
        return [.. RequestLog.Where(line => BelongsTo(line, sourceName) && line.Contains(marker, StringComparison.Ordinal))];
    }

    /// <summary>Был ли хоть один запрос к ресурсам пакета в источнике.</summary>
    public bool WasRequested(string sourceName, string id) => PackageRequests(sourceName, id).Count > 0;

    /// <summary>Был ли запрос к ресурсам версии пакета (registration или содержимое) в источнике.</summary>
    public bool WasRequested(string sourceName, string id, string version) =>
        PackageRequests(sourceName, id).Any(line => line.Contains("/" + Lower(PackageVersion.Parse(version)) + "/", StringComparison.Ordinal)
            || line.EndsWith("/" + Lower(PackageVersion.Parse(version)) + ".json", StringComparison.Ordinal));

    /// <summary>Был ли хоть один запрос к ресурсам пакета в любом источнике.</summary>
    public bool WasRequestedAnywhere(string id) => _sources.Keys.Any(name => WasRequested(name, id));

    /// <summary>Адрес service index источника.</summary>
    public string ServiceIndexUrl(string sourceName) => _sources[sourceName].PackageSource.Url.AbsoluteUri;

    /// <summary>Адрес списка версий: <c>{flat}/{id}/index.json</c>.</summary>
    public string FlatIndexUrl(string sourceName, string id) => _sources[sourceName].Flat + id.ToLowerInvariant() + "/index.json";

    /// <summary>Адрес содержимого версии: <c>{flat}/{id}/{version}/{id}.{version}.nupkg</c>.</summary>
    public string ContentUrl(string sourceName, string id, string version) =>
        $"{_sources[sourceName].Flat}{id.ToLowerInvariant()}/{Lower(PackageVersion.Parse(version))}/{ContentFile(id, version)}";

    /// <summary>Адрес registration index: <c>{reg}/{id}/index.json</c>.</summary>
    public string RegistrationIndexUrl(string sourceName, string id) => _sources[sourceName].Registration + id.ToLowerInvariant() + "/index.json";

    /// <summary>Адрес листа версии: <c>{reg}/{id}/{version}.json</c>.</summary>
    public string LeafUrl(string sourceName, string id, string version) =>
        _sources[sourceName].Registration + id.ToLowerInvariant() + "/" + Lower(PackageVersion.Parse(version)) + ".json";

    /// <summary>Адрес документа catalog entry: <c>{reg}/catalog/{id}/{version}.json</c>.</summary>
    public string CatalogEntryUrl(string sourceName, string id, string version) =>
        _sources[sourceName].Registration + "catalog/" + id.ToLowerInvariant() + "/" + Lower(PackageVersion.Parse(version)) + ".json";

    /// <summary>Адрес страницы registration: <c>{reg}/{id}/page/{lower}/{upper}.json</c> — по первому и последнему
    /// перечисленным версиям пакета.</summary>
    public string PageUrl(string sourceName, string id)
    {
        var block = BlockOf(FindPackage(id.ToLowerInvariant()), sourceName);
        Assert.NotNull(block);
        return PageUrl(_sources[sourceName], id.ToLowerInvariant(), block!);
    }

    /// <inheritdoc />
    public Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken) =>
        Transport.SendAsync(request, cancellationToken);

    private HttpResponse Respond(HttpRequest request)
    {
        if (request.Method != HttpMethod.Get)
        {
            return new HttpResponse(405, new Dictionary<string, string>(), new MemoryStream([]));
        }

        if (!TryLocate(request.Uri.AbsoluteUri, out var source, out var resource, out var rest))
        {
            return NotFound();
        }

        if (_authenticated.Contains(source.PackageSource.Name) && !request.HasHeader(RequestAuthenticator.AuthorizationHeader))
        {
            return new HttpResponse(401, new Dictionary<string, string> { ["www-authenticate"] = "Basic realm=\"feed\"" }, new MemoryStream([]));
        }

        return resource switch
        {
            Resource.ServiceIndex => ServiceIndexOf(source),
            Resource.FlatIndex => FlatIndexOf(source, rest),
            Resource.Content => ContentOf(source, rest),
            _ => RegistrationOf(source, rest),
        };
    }

    // ---- Service index ----

    // Состояние источника репозитория — ответ service index: недоступный источник отвечает своей причиной.
    private HttpResponse ServiceIndexOf(FeedSource source)
    {
        var state = _repository.Sources.First(entry => entry.Source.Name == source.PackageSource.Name).State;
        var status = state switch
        {
            SourceState.Unavailable { Reason: MetadataUnavailableReason.SourceAccessDenied } => 403,
            SourceState.Unavailable { Reason: MetadataUnavailableReason.AuthenticationFailed } => 401,
            SourceState.Unavailable { Reason: MetadataUnavailableReason.TemporaryFailure } => 503,
            SourceState.Unavailable { Reason: MetadataUnavailableReason.SourceError } => 404,
            _ => 200,
        };
        if (status != 200)
        {
            return new HttpResponse(status, new Dictionary<string, string>(), new MemoryStream([]));
        }

        return Json(JsonSerializer.Serialize(new
        {
            version = "3.0.0",
            resources = new object[]
            {
                new Dictionary<string, string> { ["@id"] = source.Flat, ["@type"] = "PackageBaseAddress/Versioned" },
                new Dictionary<string, string> { ["@id"] = source.Registration, ["@type"] = "RegistrationsBaseUrl/Versioned" },
            },
        }));
    }

    // ---- Flat container ----

    // Адрес списка версий — «{id}/index.json»; путь приходит без базы flat container.
    private HttpResponse FlatIndexOf(FeedSource source, string path)
    {
        var lowerId = path.EndsWith("/index.json", StringComparison.Ordinal) ? path[..^"/index.json".Length] : path;
        var block = BlockOf(FindPackage(lowerId), source.PackageSource.Name);
        if (block is null || block.Versions.Count == 0)
        {
            // Пакета в этом feed нет — подтверждённое отсутствие.
            return NotFound();
        }

        return Json(JsonSerializer.Serialize(new { versions = block.Versions.Select(static entry => Lower(entry.Version)).ToArray() }));
    }

    // Результат проверки версии репозитория — ответ содержимого: что отдал бы feed на пробный GET.
    private HttpResponse ContentOf(FeedSource source, string path)
    {
        var parts = path.Split('/');
        if (parts.Length != 3 || !TryFindVersion(source.PackageSource.Name, parts[0], parts[1], out var entry))
        {
            return NotFound();
        }

        return ContentResponse(entry!.Availability)();
    }

    /// <summary>Ответ содержимого по результату проверки: как feed ведёт себя с этой версией.</summary>
    public static Func<HttpResponse> ContentResponse(DownloadAvailability availability) => availability switch
    {
        { Status: AvailabilityStatus.Available } confirmed => FakeResponse.Package(confirmed.HttpStatus ?? 206),
        { Status: AvailabilityStatus.Unavailable } unavailable => FakeResponse.Status(unavailable.HttpStatus ?? 404),
        { Reason: AvailabilityReason.TemporaryFailure } => FakeResponse.Status(503),
        { Reason: AvailabilityReason.ProtocolError } => FakeResponse.Html(),
        { Reason: AvailabilityReason.AuthenticationFailed } => FakeResponse.Status(401),

        // NotChecked и остальные причины описывают состояние кеша, а не feed: содержимое отдаётся.
        _ => FakeResponse.Package(206),
    };

    // ---- Registration ----

    private HttpResponse RegistrationOf(FeedSource source, string path)
    {
        if (path.StartsWith("catalog/", StringComparison.Ordinal))
        {
            // Документ catalog entry: «catalog/{id}/{version}.json» — отдельное дерево, не пакет.
            return CatalogDocumentOf(source, path["catalog/".Length..]);
        }

        var slash = path.IndexOf('/');
        var lowerId = slash < 0 ? path : path[..slash];
        var kind = slash < 0 ? string.Empty : path[(slash + 1)..];
        var package = FindPackage(lowerId);
        var block = BlockOf(package, source.PackageSource.Name);
        if (slash < 0 || package is null || block is null || block.Versions.Count == 0)
        {
            // Registration пакета отсутствует: пакета нет в feed, хотя список версий мог остаться.
            return NotFound();
        }

        if (kind == "index.json")
        {
            return RegistrationIndexOf(source, lowerId, package, block);
        }

        if (kind.StartsWith("page/", StringComparison.Ordinal))
        {
            return Page(source, lowerId, package, block);
        }


        if (!kind.EndsWith(".json", StringComparison.Ordinal)
            || !TryFindVersion(source.PackageSource.Name, lowerId, kind[..^".json".Length], out var leaf)
            || !IsRegistered(source.PackageSource.Name, lowerId, leaf!))
        {
            return NotFound();
        }

        return Leaf(source, lowerId, package, leaf!, block);
    }

    private HttpResponse CatalogDocumentOf(FeedSource source, string path)
    {
        var slash = path.IndexOf('/');
        if (slash < 0)
        {
            return NotFound();
        }

        var lowerId = path[..slash];
        var name = path[(slash + 1)..];
        var package = FindPackage(lowerId);
        return package is not null
            && name.EndsWith(".json", StringComparison.Ordinal)
            && TryFindVersion(source.PackageSource.Name, lowerId, name[..^".json".Length], out var entry)
            && IsRegistered(source.PackageSource.Name, lowerId, entry!)
                ? Json(JsonSerializer.Serialize(CatalogEntry(entry!, package, source, lowerId)))
                : NotFound();
    }

    private HttpResponse RegistrationIndexOf(FeedSource source, string lowerId, FixturePackageEntry package, FixtureSourceBlock block)
    {
        var page = new Dictionary<string, object>
        {
            ["@id"] = PageUrl(source, lowerId, block),
            ["lower"] = Lower(block.Versions[0].Version),
            ["upper"] = Lower(block.Versions[^1].Version),
        };
        if (Layout == RegistrationLayout.InlineItems)
        {
            page["items"] = Items(source, lowerId, package, inlineEntry: true);
        }

        return Json(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["@id"] = source.Registration + lowerId + "/index.json",
            ["items"] = new object[] { page },
        }));
    }

    private HttpResponse Page(FeedSource source, string lowerId, FixturePackageEntry package, FixtureSourceBlock block) =>
        Json(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["@id"] = PageUrl(source, lowerId, block),
            ["lower"] = Lower(block.Versions[0].Version),
            ["upper"] = Lower(block.Versions[^1].Version),
            ["items"] = Items(source, lowerId, package, inlineEntry: false),
        }));

    private object[] Items(FeedSource source, string lowerId, FixturePackageEntry package, bool inlineEntry)
    {
        var block = package.Blocks.First(candidate => candidate.Source.Name == source.PackageSource.Name);
        return [.. block.Versions
            .Where(entry => IsRegistered(source.PackageSource.Name, lowerId, entry))
            .Select(entry => Item(source, lowerId, entry, package, block, inlineEntry))];
    }

    private Dictionary<string, object> Item(FeedSource source, string lowerId, FixtureVersionEntry entry, FixturePackageEntry package, FixtureSourceBlock block, bool inlineEntry)
    {
        var item = new Dictionary<string, object>
        {
            ["@id"] = source.Registration + lowerId + "/" + Lower(entry.Version) + ".json",
            ["packageContent"] = ContentUrl(source.PackageSource.Name, lowerId, entry.Version.ToNormalizedString()),
            ["registration"] = PageUrl(source, lowerId, block),
        };
        if (inlineEntry)
        {
            item["catalogEntry"] = CatalogEntry(entry, package, source, lowerId);
        }

        return item;
    }

    private HttpResponse Leaf(FeedSource source, string lowerId, FixturePackageEntry package, FixtureVersionEntry entry, FixtureSourceBlock block)
    {
        var leaf = new Dictionary<string, object>
        {
            ["@id"] = source.Registration + lowerId + "/" + Lower(entry.Version) + ".json",
            ["packageContent"] = ContentUrl(source.PackageSource.Name, lowerId, entry.Version.ToNormalizedString()),
            ["registration"] = PageUrl(source, lowerId, block),
        };

        // Лист, отсылающий к документу catalog entry, отдаёт адрес строкой; иначе запись встроена.
        leaf["catalogEntry"] = Layout == RegistrationLayout.CatalogDocuments
            ? source.Registration + "catalog/" + lowerId + "/" + Lower(entry.Version) + ".json"
            : CatalogEntry(entry, package, source, lowerId);
        return Json(JsonSerializer.Serialize(leaf));
    }

    /// <summary>
    /// <c>catalogEntry</c> версии: зависимости — по группам репозитория (неизвестные группы — без <c>dependencyGroups</c>;
    /// без групп — пустой массив, а в форме nuget.org — без поля),
    /// <c>listed: false</c> — у unlisted-версии.
    /// </summary>
    private Dictionary<string, object> CatalogEntry(FixtureVersionEntry entry, FixturePackageEntry package, FeedSource source, string lowerId)
    {
        var document = new Dictionary<string, object>
        {
            ["@id"] = source.Registration + "catalog/" + lowerId + "/" + Lower(entry.Version) + ".json",
            ["@type"] = "PackageDetails",
            ["id"] = package.Id.Value,
            ["version"] = entry.Version.ToNormalizedString(),
        };

        if (entry.Metadata is not PackageVersionMetadataState.Found found)
        {
            return document;
        }

        var metadata = found.Metadata;
        if (metadata.Listed == ListedStatus.Unlisted)
        {
            document["listed"] = false;
        }

        if (metadata.ContentHash is { } hash && hash.StartsWith("sha512-", StringComparison.OrdinalIgnoreCase))
        {
            document["packageHash"] = hash["sha512-".Length..];
            document["packageHashAlgorithm"] = "SHA512";
        }

        if (metadata.DependencyGroups is DependencyGroupSet.Known known && (known.Groups.Count > 0 || !OmitEmptyDependencyGroups))
        {
            document["dependencyGroups"] = known.Groups.Select(Group).ToArray();
        }

        return document;
    }

    private static Dictionary<string, object> Group(DependencyGroup group)
    {
        var document = new Dictionary<string, object> { ["dependencies"] = group.Dependencies.Select(Dependency).ToArray() };
        if (group.FrameworkName is { } name)
        {
            document["targetFramework"] = name;
        }

        return document;
    }

    private static Dictionary<string, string> Dependency(PackageDependency dependency) => new()
    {
        ["id"] = dependency.Id.Value,
        ["range"] = dependency.Range.IsAll ? "*" : dependency.Range.ToString(),
    };

    // ---- Поиск по адресам и репозиторию ----

    private bool TryLocate(string url, out FeedSource source, out Resource resource, out string rest)
    {
        foreach (var candidate in _sources.Values)
        {
            if (url == candidate.PackageSource.Url.AbsoluteUri)
            {
                (source, resource, rest) = (candidate, Resource.ServiceIndex, string.Empty);
                return true;
            }

            if (url.StartsWith(candidate.Flat, StringComparison.Ordinal))
            {
                var isIndex = url.EndsWith("/index.json", StringComparison.Ordinal);
                (source, resource, rest) = (candidate, isIndex ? Resource.FlatIndex : Resource.Content, url[candidate.Flat.Length..]);
                return true;
            }

            if (url.StartsWith(candidate.Registration, StringComparison.Ordinal))
            {
                (source, resource, rest) = (candidate, Resource.Registration, url[candidate.Registration.Length..]);
                return true;
            }
        }

        (source, resource, rest) = (null!, Resource.ServiceIndex, string.Empty);
        return false;
    }

    private bool BelongsTo(string line, string sourceName)
    {
        var source = _sources[sourceName];
        var url = line[(line.IndexOf(' ') + 1)..];
        return url == source.PackageSource.Url.AbsoluteUri
            || url.StartsWith(source.Flat, StringComparison.Ordinal)
            || url.StartsWith(source.Registration, StringComparison.Ordinal);
    }

    private bool IsRegistered(string sourceName, string lowerId, FixtureVersionEntry entry) =>
        !_unregistered.Contains((sourceName, lowerId, Lower(entry.Version)));

    private FixturePackageEntry? FindPackage(string lowerId) =>
        _repository.Packages.FirstOrDefault(candidate => string.Equals(candidate.Id.Value, lowerId, StringComparison.OrdinalIgnoreCase));

    private FixtureSourceBlock? BlockOf(FixturePackageEntry? package, string sourceName) =>
        package?.Blocks.FirstOrDefault(block => block.Source.Name == sourceName);

    private bool TryFindVersion(string sourceName, string lowerId, string lowerVersion, [NotNullWhen(true)] out FixtureVersionEntry? entry)
    {
        entry = null;
        if (BlockOf(FindPackage(lowerId), sourceName) is not { } block || !PackageVersion.TryParse(lowerVersion, out var version))
        {
            return false;
        }

        entry = block.Versions.FirstOrDefault(candidate => candidate.Version.Equals(version));
        return entry is not null;
    }

    private static string PageUrl(FeedSource source, string lowerId, FixtureSourceBlock block) =>
        source.Registration + lowerId + "/page/" + Lower(block.Versions[0].Version) + "/" + Lower(block.Versions[^1].Version) + ".json";

    private static string ContentFile(string id, string version) =>
        id.ToLowerInvariant() + "." + Lower(PackageVersion.Parse(version)) + ".nupkg";

    private static string Lower(PackageVersion version) => version.ToNormalizedString().ToLowerInvariant();

    private static HttpResponse Json(string json) =>
        new(200, new Dictionary<string, string> { ["content-type"] = JsonContentType }, new TrackingStream(Encoding.UTF8.GetBytes(json)));

    private static HttpResponse NotFound() => new(404, new Dictionary<string, string>(), new MemoryStream([]));

    private enum Resource
    {
        ServiceIndex,
        FlatIndex,
        Content,
        Registration,
    }

    private sealed record FeedSource(PackageSource PackageSource, string Flat, string Registration);
}
