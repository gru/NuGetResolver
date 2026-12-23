using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>
/// Чтение файлового кеша (ТЗ §3 «Snapshot», §9.3): <see cref="OpenSnapshot"/> за один проход читывает весь кеш
/// в память и возвращает неизменяемый <see cref="FileMetadataSnapshot"/>. Только чтение, без сети.
/// </summary>
public static class CacheStore
{
    /// <summary>
    /// Открывает snapshot кеша по политике чтения, ничего не записывая и ничего не удаляя. Оставшиеся после сбоя
    /// временные файлы в snapshot не попадают (их убирает следующее открытие кеша для записи).
    /// </summary>
    /// <param name="cacheRoot">Корень кеша — каталог с <c>manifest.json</c>.</param>
    /// <param name="policy">Политика чтения: контекст доступа, срок актуальности проверки, момент времени, приоритет источников.</param>
    /// <exception cref="ArgumentException">Путь пуст.</exception>
    /// <exception cref="CacheException">
    /// Каталог кеша или манифест отсутствует, манифест повреждён либо относится к другой схеме, два имени делят
    /// один ключ кеша, дерево кеша не удалось прочитать.
    /// </exception>
    public static FileMetadataSnapshot OpenSnapshot(string cacheRoot, SnapshotPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        ArgumentNullException.ThrowIfNull(policy);
        var root = Path.GetFullPath(cacheRoot);
        if (File.Exists(root))
        {
            throw new CacheException($"Каталог кеша «{cacheRoot}» — это файл, а не каталог.");
        }

        if (!Directory.Exists(root))
        {
            throw new CacheException($"Каталог кеша «{cacheRoot}» не найден: кеш ещё не собран.");
        }

        return new SnapshotLoader(root, policy, CacheFiles.Enumerate(root)).Load();
    }
}

/// <summary>
/// Один проход по дереву кеша: чтение файлов, манифест, состояния источников, индексы, метаданные, результаты
/// проверки, реестр имён и идентификатор snapshot'а.
/// </summary>
internal sealed class SnapshotLoader
{
    private const string MissingStateDetail = "запись состояния источника отсутствует в кеше";
    private const string LinkDetail = "запись — символическая ссылка и не читается";
    private const string PackagesPrefix = CachePath.PackagesDirectory + "/";
    private const string AvailabilityPrefix = CachePath.AvailabilityDirectory + "/";

    private readonly string _root;
    private readonly SnapshotPolicy _policy;
    private readonly CacheTree _tree;
    private IReadOnlyList<CacheFile> _files => _tree.Files;
    private readonly CacheNameRegistry _names = new();
    private readonly Dictionary<string, byte[]> _content = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PackageId> _spellingsByIdKey = new(StringComparer.Ordinal);
    private readonly List<string> _corrupted = [];

    internal SnapshotLoader(string root, SnapshotPolicy policy, CacheTree tree)
    {
        _root = root;
        _policy = policy;
        _tree = tree;
    }

    internal FileMetadataSnapshot Load()
    {
        ReadFiles();

        var manifest = LoadManifest();
        var byKey = new Dictionary<string, PackageSource>(StringComparer.Ordinal);
        foreach (var entry in manifest.Sources)
        {
            byKey.Add(CachePath.SourceKey(entry.Source.Name), entry.Source);
        }

        // Порядок источников — по приоритету, при равных приоритетах — по объявлению в манифесте.
        var sources = manifest.Sources
            .Select(static (entry, index) => (entry, index))
            .OrderBy(static item => item.entry.Priority)
            .ThenBy(static item => item.index)
            .Select(static item => item.entry.Source)
            .ToArray();

        var states = LoadSourceStates(byKey);
        var indexes = new Dictionary<SourcePackageKey, PackageVersionIndex>();
        var metadata = new Dictionary<SourcedPackageIdentity, PackageVersionMetadataState>();
        LoadIndexes(byKey, indexes);
        LoadVersionMetadata(byKey, metadata);
        var availability = new Dictionary<SourcedPackageIdentity, DownloadAvailability>();
        LoadAvailability(byKey, availability);
        LoadLinks(byKey, states, metadata, availability);

        _corrupted.Sort(StringComparer.Ordinal);
        var data = new FileSnapshotData
        {
            Sources = sources,
            SourcePriority = _policy.SourcePriority,
            SourceStates = states,
            Indexes = indexes,
            Metadata = metadata,
            Availability = availability,
            AccessContext = _policy.AccessContext,
        };
        return new FileMetadataSnapshot(ComputeSnapshotId(), _corrupted, data);
    }

