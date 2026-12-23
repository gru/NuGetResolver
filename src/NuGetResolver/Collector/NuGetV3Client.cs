using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Collector;

/// <summary>
/// Нужные клиенту ресурсы service index источника V3 (задача 4, этап 2): адреса flat container и registration.
/// </summary>
public sealed record NuGetV3ServiceIndex
{
    internal NuGetV3ServiceIndex(Uri packageBaseAddress, Uri registrationsBaseUrl)
    {
        PackageBaseAddress = packageBaseAddress;
        RegistrationsBaseUrl = registrationsBaseUrl;
    }

    /// <summary>База flat container — адрес со завершающей косой чертой.</summary>
    public Uri PackageBaseAddress { get; }

    /// <summary>База registration — адрес со завершающей косой чертой.</summary>
    public Uri RegistrationsBaseUrl { get; }
}

/// <summary>Результат запроса service index источника: получен либо источник недоступен с итогом обмена.</summary>
public abstract record ServiceIndexResult
{
    private ServiceIndexResult()
    {
    }

    /// <summary>Service index получен.</summary>
    public sealed record Available : ServiceIndexResult
    {
        /// <summary>Создаёт результат с полученным service index.</summary>
        public Available(NuGetV3ServiceIndex index)
        {
            Index = index ?? throw new ArgumentNullException(nameof(index));
        }

        /// <summary>Ресурсы источника.</summary>
        public NuGetV3ServiceIndex Index { get; }
    }

    /// <summary>Источник недоступен: 403, 404, 401, временный сбой, ошибка протокола.</summary>
    public sealed record Unavailable : ServiceIndexResult
    {
        /// <summary>Создаёт результат с итогом неудачного обмена.</summary>
        /// <exception cref="ArgumentException">Итог относится не к service index.</exception>
        public Unavailable(HttpFailure failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            if (failure.Endpoint != HttpEndpointKind.ServiceIndex)
            {
                throw new ArgumentException("Итог обмена должен относиться к service index.", nameof(failure));
            }

            Failure = failure;
        }

        /// <summary>Итог обмена: вердикт, попытки, статус и безопасная деталь.</summary>
        public HttpFailure Failure { get; }
    }

    /// <summary>Состояние источника для записи в кеш: доступен либо недоступен с причиной метаданных.</summary>
    public SourceState ToSourceState() => this switch
    {
        Available => SourceState.IsAvailable(),
        Unavailable unavailable => unavailable.Failure.ToSourceState(),
        _ => throw new InvalidOperationException("Неизвестное состояние service index."),
    };
}

/// <summary>Результат запроса списка версий (flat container).</summary>
public abstract record VersionIndexResult
{
    private VersionIndexResult()
    {
    }

    /// <summary>Список версий получен: перечисленные версии, уникальные, по возрастанию (пустой — пакет без версий).</summary>
    public sealed record Found : VersionIndexResult
    {
        /// <summary>Создаёт результат со списком версий.</summary>
        public Found(IReadOnlyList<PackageVersion> versions)
        {
            ArgumentNullException.ThrowIfNull(versions);
            Versions = [.. versions];
        }

        /// <summary>Версии пакета в feed.</summary>
        public IReadOnlyList<PackageVersion> Versions { get; }
    }

    /// <summary>Список не получен. <see cref="HttpVerdict.Unavailable"/> (<c>NotFound</c>/<c>Forbidden</c>) означает
    /// подтверждённое отсутствие пакета либо его недоступность в этом feed; итог с типом endpoint
    /// <see cref="HttpEndpointKind.ServiceIndex"/> — источник недоступен и список даже не запрашивался.</summary>
    public sealed record Failed : VersionIndexResult
    {
        /// <summary>Создаёт результат с итогом неудачного обмена.</summary>
        /// <exception cref="ArgumentException">Итог относится не к метаданным пакета и не к service index.</exception>
        public Failed(HttpFailure failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            if (failure.Endpoint is not (HttpEndpointKind.PackageMetadata or HttpEndpointKind.ServiceIndex))
            {
                throw new ArgumentException("Итог обмена должен относиться к метаданным пакета или к service index.", nameof(failure));
            }

            Failure = failure;
        }

        /// <summary>Итог обмена.</summary>
        public HttpFailure Failure { get; }
    }
}

/// <summary>Результат запроса метаданных версии (registration).</summary>
public abstract record VersionMetadataResult
{
    private VersionMetadataResult()
    {
    }

    /// <summary>Метаданные версии получены.</summary>
    public sealed record Found : VersionMetadataResult
    {
        /// <summary>Создаёт результат с метаданными.</summary>
        public Found(PackageVersionMetadata metadata)
        {
            Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        }

