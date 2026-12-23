using System.Globalization;
using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>
/// Запись в файловый кеш (ТЗ §9.2–9.3): манифест, состояния источников, индексы версий, метаданные версий и
/// результаты проверки скачиваемости. Каждая запись атомарна и заменяет прежнюю запись того же адреса.
/// </summary>
/// <remarks>
/// <para>Имена источников, ID, версии и контексты доступа превращаются в безопасные ключи (<see cref="CachePath"/>);
/// два разных имени с одним ключом (отличие только регистром) — <see cref="CacheException"/>, а не слияние: запись
/// сверяет имена с манифестом и с файлом, который перезаписывает, открытие snapshot'а — со всеми файлами кеша.</para>
/// <para>Кеш другой схемы записи не подлежит: <see cref="Open"/> бросает <see cref="CacheException"/>, не записав
/// ничего и не удалив ничего. Повреждённый манифест (не JSON) перезаписывается первым же <see cref="WriteManifest"/>.</para>
/// <para>Данные источника в кеше лежат под ключом его имени и относятся к адресу, с которым собраны.
/// <see cref="HasSourceAddressChanged"/> узнаёт источник, чей адрес изменился против кеша, а
/// <see cref="RemoveSourceData"/> убирает его данные целиком — иначе они читались бы как данные другого feed'а
/// (ТЗ §9.4 п. 1, п. 5: не переносить статус доступности одного feed'а на другой).</para>
/// <para>Потокобезопасность: методы записи сериализуются, вызывать их можно из параллельных задач сбора.</para>
/// </remarks>
public sealed class CacheWriter
{
    private readonly object _gate = new();
    private readonly CacheNameRegistry _names = new();
    private readonly HashSet<string> _inspectedPackageDirectories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inspectedAccessKeys = new(StringComparer.Ordinal);
    private readonly string _root;

    // Адрес, с которым данные источника лежат в этом кеше — по манифесту и по записям состояния, и ключи источников,
    // у которых в кеше есть файл записи состояния.
    private readonly Dictionary<string, Uri> _sourceAddresses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stateRecords = new(StringComparer.Ordinal);

    private CacheWriter(string root)
    {
        _root = root;
    }

    /// <summary>Полный путь корня кеша.</summary>
    public string CacheRoot => _root;