    // Содержимое каждого файла читается один раз — для идентификатора snapshot'а и для разбора.
    private void ReadFiles()
    {
        foreach (var file in _files)
        {
            try
            {
                _content[file.RelativePath] = CacheFiles.ReadAll(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Нечитаемый файл обрабатывается как повреждённая запись того же пути.
            }
        }
    }

    private CacheManifest LoadManifest()
    {
        const string path = CachePath.ManifestFile;
        if (_tree.Links.Contains(path))
        {
            // Манифест — единственная запись, без которой snapshot не открывается; ссылку вместо него не читают.
            throw new CacheException(
                $"manifest.json в кеше «{_root}» — символическая ссылка и не читается. Удалите ссылку, затем пересоберите кеш (collect) или удалите каталог кеша.",
                path: path);
        }

        if (!_content.TryGetValue(path, out var bytes))
        {
            throw new CacheException(
                _files.Any(static file => file.RelativePath == path)
                    ? $"manifest.json в кеше «{_root}» не читается."
                    : $"В каталоге «{_root}» нет manifest.json — кеш ещё не собран.",
                path: path);
        }

        var probe = CacheRecords.ProbeManifest(bytes);
        if (!probe.IsJson)
        {
            throw new CacheException(
                $"manifest.json в кеше «{_root}» повреждён: это не JSON-объект. Пересоберите кеш (collect) или удалите каталог кеша.",
                path: path);
        }

        if (probe.SchemaVersion != CacheManifest.CurrentSchemaVersion)
        {
            throw new CacheException(CacheWriter.SchemaMessage(probe.SchemaVersion, _root), path: path);
        }

        CacheManifest manifest;
        try
        {
            manifest = CacheRecords.ReadManifest(bytes);
        }
        catch (CacheRecordFormatException exception)
        {
            throw new CacheException(
                $"manifest.json в кеше «{_root}» повреждён: {exception.Message} Пересоберите кеш (collect) или удалите каталог кеша.",
                path: path,
                innerException: exception);
        }

        foreach (var entry in manifest.Sources)
        {
            _names.RegisterSource(CachePath.SourceKey(entry.Source.Name), entry.Source.Name, path);
        }

        return manifest;
    }

    // Состояние каждого источника манифеста. Записи нет — состояние источника неизвестно, и это повреждение
    // кеша, а не «доступен»: данные источника без подтверждённого состояния не должны доказывать оптимальность
    // или отсутствие решения.
    private Dictionary<PackageSource, SourceState> LoadSourceStates(IReadOnlyDictionary<string, PackageSource> byKey)
    {
        var states = new Dictionary<PackageSource, SourceState>();
        foreach (var (key, source) in byKey)
        {
            var relative = CachePath.SourceStateFile(key);
            if (!_content.TryGetValue(relative, out var bytes))
            {
                _corrupted.Add(relative);
                states[source] = SourceState.IsUnavailable(MetadataUnavailableReason.Corrupted, MissingStateDetail);
                continue;
            }

            SourceStateRecord record;
            try
            {
                record = CacheRecords.ReadSourceState(bytes);

                // Запись лежит под ключом своего имени: файл sources/nuget.org.json с именем «other» — не запись об этом источнике.
                EnsureAddress(CachePath.SourceKey(record.Name) == key, "источник");
                _names.RegisterSource(CachePath.SourceKey(record.Name), record.Name, relative);
                if (!record.Url.Equals(source.Url))
                {
                    throw new CacheRecordFormatException("адрес источника расходится с manifest.json");
                }
            }
            catch (CacheRecordFormatException exception)
            {
                _corrupted.Add(relative);
                states[source] = SourceState.IsUnavailable(MetadataUnavailableReason.Corrupted, $"повреждённая запись: {exception.Message}");
                continue;
            }

            states[source] = record.State;
        }

        return states;
    }

    private void LoadIndexes(IReadOnlyDictionary<string, PackageSource> byKey, Dictionary<SourcePackageKey, PackageVersionIndex> indexes)
    {
        foreach (var file in _files)
        {
            var relative = file.RelativePath;
            if (!relative.StartsWith(PackagesPrefix, StringComparison.Ordinal)
                || !TryParsePackagePath(relative, out var sourceKey, out var idKey, out var versionKey)
                || versionKey is not null
                || !byKey.TryGetValue(sourceKey, out var source))
            {
                continue;
            }

            // Индекс первым: его написание ID — каноническое для каталога, в том числе когда файлы версий повреждены.
            if (!_content.TryGetValue(relative, out var bytes))
            {
                _corrupted.Add(relative);
                continue;
            }

            try
            {
                var record = CacheRecords.ReadVersionIndex(bytes);
                EnsureAddress(CachePath.SourceKey(record.SourceName) == sourceKey, "источник");
                EnsureAddress(CachePath.PackageKey(record.Id) == idKey, "ID");
                _names.RegisterSource(sourceKey, record.SourceName, relative);
                _names.RegisterPackage(idKey, record.Id, relative);
                _spellingsByIdKey[idKey] = record.Id;
                indexes[new SourcePackageKey(source, record.Id)] =
                    new PackageVersionIndex(source, record.Id, record.Versions, record.Completeness, record.UpdatedAt);
            }
            catch (CacheRecordFormatException)
            {
                _corrupted.Add(relative);
            }
        }
    }

    private void LoadVersionMetadata(
        IReadOnlyDictionary<string, PackageSource> byKey,
        Dictionary<SourcedPackageIdentity, PackageVersionMetadataState> metadata)
    {
        foreach (var file in _files)
        {
            var relative = file.RelativePath;
            if (!relative.StartsWith(PackagesPrefix, StringComparison.Ordinal)
                || !TryParsePackagePath(relative, out var sourceKey, out var idKey, out var versionKey)
                || versionKey is null
                || !byKey.TryGetValue(sourceKey, out var source)
                || !TryIdentity(source, idKey, versionKey, out var identity))
            {
                // Не запись кеша либо данные источника, которого нет в манифесте: snapshot их не показывает.
                continue;
            }

            if (!_content.TryGetValue(relative, out var bytes))
            {
                _corrupted.Add(relative);
                metadata[identity] = CorruptedMetadata("файл не читается");
                continue;
            }

            try
            {
                var record = CacheRecords.ReadVersionMetadata(bytes);
                EnsureAddress(CachePath.SourceKey(record.SourceName) == sourceKey, "источник");
                EnsureAddress(CachePath.PackageKey(record.Id) == idKey, "ID");
                EnsureAddress(CachePath.VersionKey(record.Version) == versionKey, "версия");
                _names.RegisterSource(sourceKey, record.SourceName, relative);
                _names.RegisterPackage(idKey, record.Id, relative);
                _names.RegisterVersion(versionKey, record.Version, relative);
                _spellingsByIdKey[idKey] = record.Id;
                metadata[identity] = new PackageVersionMetadataState.Found(new PackageVersionMetadata(
                    identity,
                    record.DependencyGroups,
                    record.Assets,
                    record.Listed,
                    record.ContentHash,
                    record.RetrievedAt));
            }
            catch (CacheRecordFormatException exception)
            {
                _corrupted.Add(relative);
                metadata[identity] = CorruptedMetadata(exception.Message);
            }
        }
    }

    private void LoadAvailability(IReadOnlyDictionary<string, PackageSource> byKey, Dictionary<SourcedPackageIdentity, DownloadAvailability> availability)
    {
        var policyKey = CachePath.AccessKey(_policy.AccessContext);

        // Контекст запуска тоже занимает свой ключ: запись под тем же ключом с идентификатором в другом регистре —
        // другой контекст доступа, и его результат не может быть прочитан как результат текущего.
        _names.RegisterAccessContext(policyKey, _policy.AccessContext.Id, "политикой запуска");

        foreach (var file in _files)
        {
            var relative = file.RelativePath;
            if (!relative.StartsWith(AvailabilityPrefix, StringComparison.Ordinal)
                || !TryParseAvailabilityPath(relative, out var accessKey, out var sourceKey, out var idKey, out var versionKey)
                || !byKey.TryGetValue(sourceKey, out var source)
                || !TryIdentity(source, idKey, versionKey, out var identity))
            {
                continue;
            }

            var isOwn = accessKey == policyKey;
            if (!_content.TryGetValue(relative, out var bytes))
            {
                _corrupted.Add(relative);
                Record(availability, identity, isOwn, UnknownCorrupted());
                continue;
            }

            try
            {
                var record = CacheRecords.ReadAvailability(bytes);
                EnsureAddress(CachePath.AccessKey(record.Availability.AccessContext) == accessKey, "контекст доступа");
                _names.RegisterAccessContext(accessKey, record.Availability.AccessContext.Id, relative);

                // Запись чужого контекста доступа распознаётся и по каталогу: файл повреждён или нет, своим он не станет.
                Record(availability, identity, isOwn, isOwn ? ApplyPolicy(record.Availability) : AccessContextMismatch());
            }
            catch (CacheRecordFormatException)
            {
                _corrupted.Add(relative);
                Record(availability, identity, isOwn, UnknownCorrupted());
            }
        }
    }

    // Запись своего контекста доступа заменяет прежнюю; чужого — только если своей ещё не было.
    private static void Record(Dictionary<SourcedPackageIdentity, DownloadAvailability> target, SourcedPackageIdentity identity, bool isOwn, DownloadAvailability value)
    {
        if (isOwn)
        {
            target[identity] = value;
        }
        else
        {
            target.TryAdd(identity, value);
        }
    }

    // Ссылки не читаются и не обходятся (CacheFiles), поэтому стоят на пути записей как их отсутствие. Ссылка на
    // месте записи или её каталога — повреждение этой записи: то же, что нечитаемый файл, и путь попадает в
    // CorruptedFiles; молча пропустить её нельзя — за ней могло быть что угодно.
    private void LoadLinks(
        IReadOnlyDictionary<string, PackageSource> byKey,
        Dictionary<PackageSource, SourceState> states,
        Dictionary<SourcedPackageIdentity, PackageVersionMetadataState> metadata,
        Dictionary<SourcedPackageIdentity, DownloadAvailability> availability)
    {
        var policyKey = CachePath.AccessKey(_policy.AccessContext);
        foreach (var link in _tree.Links)
        {
            if (link == CachePath.ManifestFile)
            {
                continue;
            }

            var sourceStateKey = SourceStateKeyOf(link);
            if (sourceStateKey is not null)
            {
                // Путь уже назван LoadSourceStates (запись «не читается»); уточняется только причина.
                if (byKey.TryGetValue(sourceStateKey, out var stateSource))
                {
                    states[stateSource] = SourceState.IsUnavailable(MetadataUnavailableReason.Corrupted, LinkDetail);
                }

                continue;
            }

            if (TryParsePackagePath(link, out var sourceKey, out var idKey, out var versionKey))
            {
                _corrupted.Add(link);
                if (versionKey is not null
                    && byKey.TryGetValue(sourceKey, out var metadataSource)
                    && TryIdentity(metadataSource, idKey, versionKey, out var metadataIdentity))
                {
                    metadata[metadataIdentity] = CorruptedMetadata(LinkDetail);
                }

                continue;
            }

            if (TryParseAvailabilityPath(link, out var accessKey, out var availabilitySource, out var availabilityId, out var availabilityVersion)
                && byKey.TryGetValue(availabilitySource, out var availabilitySourceObject)
                && TryIdentity(availabilitySourceObject, availabilityId, availabilityVersion, out var availabilityIdentity))
            {
                _corrupted.Add(link);
                Record(availability, availabilityIdentity, accessKey == policyKey, UnknownCorrupted());
                continue;
            }

            if (IsRecordDirectory(link))
            {
                // Ссылка-каталог на месте каталога записей: всё, что за ней, для snapshot'а отсутствует.
                _corrupted.Add(link);
            }
        }
    }

    // sources/<sourceKey>.json → ключ источника; иначе null.
    private static string? SourceStateKeyOf(string relative)
    {
        if (!relative.StartsWith(CachePath.SourcesDirectory + "/", StringComparison.Ordinal)
            || !relative.EndsWith(CachePath.JsonExtension, StringComparison.Ordinal))
        {
            return null;
        }

        var key = relative[(CachePath.SourcesDirectory.Length + 1)..^CachePath.JsonExtension.Length];
        return CachePath.IsKey(key) ? key : null;
    }

    // Каталог, в котором лежат записи кеша: сам каталог вида либо каталог источника, пакета или контекста доступа в нём.
    private static bool IsRecordDirectory(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length == 1)
        {
            return parts[0] is CachePath.SourcesDirectory or CachePath.PackagesDirectory or CachePath.AvailabilityDirectory;
        }

        if (!parts.All(CachePath.IsKey))
        {
            return false;
        }

        return parts[0] switch
        {
            CachePath.PackagesDirectory => parts.Length is 2 or 3,
            CachePath.AvailabilityDirectory => parts.Length is 2 or 3 or 4,
            _ => false,
        };
    }