        /// <summary>Метаданные версии: dependency groups по всем TFM, listed-статус, хеш содержимого.</summary>
        public PackageVersionMetadata Metadata { get; }
    }

    /// <summary>Метаданные не получены; <see cref="HttpVerdict.Unavailable"/> (<c>NotFound</c>/<c>Forbidden</c>) означает,
    /// что feed не предоставляет ресурс этой версии; итог с типом endpoint <see cref="HttpEndpointKind.ServiceIndex"/> —
    /// источник недоступен и метаданные даже не запрашивались.</summary>
    public sealed record Failed : VersionMetadataResult
    {
        /// <summary>Создаёт результат с итогом неудачного обмена.</summary>
        /// <exception cref="ArgumentException">Итог относится не к метаданным пакета и не к service index.</exception>
        public Failed(HttpFailure failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            if (failure.Endpoint is not (HttpEndpointKind.PackageMetadata or HttpEndpointKind.ServiceIndex))
            {
                throw new ArgumentException("Итог обмена должен относиться к метаданным пакета или к service index.", nameof(failure));
            }

            Failure = failure;
        }

        /// <summary>Итог обмена.</summary>
        public HttpFailure Failure { get; }
    }
}

/// <summary>
/// Небольшой клиент NuGet V3 (задача 4, этап 2; задача 4, решение 2): service index, flat container и registration.
/// Ходит в сеть только через <see cref="ITransport"/>; redirect, credentials и повторы — общие правила исполнителя
/// запроса.
/// </summary>
/// <remarks>
/// <para>Ресурсы берутся из service index: <c>PackageBaseAddress/Versioned</c>, иначе <c>PackageBaseAddress/3.0.0</c>;
/// <c>RegistrationsBaseUrl/Versioned</c>, иначе старшая из <c>/3.6.0</c>, <c>/3.4.0</c>, <c>/3.0.0-beta</c>. Service
/// index запоминается на время жизни клиента: <see cref="GetVersionIndexAsync"/> и <see cref="GetVersionMetadataAsync"/>
/// не запрашивают его повторно.</para>
/// <para>Адреса flat container: <c>{base}/{id}/index.json</c> и <c>{base}/{id}/{version}/{id}.{version}.nupkg</c> —
/// всё в нижнем регистре, версия нормализованная. Registration: index со <c>items[]</c> (страницы с <c>lower</c> и
/// <c>upper</c>), страница со <c>items[]</c>, встроенный <c>catalogEntry</c> либо лист по <c>@id</c>. Ответ
/// <c>registration5-gz-*</c> — gzip-байты без <c>Content-Encoding</c> — раскрывается по сигнатуре.</para>
/// <para>Некорректный ответ — итог <see cref="HttpVerdict.ProtocolError"/>, а не исключение. Assets на настоящих feeds
/// неизвестны: в метаданных всегда <see cref="PackageAssets.Unknown"/>. Отсутствующие или null <c>dependencyGroups</c> —
/// подтверждённое отсутствие зависимостей (<see cref="DependencyGroupSet.NoDependencies"/>) — так читает каталог сам
/// NuGet: поле необязательное, и его нет у пакетов без зависимостей; в группе пустой или отсутствующий
/// <c>targetFramework</c> — группа <c>any</c>, отсутствующие <c>dependencies</c> — пустая группа; <c>listed</c>
/// отсутствует — <see cref="ListedStatus.Listed"/>.</para>
/// </remarks>
public sealed class NuGetV3Client
{
    /// <summary>Типы ресурса flat container в порядке предпочтения.</summary>
    public static readonly IReadOnlyList<string> FlatContainerTypes = ["PackageBaseAddress/Versioned", "PackageBaseAddress/3.0.0"];

    /// <summary>Типы ресурса registration в порядке предпочтения.</summary>
    public static readonly IReadOnlyList<string> RegistrationTypes =
        ["RegistrationsBaseUrl/Versioned", "RegistrationsBaseUrl/3.6.0", "RegistrationsBaseUrl/3.4.0", "RegistrationsBaseUrl/3.0.0-beta"];

    /// <summary>Заголовки запроса JSON-документа.</summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> DocumentHeaders = [new("accept", "application/json")];

    private readonly HttpCallRunner _runner;
    private readonly Func<DateTimeOffset> _now;
    private readonly ConcurrentDictionary<PackageSource, ServiceIndexResult> _serviceIndexes = new();
    private readonly ConcurrentDictionary<SourcedPackageIdentity, Uri> _packageContent = new();