    /// <summary>
    /// Открывает кеш для записи, создавая каталог при необходимости. Оставшиеся после сбоя временные файлы удаляются
    /// (при открытии snapshot'а они только игнорируются) — но только после того, как каталог принят кешем: в
    /// отклонённом каталоге (не кеш, другая схема) не меняется ничего.
    /// </summary>
    /// <exception cref="ArgumentException">Путь пуст.</exception>
    /// <exception cref="CacheException">
    /// Каталог нельзя создать, он файл, в нём нет манифеста и есть посторонние данные, либо манифест относится
    /// к другой схеме кеша.
    /// </exception>
    public static CacheWriter Open(string cacheRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        string root;
        try
        {
            root = Path.GetFullPath(cacheRoot);
            if (File.Exists(root))
            {
                throw new CacheException($"Каталог кеша «{cacheRoot}» — это файл, а не каталог.");
            }

            Directory.CreateDirectory(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException($"Не удалось открыть каталог кеша «{cacheRoot}»: {exception.Message}", innerException: exception);
        }

        // Сначала решение, принимать ли каталог, — и только потом уборка: отказ ничего не удаляет.
        var tree = CacheFiles.Enumerate(root);
        var writer = new CacheWriter(root);
        writer.InspectManifest();
        writer.InspectSourceRecords(tree);
        CacheFiles.DeleteTempFiles(tree.TempFiles);
        return writer;
    }

    /// <summary>
    /// Изменился ли адрес источника против того, с которым его данные лежат в этом кеше (ТЗ §4.3, §9.2: данные
    /// разных feeds для одного package identity не смешиваются). Данные источника хранятся под ключом его имени,
    /// поэтому источник с прежним именем, но другим адресом — другой feed: его прежние данные нельзя читать как
    /// данные нового. Адрес берётся из манифеста и из записей состояния источника. Если под ключом источника лежат
    /// данные, а адрес, с которым они собраны, неизвестен (нет ни манифеста с ним, ни читаемой записи состояния),
    /// данные считаются чужими — их безопаснее пересобрать, чем принять за свои.
    /// </summary>
    public bool HasSourceAddressChanged(PackageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var key = CachePath.SourceKey(source.Name);
        lock (_gate)
        {
            return _sourceAddresses.TryGetValue(key, out var stored) ? !stored.Equals(source.Url) : HoldsDataOf(key);
        }
    }

    // Есть ли в кеше что-либо, собранное под ключом источника: запись состояния, данные пакетов или результаты проверки.
    private bool HoldsDataOf(string key)
    {
        if (_stateRecords.Contains(key) || Directory.Exists(CachePath.ToSystemPath(_root, CachePath.SourcePackageDirectory(key))))
        {
            return true;
        }

        var availability = CachePath.ToSystemPath(_root, CachePath.AvailabilityDirectory);
        if (!Directory.Exists(availability) || CacheFiles.IsLink(availability))
        {
            return false;
        }

        try
        {
            return Directory.EnumerateDirectories(availability).Any(accessKey => Directory.Exists(Path.Combine(accessKey, key)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Удаляет из кеша всё, что собрано из источника: индексы версий, метаданные версий, результаты проверки
    /// скачиваемости во всех контекстах доступа и запись состояния. Данные источника, отсутствующего в манифесте,
    /// при этом не удаляются — их убирает только этот вызов.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> — <see langword="null"/>.</exception>
    /// <exception cref="CacheException">Ошибка удаления.</exception>
    public void RemoveSourceData(PackageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var key = CachePath.SourceKey(source.Name);
        lock (_gate)
        {
            CacheFiles.DeleteDirectory(_root, CachePath.SourcePackageDirectory(key));

            // Результаты проверки лежат по каталогу на каждый контекст доступа; ссылка-каталог контекста не обходится.
            var availability = CachePath.ToSystemPath(_root, CachePath.AvailabilityDirectory);
            if (Directory.Exists(availability) && !CacheFiles.IsLink(availability))
            {
                try
                {
                    foreach (var accessKey in Directory.EnumerateDirectories(availability))
                    {
                        if (!CacheFiles.IsLink(accessKey))
                        {
                            CacheFiles.DeleteDirectory(_root, CachePath.SourceAvailabilityDirectory(Path.GetFileName(accessKey), key));
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw new CacheException(
                        $"Не удалось удалить данные источника «{source.Name}» в «{CachePath.AvailabilityDirectory}»: {exception.Message}",
                        path: CachePath.AvailabilityDirectory,
                        innerException: exception);
                }
            }

            CacheFiles.DeleteFile(_root, CachePath.SourceStateFile(key));
            _stateRecords.Remove(key);
            _sourceAddresses.Remove(key);
        }
    }

    /// <summary>Есть ли в кеше файл записи состояния источника — пусть и повреждённый.</summary>
    public bool HasSourceState(PackageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var key = CachePath.SourceKey(source.Name);
        lock (_gate)
        {
            return _stateRecords.Contains(key);
        }
    }

    /// <summary>Записывает манифест: источники в порядке объявления, версия схемы, время создания.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> — <see langword="null"/>.</exception>
    /// <exception cref="CacheException">Источник манифеста даёт ключ кеша, занятый другим именем; ошибка записи.</exception>
    public void WriteManifest(CacheManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var content = CacheRecords.WriteManifest(manifest);
        lock (_gate)
        {
            foreach (var entry in manifest.Sources)
            {
                _names.RegisterSource(CachePath.SourceKey(entry.Source.Name), entry.Source.Name, CachePath.ManifestFile);
            }

            CacheFiles.WriteAtomically(_root, CachePath.ManifestFile, content);

            // С этого момента манифест называет источники с этими адресами.
            foreach (var entry in manifest.Sources)
            {
                _sourceAddresses[CachePath.SourceKey(entry.Source.Name)] = entry.Source.Url;
            }
        }
    }

    /// <summary>Записывает состояние источника — доступен либо недоступен с причиной — и время проверки.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> или <paramref name="state"/> — <see langword="null"/>.</exception>
    /// <exception cref="CacheException">Конфликт имён по ключу кеша; ошибка записи.</exception>
    public void WriteSourceState(PackageSource source, SourceState state, DateTimeOffset checkedAt)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(state);
        var key = CachePath.SourceKey(source.Name);
        var relative = CachePath.SourceStateFile(key);
        var content = CacheRecords.WriteSourceState(source, state, checkedAt);
        lock (_gate)
        {
            InspectFile(relative, InspectSourceState);
            _names.RegisterSource(key, source.Name, relative);
            CacheFiles.WriteAtomically(_root, relative, content);
            _stateRecords.Add(key);
            _sourceAddresses[key] = source.Url;
        }
    }

    /// <summary>Записывает индекс версий пакета в источнике.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="index"/> — <see langword="null"/>.</exception>
    /// <exception cref="CacheException">Конфликт имён по ключу кеша; ошибка записи.</exception>
    public void WriteVersionIndex(PackageVersionIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var sourceKey = CachePath.SourceKey(index.Source.Name);
        var idKey = CachePath.PackageKey(index.Id);
        var relative = CachePath.IndexFileOf(sourceKey, idKey);
        var content = CacheRecords.WriteVersionIndex(index);
        lock (_gate)
        {
            InspectPackageDirectory(sourceKey, idKey);
            _names.RegisterSource(sourceKey, index.Source.Name, relative);
            _names.RegisterPackage(idKey, index.Id, relative);
            CacheFiles.WriteAtomically(_root, relative, content);
        }
    }

    /// <summary>Записывает метаданные версии: dependency groups по всем TFM, assets, listed-статус, хеш, время получения.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="metadata"/> — <see langword="null"/>.</exception>
    /// <exception cref="CacheException">Конфликт имён по ключу кеша, непредставимая в кеше платформа; ошибка записи.</exception>
    public void WriteVersionMetadata(PackageVersionMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var identity = metadata.Identity;
        var sourceKey = CachePath.SourceKey(identity.Source.Name);
        var idKey = CachePath.PackageKey(identity.Id);
        var versionKey = CachePath.VersionKey(identity.Version);
        var relative = CachePath.VersionFileOf(sourceKey, idKey, versionKey);
        var content = CacheRecords.WriteVersionMetadata(metadata);
        lock (_gate)
        {
            InspectPackageDirectory(sourceKey, idKey);
            _names.RegisterSource(sourceKey, identity.Source.Name, relative);
            _names.RegisterPackage(idKey, identity.Id, relative);
            _names.RegisterVersion(versionKey, identity.Version, relative);
            CacheFiles.WriteAtomically(_root, relative, content);
        }
    }

    /// <summary>Удаляет метаданные версии — устаревшие, которые сбор пока не переполучает; версия остаётся в индексе без
    /// метаданных, и поиск запросит их заново, когда они понадобятся.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> — <see langword="null"/>.</exception>
    /// <exception cref="CacheException">Ошибка удаления.</exception>
    public void RemoveVersionMetadata(SourcedPackageIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var relative = CachePath.VersionFileOf(
            CachePath.SourceKey(identity.Source.Name),
            CachePath.PackageKey(identity.Id),
            CachePath.VersionKey(identity.Version));
        lock (_gate)
        {
            CacheFiles.DeleteFile(_root, relative);
        }
    }

    /// <summary>Записывает результат проверки скачиваемости версии в feed — в каталог своего контекста доступа.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> или <paramref name="availability"/> — <see langword="null"/>.</exception>
    /// <exception cref="CacheException">Конфликт имён по ключу кеша; ошибка записи.</exception>
    public void WriteAvailability(SourcedPackageIdentity identity, DownloadAvailability availability)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(availability);
        var accessKey = CachePath.AccessKey(availability.AccessContext);
        var sourceKey = CachePath.SourceKey(identity.Source.Name);
        var idKey = CachePath.PackageKey(identity.Id);
        var versionKey = CachePath.VersionKey(identity.Version);
        var relative = CachePath.AvailabilityFileOf(accessKey, sourceKey, idKey, versionKey);
        var content = CacheRecords.WriteAvailability(availability);
        lock (_gate)
        {
            InspectAccessKey(accessKey);
            InspectFile(relative, InspectAvailability);

            // Файл результата проверки хранит только контекст доступа; имя источника сверяется с реестром, иначе
            // результат источника «NuGet.org» прочитался бы как результат источника «nuget.org» того же ключа.
            _names.RegisterAccessContext(accessKey, availability.AccessContext.Id, relative);
            _names.RegisterSource(sourceKey, identity.Source.Name, relative);
            CacheFiles.WriteAtomically(_root, relative, content);
        }
    }

    // Манифест, уже лежащий в кеше: другая схема — отказ; читаемый — его источники попадают в реестр имён;
    // повреждённый (не JSON) — перезаписывается первым же WriteManifest.
    private void InspectManifest()
    {
        var manifestPath = CachePath.ToSystemPath(_root, CachePath.ManifestFile);
        if (!File.Exists(manifestPath))
        {
            // Посторонними считаются все записи, кроме dot-файлов и наших временных файлов (они игнорируются и
            // убираются после того, как каталог принят).
            var foreign = new DirectoryInfo(_root)
                .EnumerateFileSystemInfos()
                .Any(entry => !entry.Name.StartsWith(".", StringComparison.Ordinal) && !CachePath.IsTempFile(entry.Name));
            if (foreign)
            {
                throw new CacheException(
                    $"В каталоге «{_root}» нет manifest.json и есть другие записи — это не кеш. " +
                    "Укажите пустой каталог или каталог ранее собранного кеша.");
            }

            return;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(manifestPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException(
                $"Не удалось прочитать manifest.json в «{_root}»: {exception.Message}",
                path: CachePath.ManifestFile,
                innerException: exception);
        }

        var probe = CacheRecords.ProbeManifest(bytes);
        if (!probe.IsJson)
        {
            return;
        }

        if (probe.SchemaVersion != CacheManifest.CurrentSchemaVersion)
        {
            throw new CacheException(SchemaMessage(probe.SchemaVersion, _root), path: CachePath.ManifestFile);
        }

        try
        {
            foreach (var entry in CacheRecords.ReadManifest(bytes).Sources)
            {
                _names.RegisterSource(CachePath.SourceKey(entry.Source.Name), entry.Source.Name, CachePath.ManifestFile);
                _sourceAddresses[CachePath.SourceKey(entry.Source.Name)] = entry.Source.Url;
            }
        }
        catch (CacheRecordFormatException)
        {
            // Повреждённый манифест: имена источников неизвестны, сверяются с перезаписываемыми файлами.
        }
    }

    // Записи состояния источников, уже лежащие в кеше: адрес, с которым собраны данные источника, — в том числе
    // для источника, которого уже нет в манифесте (его данные в кеше остаются). Имена в реестр не попадают: их
    // сверяет запись, которая перезаписывает файл.
    private void InspectSourceRecords(CacheTree tree)
    {
        foreach (var file in tree.Files)
        {
            var relative = file.RelativePath;
            if (!relative.StartsWith(CachePath.SourcesDirectory + "/", StringComparison.Ordinal))
            {
                continue;
            }

            var name = relative[(CachePath.SourcesDirectory.Length + 1)..];
            if (!name.EndsWith(CachePath.JsonExtension, StringComparison.Ordinal))
            {
                continue;
            }

            var key = name[..^CachePath.JsonExtension.Length];
            _stateRecords.Add(key);
            try
            {
                var record = CacheRecords.ReadSourceState(File.ReadAllBytes(file.FullPath));
                if (CachePath.SourceKey(record.Name) == key)
                {
                    _sourceAddresses[key] = record.Url;
                }
            }
            catch (Exception exception) when (exception is CacheRecordFormatException or IOException or UnauthorizedAccessException)
            {
                // Повреждённая или нечитаемая запись сведений об адресе не даёт.
            }
        }
    }

    // Файл, который сейчас будет перезаписан: его имена не должны конфликтовать с новыми по ключу кеша.
    private void InspectFile(string relative, Action<string, ReadOnlyMemory<byte>> inspect)
    {
        var fullPath = CachePath.ToSystemPath(_root, relative);
        if (!File.Exists(fullPath) || CacheFiles.IsLink(fullPath))
        {
            // Файла нет либо на его месте ссылка: её не читают, а перезапись заменяет её целиком.
            return;
        }

        try
        {
            inspect(relative, File.ReadAllBytes(fullPath));
        }
        catch (Exception exception) when (exception is CacheRecordFormatException or IOException or UnauthorizedAccessException)
        {
            // Повреждённую или нечитаемую запись перезаписываем без сведений об именах.
        }
    }

    // Каталог пакета осматривается один раз за сеанс: имена источников и ID в уже лежащих там записях.
    private void InspectPackageDirectory(string sourceKey, string idKey)
    {
        if (!_inspectedPackageDirectories.Add(CachePath.PackageDirectory(sourceKey, idKey)))
        {
            return;
        }

        var directory = CachePath.ToSystemPath(_root, CachePath.PackageDirectory(sourceKey, idKey));
        if (!Directory.Exists(directory) || CacheFiles.IsLink(directory))
        {
            return;
        }

        string[] files;
        try
        {
            files = [.. new DirectoryInfo(directory).EnumerateFiles()
                .Where(static file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(static file => file.FullName)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var fullPath in files.Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(fullPath);
            var relative = CachePath.RelativePath(_root, fullPath);
            try
            {
                var bytes = File.ReadAllBytes(fullPath);
                if (name == CachePath.IndexFile)
                {
                    InspectIndex(relative, bytes);
                }
                else if (name.EndsWith(CachePath.JsonExtension, StringComparison.Ordinal)
                    && CachePath.IsKey(name[..^CachePath.JsonExtension.Length]))
                {
                    InspectMetadata(relative, bytes);
                }
            }
            catch (Exception exception) when (exception is CacheRecordFormatException or IOException or UnauthorizedAccessException)
            {
                // Повреждённая запись будет перезаписана или останется повреждённой для snapshot'а.
            }
        }
    }

    // Каталог контекста доступа осматривается один раз за сеанс по первому лежащему в нём файлу.
    private void InspectAccessKey(string accessKey)
    {
        if (!_inspectedAccessKeys.Add(accessKey))
        {
            return;
        }

        var directory = CachePath.ToSystemPath(_root, $"{CachePath.AvailabilityDirectory}/{accessKey}");
        if (!Directory.Exists(directory) || CacheFiles.IsLink(directory))
        {
            return;
        }

        string? first;
        try
        {
            first = new DirectoryInfo(directory).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Select(static file => file.FullName)
                .FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (first is not null)
        {
            InspectFile(CachePath.RelativePath(_root, first), InspectAvailability);
        }
    }

    private void InspectSourceState(string where, ReadOnlyMemory<byte> bytes)
    {
        var record = CacheRecords.ReadSourceState(bytes);
        _names.RegisterSource(CachePath.SourceKey(record.Name), record.Name, where);
    }

    private void InspectIndex(string where, ReadOnlyMemory<byte> bytes)
    {
        var record = CacheRecords.ReadVersionIndex(bytes);
        _names.RegisterSource(CachePath.SourceKey(record.SourceName), record.SourceName, where);
        _names.RegisterPackage(CachePath.PackageKey(record.Id), record.Id, where);
    }

    private void InspectMetadata(string where, ReadOnlyMemory<byte> bytes)
    {
        var record = CacheRecords.ReadVersionMetadata(bytes);
        _names.RegisterSource(CachePath.SourceKey(record.SourceName), record.SourceName, where);
        _names.RegisterPackage(CachePath.PackageKey(record.Id), record.Id, where);
        _names.RegisterVersion(CachePath.VersionKey(record.Version), record.Version, where);
    }

    private void InspectAvailability(string where, ReadOnlyMemory<byte> bytes)
    {
        var record = CacheRecords.ReadAvailability(bytes);
        _names.RegisterAccessContext(
            CachePath.AccessKey(record.Availability.AccessContext), record.Availability.AccessContext.Id, where);
    }

    internal static string SchemaMessage(int? version, string root) =>
        $"Кеш в «{root}» относится к другой схеме (schemaVersion = {(version is { } v ? v.ToString(CultureInfo.InvariantCulture) : "отсутствует")}); " +
        $"поддерживается схема {CacheManifest.CurrentSchemaVersion}. Данные кеша не изменены.";
}