    // TTL и контекст доступа вычисляются один раз — здесь, при открытии. Контекст своего каталога сверяется ещё раз
    // по записи: результат другого контекста доступа не выдаётся за свой ни при каком содержимом файла.
    private DownloadAvailability ApplyPolicy(DownloadAvailability stored) =>
        !stored.AccessContext.Equals(_policy.AccessContext)
            ? AccessContextMismatch()
            : _policy.AvailabilityTtl is { } ttl && stored.CheckedAt is { } checkedAt && checkedAt.UtcTicks + ttl.Ticks < _policy.Now.UtcTicks
                ? DownloadAvailability.Unknown(AvailabilityReason.Expired, stored.Attempts, stored.HttpStatus, stored.CheckedAt, stored.AccessContext)
                : stored;

    private DownloadAvailability AccessContextMismatch() =>
        DownloadAvailability.Create(AvailabilityStatus.Unknown, AvailabilityReason.AccessContextMismatch, 0, null, null, _policy.AccessContext);

    // Запись повреждена: число попыток и время проверки неизвестны; фабрика требует у выполненной проверки хотя бы
    // одну попытку и время, поэтому подставляются минимум и момент открытия snapshot'а.
    private DownloadAvailability UnknownCorrupted() =>
        DownloadAvailability.Unknown(AvailabilityReason.Corrupted, 1, null, _policy.Now, _policy.AccessContext);