    /// <summary>
    /// Создаёт клиента.
    /// </summary>
    /// <param name="transport">Транспорт — единственный канал в сеть.</param>
    /// <param name="authenticator">Решает, передавать ли <c>Authorization</c>.</param>
    /// <param name="retryPolicy">Политика повторов; его часы по умолчанию дают и время получения метаданных.</param>
    /// <param name="now">Часы времени получения (<c>RetrievedAt</c>) или <see langword="null"/> — часы политики.</param>
    public NuGetV3Client(ITransport transport, RequestAuthenticator authenticator, RetryPolicy retryPolicy, Func<DateTimeOffset>? now = null)
        : this(transport, authenticator, retryPolicy, now, log: null)
    {
    }

    // То же с приёмником журнала попыток — для Collector'а, который ведёт журнал всего сбора.
    internal NuGetV3Client(ITransport transport, RequestAuthenticator authenticator, RetryPolicy retryPolicy, Func<DateTimeOffset>? now, Action<CollectLogEntry>? log)
    {
        ArgumentNullException.ThrowIfNull(retryPolicy);
        _runner = new HttpCallRunner(transport, authenticator, retryPolicy, log);
        _now = now ?? retryPolicy.Now;
    }

    /// <summary>Адрес списка версий flat container: <c>{base}/{id}/index.json</c> — ID один раз, в нижнем регистре
    /// (так устроен ресурс PackageBaseAddress: например, <c>https://api.nuget.org/v3-flatcontainer/serilog/index.json</c>).</summary>
    /// <exception cref="ArgumentException">База — не абсолютный http(s)-адрес либо содержит userinfo.</exception>
    public static Uri CreateFlatContainerIndexUri(Uri packageBaseAddress, PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var lower = Lower(id.Value);
        return Combine(packageBaseAddress, lower, "index.json");
    }

    /// <summary>Адрес содержимого flat container: <c>{base}/{id}/{version}/{id}.{version}.nupkg</c> — всё в нижнем
    /// регистре, версия нормализованная.</summary>
    /// <exception cref="ArgumentException">База — не абсолютный http(s)-адрес либо содержит userinfo.</exception>
    public static Uri CreateFlatContainerPackageUri(Uri packageBaseAddress, SourcedPackageIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var lower = Lower(identity.Id.Value);
        var version = Lower(identity.Version.ToNormalizedString());
        return Combine(packageBaseAddress, lower, version, $"{lower}.{version}.nupkg");
    }

    /// <summary>Адрес registration index: <c>{base}/{id}/index.json</c>, ID в нижнем регистре.</summary>
    /// <exception cref="ArgumentException">База — не абсолютный http(s)-адрес либо содержит userinfo.</exception>
    public static Uri CreateRegistrationIndexUri(Uri registrationsBaseUrl, PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Combine(registrationsBaseUrl, Lower(id.Value), "index.json");
    }

    /// <summary>
    /// Получает service index источника. Результат запоминается на время жизни клиента: повторные вызовы и
    /// остальные методы клиента используют его, а не запрашивают заново.
    /// </summary>
    /// <remarks>Недоступность — не исключение: <see cref="ServiceIndexResult.Unavailable"/> с итогом обмена,
    /// <see cref="ServiceIndexResult.ToSourceState"/> даёт состояние для записи в кеш.</remarks>
    public async Task<ServiceIndexResult> GetServiceIndexAsync(PackageSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_serviceIndexes.TryGetValue(source, out var cached))
        {
            return cached;
        }