    private static PackageVersionMetadataState CorruptedMetadata(string message) =>
        new PackageVersionMetadataState.Missing(MetadataUnavailableReason.Corrupted, $"повреждённая запись: {message}");

    // Identity по ключам каталога: написание ID — из уже прочитанных записей этого пакета, иначе ключ декодируется.
    private bool TryIdentity(PackageSource source, string idKey, string versionKey, [NotNullWhen(true)] out SourcedPackageIdentity? identity)
    {
        identity = null;
        if (!_spellingsByIdKey.TryGetValue(idKey, out var id)
            && !(TryDecodeKey(idKey, out var decoded) && PackageId.TryCreate(decoded, out id)))
        {
            return false;
        }

        if (!PackageVersion.TryParse(versionKey, out var version))
        {
            return false;
        }

        identity = new SourcedPackageIdentity(source, id, version);
        return true;
    }

    private static void EnsureAddress(bool matches, string what)
    {
        if (!matches)
        {
            throw new CacheRecordFormatException($"запись лежит не по своему адресу: {what} в записи не совпадает с путём");
        }
    }

    /// <summary>
    /// Идентификатор snapshot'а — SHA-256 по отсортированным парам (относительный путь, содержимое) всех файлов
    /// кеша, по путям всех символических ссылок в дереве и по политике чтения. Одинаковое содержимое и политика дают
    /// одинаковый идентификатор, любое их изменение — другой.
    /// </summary>
    private string ComputeSnapshotId()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("nuget-resolver/cache-snapshot/1\n"));
        Append(hash, "accessContext", _policy.AccessContext.Id);
        Append(hash, "availabilityTtl", _policy.AvailabilityTtl?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "none");

        // Без срока актуальности момент времени ни на что не влияет и в идентификатор не входит.
        Append(hash, "now", _policy.AvailabilityTtl is { } ? _policy.Now.UtcTicks.ToString(CultureInfo.InvariantCulture) : "irrelevant");
        Append(hash, "sourcePriority", _policy.SourcePriority.ToString());
        foreach (var file in _files)
        {
            Append(hash, "path", file.RelativePath);
            if (_content.TryGetValue(file.RelativePath, out var content))
            {
                hash.AppendData(Encoding.UTF8.GetBytes($"content-length:{content.Length.ToString(CultureInfo.InvariantCulture)}\n"));
                hash.AppendData(content);
            }
            else
            {
                hash.AppendData(Encoding.UTF8.GetBytes("content-length:unreadable\n"));
            }
        }

        // Ссылки меняют ответы snapshot'а (ссылка на месте записи читается как повреждённая), поэтому входят в
        // идентификатор: кеш со ссылкой и кеш без этого файла — разные snapshot'ы.
        foreach (var link in _tree.Links)
        {
            Append(hash, "link", link);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

        static void Append(IncrementalHash target, string name, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            target.AppendData(Encoding.UTF8.GetBytes($"{name}-length:{bytes.Length.ToString(CultureInfo.InvariantCulture)}\n"));
            target.AppendData(bytes);
        }
    }

    // packages/<sourceKey>/<idKey>/index.json либо packages/<sourceKey>/<idKey>/<versionKey>.json (versionKey = null для индекса).
    private static bool TryParsePackagePath(string relative, out string sourceKey, out string idKey, out string? versionKey)
    {
        sourceKey = string.Empty;
        idKey = string.Empty;
        versionKey = null;
        var parts = relative.Split('/');
        if (parts.Length != 4 || !CachePath.IsKey(sourceKey = parts[1]) || !CachePath.IsKey(idKey = parts[2]))
        {
            return false;
        }

        if (parts[3] == CachePath.IndexFile)
        {
            return true;
        }

        var file = parts[3];
        if (!file.EndsWith(CachePath.JsonExtension, StringComparison.Ordinal))
        {
            return false;
        }

        var version = file[..^CachePath.JsonExtension.Length];
        if (!CachePath.IsKey(version) || version == "index")
        {
            return false;
        }

        versionKey = version;
        return true;
    }

    // availability/<accessKey>/<sourceKey>/<idKey>/<versionKey>.json
    private static bool TryParseAvailabilityPath(string relative, out string accessKey, out string sourceKey, out string idKey, out string versionKey)
    {
        accessKey = sourceKey = idKey = versionKey = string.Empty;
        var parts = relative.Split('/');
        if (parts.Length != 5
            || !CachePath.IsKey(accessKey = parts[1])
            || !CachePath.IsKey(sourceKey = parts[2])
            || !CachePath.IsKey(idKey = parts[3]))
        {
            return false;
        }

        var file = parts[4];
        if (!file.EndsWith(CachePath.JsonExtension, StringComparison.Ordinal) || !CachePath.IsKey(versionKey = file[..^CachePath.JsonExtension.Length]))
        {
            return false;
        }

        return true;
    }

    // Обратное преобразование ключа: percent-encoding → исходный текст (нижний регистр).
    private static bool TryDecodeKey(string key, out string decoded)
    {
        var bytes = new List<byte>(key.Length);
        for (var i = 0; i < key.Length; i++)
        {
            if (key[i] == '%')
            {
                if (i + 2 >= key.Length
                    || !byte.TryParse(key.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                {
                    decoded = string.Empty;
                    return false;
                }

                bytes.Add(value);
                i += 2;
            }
            else
            {
                bytes.Add((byte)key[i]);
            }
        }

        decoded = Encoding.UTF8.GetString([.. bytes]);
        return true;
    }
}