        var result = await FetchServiceIndexAsync(source, cancellationToken).ConfigureAwait(false);
        _serviceIndexes[source] = result;
        return result;
    }

    /// <summary>
    /// Получает список версий пакета из flat container. 404 — подтверждённое отсутствие пакета в feed
    /// (<see cref="HttpVerdict.Unavailable"/> с <see cref="AvailabilityReason.NotFound"/>), а не ошибка источника.
    /// </summary>
    public async Task<VersionIndexResult> GetVersionIndexAsync(PackageSource source, PackageId id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(id);

        var index = await GetServiceIndexAsync(source, cancellationToken).ConfigureAwait(false);
        if (index is not ServiceIndexResult.Available available)
        {
            return new VersionIndexResult.Failed(((ServiceIndexResult.Unavailable)index).Failure);
        }

        var uri = CreateFlatContainerIndexUri(available.Index.PackageBaseAddress, id);
        var call = await SendDocumentAsync(uri, HttpEndpointKind.PackageMetadata, cancellationToken).ConfigureAwait(false);
        if (!call.Succeeded)
        {
            return new VersionIndexResult.Failed(call.Failure!);
        }

        try
        {
            using var document = V3Documents.Parse(call.Value);
            return new VersionIndexResult.Found(V3Documents.ParseVersionList(document.RootElement));
        }
        catch (InvalidResponseException invalid)
        {
            return new VersionIndexResult.Failed(
                new HttpFailure(new HttpVerdict.ProtocolError(), HttpEndpointKind.PackageMetadata, uri, call.Sends, call.StatusCode, invalid.Message));
        }
    }

    /// <summary>
    /// Получает метаданные версии из registration: dependency groups по всем TFM, listed-статус, хеш содержимого.
    /// </summary>
    /// <remarks>Версия, отсутствующая в registration (в том числе между <c>lower</c> и <c>upper</c> страниц), —
    /// <see cref="HttpVerdict.Unavailable"/> с <see cref="AvailabilityReason.NotFound"/>: feed её не предоставляет.
    /// Адрес содержимого версии (<c>packageContent</c>), если он получен, запоминается для
    /// <see cref="CreatePackageContentUri"/>.</remarks>
    /// <exception cref="ArgumentException">Источник <paramref name="identity"/> не совпадает с <paramref name="source"/>.</exception>
    public async Task<VersionMetadataResult> GetVersionMetadataAsync(PackageSource source, SourcedPackageIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(identity);
        if (!identity.Source.Equals(source))
        {
            throw new ArgumentException("Источник версии должен совпадать с источником запроса.", nameof(identity));
        }

        var index = await GetServiceIndexAsync(source, cancellationToken).ConfigureAwait(false);
        if (index is not ServiceIndexResult.Available available)
        {
            return new VersionMetadataResult.Failed(((ServiceIndexResult.Unavailable)index).Failure);
        }

        return await FetchMetadataAsync(identity, available.Index, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Адрес содержимого версии: <c>packageContent</c> из registration, если метаданные уже получены, иначе адрес
    /// flat container.
    /// </summary>
    /// <exception cref="ArgumentException">Источник <paramref name="identity"/> не совпадает с <paramref name="source"/>.</exception>
    /// <exception cref="InvalidOperationException">Service index источника ещё не получен (или недоступен): сначала
    /// вызывается <see cref="GetServiceIndexAsync"/>.</exception>
    /// <exception cref="OperationCanceledException">Запрос отменён.</exception>
    public Uri CreatePackageContentUri(PackageSource source, SourcedPackageIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(identity);
        cancellationToken.ThrowIfCancellationRequested();
        if (!identity.Source.Equals(source))
        {
            throw new ArgumentException("Источник версии должен совпадать с источником запроса.", nameof(identity));
        }

        if (_packageContent.TryGetValue(identity, out var fromRegistration))
        {
            return fromRegistration;
        }

        if (!_serviceIndexes.TryGetValue(source, out var index) || index is not ServiceIndexResult.Available available)
        {
            throw new InvalidOperationException(
                $"Адрес содержимого строится по service index источника «{source.Name}» — сначала получите его вызовом GetServiceIndexAsync.");
        }

        return CreateFlatContainerPackageUri(available.Index.PackageBaseAddress, identity);
    }

    private async Task<ServiceIndexResult> FetchServiceIndexAsync(PackageSource source, CancellationToken cancellationToken)
    {
        var uri = source.Url;
        var call = await SendDocumentAsync(uri, HttpEndpointKind.ServiceIndex, cancellationToken).ConfigureAwait(false);
        if (!call.Succeeded)
        {
            return new ServiceIndexResult.Unavailable(call.Failure!);
        }

        try
        {
            using var document = V3Documents.Parse(call.Value);
            return new ServiceIndexResult.Available(V3Documents.ParseServiceIndex(document.RootElement));
        }
        catch (InvalidResponseException invalid)
        {
            return new ServiceIndexResult.Unavailable(
                new HttpFailure(new HttpVerdict.ProtocolError(), HttpEndpointKind.ServiceIndex, uri, call.Sends, call.StatusCode, invalid.Message));
        }
    }

    private Task<HttpCallResult<byte[]>> SendDocumentAsync(Uri uri, HttpEndpointKind endpoint, CancellationToken cancellationToken) =>
        _runner.SendAsync(uri, DocumentHeaders, endpoint, allowPlainGet: false, ReadDocumentAsync, cancellationToken);

    private async Task<VersionMetadataResult> FetchMetadataAsync(SourcedPackageIdentity identity, NuGetV3ServiceIndex index, CancellationToken cancellationToken)
    {
        var context = new FetchContext(this);
        try
        {
            var indexCall = await context.SendAsync(CreateRegistrationIndexUri(index.RegistrationsBaseUrl, identity.Id), cancellationToken).ConfigureAwait(false);
            if (!indexCall.Succeeded)
            {
                return new VersionMetadataResult.Failed(indexCall.Failure!);
            }

            foreach (var page in V3Documents.SelectPages(context.Parse(indexCall.Value), identity.Version))
            {
                if (!V3Documents.TryGetItems(page, out var items))
                {
                    // Страница без встроенных items запрашивается по @id.
                    var pageCall = await context.SendAsync(V3Documents.RequireHttpUri(page, "@id"), cancellationToken).ConfigureAwait(false);
                    if (!pageCall.Succeeded)
                    {
                        return new VersionMetadataResult.Failed(pageCall.Failure!);
                    }

                    items = V3Documents.ItemsOf(context.Parse(pageCall.Value));
                }

                if (V3Documents.FindRegistrationItem(items, identity.Version) is not { } item)
                {
                    continue;
                }

                return await ReadRegistrationItemAsync(item, identity, context, cancellationToken).ConfigureAwait(false);
            }

            return new VersionMetadataResult.Failed(
                context.Failure(new HttpVerdict.Unavailable(AvailabilityReason.NotFound), "версии нет в registration"));
        }
        catch (InvalidResponseException invalid)
        {
            return new VersionMetadataResult.Failed(context.Failure(new HttpVerdict.ProtocolError(), invalid.Message));
        }
        finally
        {
            context.DisposeDocuments();
        }
    }

    private async Task<VersionMetadataResult> ReadRegistrationItemAsync(JsonElement item, SourcedPackageIdentity identity, FetchContext context, CancellationToken cancellationToken)
    {
        var packageContent = V3Documents.OptionalHttpUri(item, "packageContent");
        bool? leafListed = null;
        JsonElement entry;
        if (item.TryGetProperty("catalogEntry", out var inline) && inline.ValueKind == JsonValueKind.Object)
        {
            entry = inline;
        }
        else
        {
            // Встроенного catalogEntry нет — запрашивается лист по @id; лист может отослать к документу catalog entry.
            var leafCall = await context.SendAsync(V3Documents.RequireHttpUri(item, "@id"), cancellationToken).ConfigureAwait(false);
            if (!leafCall.Succeeded)
            {
                return new VersionMetadataResult.Failed(leafCall.Failure!);
            }

            var leaf = V3Documents.RequireObject(context.Parse(leafCall.Value), "registration leaf");
            packageContent ??= V3Documents.OptionalHttpUri(leaf, "packageContent");
            leafListed = V3Documents.OptionalListed(leaf);
            if (leaf.TryGetProperty("catalogEntry", out var leafEntry) && leafEntry.ValueKind == JsonValueKind.Object)
            {
                entry = leafEntry;
            }
            else
            {
                var entryCall = await context.SendAsync(V3Documents.RequireHttpUri(leaf, "catalogEntry"), cancellationToken).ConfigureAwait(false);
                if (!entryCall.Succeeded)
                {
                    return new VersionMetadataResult.Failed(entryCall.Failure!);
                }

                entry = V3Documents.RequireObject(context.Parse(entryCall.Value), "catalog entry");
            }
        }

        var metadata = V3Documents.ParseCatalogEntry(entry, identity, leafListed, _now());
        if (packageContent is not null)
        {
            _packageContent[identity] = packageContent;
        }

        return new VersionMetadataResult.Found(metadata);
    }

    private static Uri Combine(Uri baseUri, params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!HttpAddress.IsUsable(baseUri))
        {
            throw new ArgumentException("База ресурса — абсолютный http- или https-адрес без учётных данных.", nameof(baseUri));
        }

        return new Uri(baseUri, string.Join("/", segments));
    }

    private static string Lower(string value) => value.ToLowerInvariant();

    private static async Task<byte[]> ReadDocumentAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > V3Documents.MaxDecompressedSize)
            {
                throw new InvalidResponseException($"ответ больше {V3Documents.MaxDecompressedSize / (1024 * 1024)} МБ");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Состояние одного обхода registration: накопленные документы, адрес и статус последнего ответа, число запросов.</summary>
    private sealed class FetchContext(NuGetV3Client client)
    {
        private readonly List<JsonDocument> _documents = [];

        internal Uri LastUri { get; private set; } = null!;

        internal int? LastStatus { get; private set; }

        internal int Sends { get; private set; }

        internal async Task<HttpCallResult<byte[]>> SendAsync(Uri uri, CancellationToken cancellationToken)
        {
            LastUri = uri;
            var call = await client._runner.SendAsync(uri, DocumentHeaders, HttpEndpointKind.PackageMetadata, allowPlainGet: false, ReadDocumentAsync, cancellationToken)
                .ConfigureAwait(false);
            Sends += call.Sends;
            LastStatus = call.Succeeded ? call.StatusCode : call.Failure!.HttpStatus;
            return call;
        }

        internal JsonElement Parse(byte[] document)
        {
            var parsed = V3Documents.Parse(document);
            _documents.Add(parsed);
            return parsed.RootElement;
        }

        internal HttpFailure Failure(HttpVerdict verdict, string? detail) =>
            new(verdict, HttpEndpointKind.PackageMetadata, LastUri, Sends, LastStatus, detail);

        internal void DisposeDocuments()
        {
            foreach (var document in _documents)
            {
                document.Dispose();
            }

            _documents.Clear();
        }
    }
}

/// <summary>
/// Разбор ответов NuGet V3 (задача 4, этап 2). Любое несоответствие формату — <see cref="InvalidResponseException"/>
/// с описанием места; наружу исключения не уходят.
/// </summary>
internal static class V3Documents
{
    internal const long MaxDecompressedSize = 64L * 1024 * 1024;

    /// <summary>Разбирает JSON-документ; ответ <c>registration5-gz-*</c> — gzip-байты без <c>Content-Encoding</c> —
    /// раскрывается по сигнатуре.</summary>
    internal static JsonDocument Parse(byte[] utf8)
    {
        ArgumentNullException.ThrowIfNull(utf8);
        var data = utf8;
        if (utf8.Length >= 2 && utf8[0] == 0x1F && utf8[1] == 0x8B)
        {
            data = Decompress(utf8);
        }

        try
        {
            return JsonDocument.Parse(data, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 128 });
        }
        catch (JsonException exception)
        {
            throw new InvalidResponseException($"некорректный JSON: {exception.Message}", exception);
        }
    }

    /// <summary>Service index: базы flat container и registration по типам ресурсов в порядке предпочтения.</summary>
    internal static NuGetV3ServiceIndex ParseServiceIndex(JsonElement serviceIndex)
    {
        var root = RequireObject(serviceIndex, "service index");
        if (!root.TryGetProperty("resources", out var resources) || resources.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidResponseException("service index без массива resources");
        }

        return new NuGetV3ServiceIndex(
            FindResourceBase(resources, NuGetV3Client.FlatContainerTypes, "PackageBaseAddress"),
            FindResourceBase(resources, NuGetV3Client.RegistrationTypes, "RegistrationsBaseUrl"));
    }

    /// <summary>Flat container: <c>versions</c> — уникальные версии по возрастанию.</summary>
    internal static IReadOnlyList<PackageVersion> ParseVersionList(JsonElement flatContainer)
    {
        var root = RequireObject(flatContainer, "flat container");
        if (!root.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidResponseException("flat container без массива versions");
        }

        var set = new SortedSet<PackageVersion>();
        foreach (var element in versions.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String
                || element.GetString() is not { } text
                || !PackageVersion.TryParse(text, out var version))
            {
                throw new InvalidResponseException("flat container перечисляет значение, которое не разбирается как версия NuGet");
            }

            set.Add(version);
        }

        return [.. set];
    }

    /// <summary>Страницы registration index, которые могут содержать версию (по <c>lower</c>/<c>upper</c>); страницы
    /// без границ проверяются тоже.</summary>
    internal static IReadOnlyList<JsonElement> SelectPages(JsonElement registrationIndex, PackageVersion version)
    {
        var root = RequireObject(registrationIndex, "registration index");
        if (!root.TryGetProperty("items", out var pages) || pages.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidResponseException("registration index без массива items");
        }

        var selected = new List<JsonElement>();
        foreach (var page in pages.EnumerateArray())
        {
            if (page.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidResponseException("страница registration — не объект");
            }

            if (PageMayContain(page, version))
            {
                selected.Add(page);
            }
        }

        return selected;
    }

    /// <summary>Есть ли у страницы встроенный список <c>items</c>.</summary>
    internal static bool TryGetItems(JsonElement page, out JsonElement items)
    {
        if (page.ValueKind == JsonValueKind.Object && page.TryGetProperty("items", out var found) && found.ValueKind == JsonValueKind.Array)
        {
            items = found;
            return true;
        }

        items = default;
        return false;
    }

    /// <summary>Список <c>items</c> полученной страницы.</summary>
    internal static JsonElement ItemsOf(JsonElement page)
    {
        var root = RequireObject(page, "registration page");
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidResponseException("страница registration без массива items");
        }

        return items;
    }

    /// <summary>Элемент регистрации версии: со встроенным <c>catalogEntry</c> — по его версии; иначе — по адресу листа
    /// (<c>{version}.json</c>).</summary>
    internal static JsonElement? FindRegistrationItem(JsonElement items, PackageVersion version)
    {
        if (items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidResponseException("items регистрации — не массив");
        }

        var leafName = Lower(version.ToNormalizedString()) + ".json";
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (item.TryGetProperty("catalogEntry", out var inline) && inline.ValueKind == JsonValueKind.Object)
            {
                var text = OptionalString(inline, "verbatimVersion") ?? OptionalString(inline, "version");
                if (text is not null && PackageVersion.TryParse(text, out var entryVersion) && entryVersion.Equals(version))
                {
                    return item;
                }

                continue;
            }

            if (OptionalString(item, "@id") is { } leaf && IsLeafOf(leaf, leafName))
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>Метаданные версии из <c>catalogEntry</c>.</summary>
    internal static PackageVersionMetadata ParseCatalogEntry(JsonElement entry, SourcedPackageIdentity identity, bool? leafListed, DateTimeOffset retrievedAt)
    {
        var root = RequireObject(entry, "catalog entry");

        // Версия — предпочтительно verbatimVersion (исходный регистр меток и build-метаданные).
        var versionText = OptionalString(root, "verbatimVersion");
        if (string.IsNullOrEmpty(versionText))
        {
            versionText = OptionalString(root, "version");
        }

        if (versionText is null || !PackageVersion.TryParse(versionText, out var version))
        {
            throw new InvalidResponseException("catalog entry без корректной версии");
        }

        if (!version.Equals(identity.Version))
        {
            throw new InvalidResponseException($"registration вернул версию {version.ToNormalizedString()}, запрошена {identity.Version.ToNormalizedString()}");
        }

        var listed = (OptionalListed(root) ?? leafListed) switch
        {
            true => ListedStatus.Listed,
            false => ListedStatus.Unlisted,
            null => ListedStatus.Listed,
        };
        return new PackageVersionMetadata(identity, ReadDependencyGroups(root), new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected), listed, ReadContentHash(root), retrievedAt);
    }

    internal static string? OptionalString(JsonElement obj, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidResponseException($"поле «{name}» должно быть строкой");
        }

        return value.GetString();
    }

    internal static bool? OptionalListed(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("listed", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidResponseException("поле «listed» должно быть логическим значением"),
        };
    }

    internal static Uri RequireHttpUri(JsonElement obj, string name) =>
        OptionalHttpUri(obj, name) ?? throw new InvalidResponseException($"поле «{name}» должно быть абсолютным http(s)-адресом");

    internal static Uri? OptionalHttpUri(JsonElement obj, string name)
    {
        var text = OptionalString(obj, name);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !HttpAddress.IsUsable(uri))
        {
            throw new InvalidResponseException($"поле «{name}» — не абсолютный http(s)-адрес без учётных данных");
        }

        return uri;
    }

    internal static JsonElement RequireObject(JsonElement element, string what) =>
        element.ValueKind == JsonValueKind.Object ? element : throw new InvalidResponseException($"{what} — не JSON-объект");

    private static Uri FindResourceBase(JsonElement resources, IReadOnlyList<string> typeNames, string resourceName)
    {
        foreach (var typeName in typeNames)
        {
            foreach (var resource in resources.EnumerateArray())
            {
                if (resource.ValueKind != JsonValueKind.Object || !HasType(resource, typeName))
                {
                    continue;
                }

                foreach (var id in ResourceIds(resource))
                {
                    if (TryResourceBase(id) is { } baseUri)
                    {
                        return baseUri;
                    }
                }
            }
        }

        throw new InvalidResponseException($"в service index нет ресурса {resourceName}");
    }

    private static bool HasType(JsonElement resource, string typeName)
    {
        if (!resource.TryGetProperty("@type", out var types))
        {
            return false;
        }

        if (types.ValueKind == JsonValueKind.String)
        {
            return string.Equals(types.GetString(), typeName, StringComparison.Ordinal);
        }

        if (types.ValueKind == JsonValueKind.Array)
        {
            foreach (var type in types.EnumerateArray())
            {
                if (type.ValueKind == JsonValueKind.String && string.Equals(type.GetString(), typeName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<string> ResourceIds(JsonElement resource)
    {
        if (!resource.TryGetProperty("@id", out var ids))
        {
            yield break;
        }

        if (ids.ValueKind == JsonValueKind.String)
        {
            yield return ids.GetString()!;
        }
        else if (ids.ValueKind == JsonValueKind.Array)
        {
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind == JsonValueKind.String)
                {
                    yield return id.GetString()!;
                }
            }
        }
    }

    private static Uri? TryResourceBase(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        // База ресурса всегда заканчивается косой чертой: к ней присоединяются сегменты {id}/….
        var text = id.Trim().TrimEnd('/') + "/";
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !HttpAddress.IsUsable(uri))
        {
            return null;
        }

        return uri;
    }

    private static bool PageMayContain(JsonElement page, PackageVersion version)
    {
        var lower = OptionalString(page, "lower");
        var upper = OptionalString(page, "upper");
        if (lower is null || upper is null)
        {
            return true;
        }

        // Границы, которые не разбираются, не отсекают страницу: она проверяется по элементам.
        return !PackageVersion.TryParse(lower, out var low)
            || !PackageVersion.TryParse(upper, out var high)
            || (version.CompareTo(low) >= 0 && version.CompareTo(high) <= 0);
    }

    private static bool IsLeafOf(string leaf, string leafName)
    {
        var trimmed = leaf.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        var last = slash < 0 ? trimmed : trimmed[(slash + 1)..];
        return string.Equals(Uri.UnescapeDataString(last), leafName, StringComparison.OrdinalIgnoreCase);
    }

    private static DependencyGroupSet ReadDependencyGroups(JsonElement entry)
    {
        if (!entry.TryGetProperty("dependencyGroups", out var groups) || groups.ValueKind == JsonValueKind.Null)
        {
            // Поля нет или оно null — у версии нет ни одной группы ни для какого TFM: подтверждённое отсутствие
            // зависимостей, а не неизвестные метаданные. Поле в каталоге необязательное, и его нет у пакетов без
            // зависимостей (xunit.analyzers, xunit.abstractions 2.0.0 на nuget.org); так же его читает и сам NuGet
            // (restore и DependencyInfoResourceV3 дают ноль групп). Неизвестными метаданные были бы навсегда: повторный
            // collect нечего до собрать, а ТЗ §9.2 отличает неизвестные метаданные от отсутствия зависимостей.
            return DependencyGroupSet.NoDependencies();
        }

        if (groups.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidResponseException("dependencyGroups должен быть массивом или null");
        }

        var list = new List<DependencyGroup>();
        foreach (var group in groups.EnumerateArray())
        {
            list.Add(ReadDependencyGroup(group));
        }

        try
        {
            return DependencyGroupSet.FromGroups(list);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidResponseException($"некорректные dependencyGroups: {exception.Message}", exception);
        }
    }

    private static DependencyGroup ReadDependencyGroup(JsonElement group)
    {
        if (group.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidResponseException("dependency group — не объект");
        }

        // Пустой или отсутствующий targetFramework — catch-all группа any; FrameworkName — строка, как её отдал feed.
        var frameworkName = OptionalString(group, "targetFramework");
        var hasFramework = !string.IsNullOrWhiteSpace(frameworkName);
        var framework = TargetFrameworks.ParseFromFeed(hasFramework ? frameworkName : null);
        var dependencies = new List<PackageDependency>();
        if (group.TryGetProperty("dependencies", out var declared) && declared.ValueKind != JsonValueKind.Null)
        {
            if (declared.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidResponseException("dependencies должен быть массивом или null");
            }

            foreach (var dependency in declared.EnumerateArray())
            {
                dependencies.Add(ReadDependency(dependency, framework));
            }
        }

        try
        {
            return new DependencyGroup(framework, dependencies, hasFramework ? frameworkName : null);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidResponseException($"некорректная dependency group {frameworkName ?? "any"}: {exception.Message}", exception);
        }
    }

    private static PackageDependency ReadDependency(JsonElement dependency, NuGetFramework framework)
    {
        if (dependency.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidResponseException("зависимость — не объект");
        }

        var idText = OptionalString(dependency, "id") ?? OptionalString(dependency, "@id");
        var rangeText = OptionalString(dependency, "range");
        if (idText is null || rangeText is null)
        {
            throw new InvalidResponseException("зависимость без id или range");
        }

        try
        {
            return new PackageDependency(PackageId.Create(idText), PackageVersionRange.Parse(rangeText), framework);
        }
        catch (FormatException exception)
        {
            throw new InvalidResponseException($"некорректная зависимость: {exception.Message}", exception);
        }
    }

    private static string? ReadContentHash(JsonElement entry)
    {
        var hash = OptionalString(entry, "packageHash");
        if (string.IsNullOrEmpty(hash))
        {
            return null;
        }

        var algorithm = OptionalString(entry, "packageHashAlgorithm") ?? "SHA512";
        return $"{algorithm.ToLowerInvariant()}-{hash}";
    }

    private static byte[] Decompress(byte[] gzip)
    {
        try
        {
            using var input = new MemoryStream(gzip, writable: false);
            using var decompressor = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = decompressor.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (output.Length + read > MaxDecompressedSize)
                {
                    throw new InvalidResponseException($"распакованный ответ больше {MaxDecompressedSize / (1024 * 1024)} МБ");
                }

                output.Write(chunk, 0, read);
            }

            return output.ToArray();
        }
        catch (InvalidResponseException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or NotSupportedException)
        {
            // InvalidDataException не наследует IOException: повреждённый gzip-заголовок приходит именно им.
            throw new InvalidResponseException("некорректный gzip в ответе", exception);
        }
    }

    private static string Lower(string value) => value.ToLowerInvariant();
}
