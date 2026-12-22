using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Компактный билдер синтетического репозитория для мелких сценариев прямо в тесте (задача 2, п. 1): тот же
/// <see cref="InMemorySnapshot"/>, что и эквивалентная JSON-фикстура, — обе дороги идут через одну модель.
/// </summary>
/// <remarks>
/// <para>Умолчания выбраны так, чтобы типичный тест не шумел непроверенностью: assets известны (<c>lib</c> с TFM
/// групп по умолчанию), доступность подтверждена (<c>Available</c>, HTTP 206, одна попытка), зависимости,
/// добавленные <c>DependsOn</c>, попадают в группу TFM по умолчанию; если источник не объявлен, создаётся
/// <c>nuget.org</c>.</para>
/// <para>Ошибка в использовании билдера — ошибка в тесте, поэтому она выражена исключениями (<see cref="InvalidOperationException"/>
/// и исключениями фабрик Domain), а не <see cref="FixtureException"/>.</para>
/// </remarks>
/// <example>
/// <code>
/// var snapshot = new SnapshotBuilder("net8.0")
///     .Source("nuget.org", "https://api.nuget.org/v3/index.json")
///     .Package("A", p => p.Version("1.0.0", v => v.DependsOn("B", "[1.0.0,)").DependsOn("C", "[1.0.0,)")))
///     .Package("B", p => p.Versions("1.0.0", "2.0.0"))
///     .Build();
/// </code>
/// </example>
public sealed class SnapshotBuilder
{
    private readonly RepositoryModel _model = new();
    private readonly string _defaultFramework;

    /// <summary>
    /// Создаёт билдер.
    /// </summary>
    /// <param name="defaultFramework">TFM групп, в которые <c>DependsOn</c> кладёт зависимости по умолчанию, и TFM папки <c>lib</c> по умолчанию.</param>
    /// <param name="priority">Политика выбора источника.</param>
    /// <param name="snapshotId">Идентификатор snapshot.</param>
    /// <exception cref="ArgumentException">TFM по умолчанию или идентификатор пусты.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Политика источников неизвестна.</exception>
    public SnapshotBuilder(
        string defaultFramework,
        SourcePriorityPolicy priority = SourcePriorityPolicy.ExplicitPriority,
        string snapshotId = "test")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultFramework);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);
        if (!Enum.IsDefined(priority))
        {
            throw new ArgumentOutOfRangeException(nameof(priority), priority, "Неизвестная политика источников.");
        }

        _defaultFramework = defaultFramework;
        _model.Priority = priority;
        _model.SnapshotId = snapshotId;
    }

    /// <summary>TFM групп и папки lib по умолчанию.</summary>
    public string DefaultFramework => _defaultFramework;

    /// <summary>Задаёт идентификатор snapshot.</summary>
    public SnapshotBuilder WithSnapshotId(string snapshotId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);
        _model.SnapshotId = snapshotId;
        return this;
    }

    /// <summary>Задаёт контекст доступа репозитория — для записей без своего контекста (действует на версии, добавленные после).</summary>
    public SnapshotBuilder WithAccessContext(string id)
    {
        _model.AccessContext = AccessContext.Create(id);
        return this;
    }

    /// <summary>
    /// Объявляет источник. Порядок вызовов — порядок приоритета. Если источник не объявлен, он создаётся
    /// автоматически с именем <c>nuget.org</c> при первом обращении.
    /// </summary>
    /// <param name="name">Ключ источника в NuGet.Config.</param>
    /// <param name="url">Адрес service index; по умолчанию — адрес nuget.org для <c>nuget.org</c>, иначе <c>https://feeds.example.com/{name}/v3/index.json</c>.</param>
    /// <param name="state">Состояние источника; по умолчанию доступен.</param>
    public SnapshotBuilder Source(string name, string? url = null, SourceState? state = null)
    {
        if (_model.FindSource(name) is not null)
        {
            throw new InvalidOperationException($"Источник «{name}» уже объявлен в билдере.");
        }

        url ??= name == FixtureDefaults.NuGetOrg
            ? FixtureDefaults.NuGetOrgUrl
            : $"https://feeds.example.com/{name}/v3/index.json";

        _model.Sources.Add(new SourceEntry
        {
            Source = new PackageSource(name, url),
            State = state ?? SourceState.IsAvailable(),
        });
        return this;
    }

    /// <summary>Описывает пакет; настроить один и тот же ID дважды нельзя.</summary>
    public SnapshotBuilder Package(string id, Action<PackageBuilder>? configure = null)
    {
        var packageId = PackageId.Create(id);
        if (_model.Packages.Any(entry => entry.Id.Equals(packageId)))
        {
            throw new InvalidOperationException($"Пакет «{packageId}» уже описан в билдере.");
        }

        var package = new PackageEntry { Id = packageId };
        _model.Packages.Add(package);
        configure?.Invoke(new PackageBuilder(_model, package, _defaultFramework));
        return this;
    }

    /// <summary>Строит репозиторий: snapshot и перечислимое содержимое. Без объявленных источников создаётся <c>nuget.org</c>.</summary>
    /// <exception cref="InvalidOperationException">Модель противоречива (например, повторяющаяся версия в индексе).</exception>
    public FixtureRepository BuildRepository()
    {
        if (_model.Sources.Count == 0)
        {
            _model.Sources.Add(new SourceEntry { Source = new PackageSource(FixtureDefaults.NuGetOrg, FixtureDefaults.NuGetOrgUrl) });
        }

        return FixtureRepository.Materialize(_model);
    }

    /// <summary>Строит snapshot.</summary>
    public InMemorySnapshot Build() => BuildRepository().Snapshot;
}

/// <summary>Пакет в билдере: версии в источниках, применимые источники, полнота индексов.</summary>
public sealed class PackageBuilder
{
    private readonly RepositoryModel _model;
    private readonly PackageEntry _package;
    private readonly string _defaultFramework;

    internal PackageBuilder(RepositoryModel model, PackageEntry package, string defaultFramework)
    {
        _model = model;
        _package = package;
        _defaultFramework = defaultFramework;
    }

    /// <summary>Источник по умолчанию для версий: первый объявленный, а если источника нет — <c>nuget.org</c>.</summary>
    private PackageSource DefaultSource
    {
        get
        {
            if (_model.Sources.Count == 0)
            {
                _model.Sources.Add(new SourceEntry
                {
                    Source = new PackageSource(FixtureDefaults.NuGetOrg, FixtureDefaults.NuGetOrgUrl),
                });
            }

            return _model.Sources[0].Source;
        }
    }

    /// <summary>Добавляет версии в источник по умолчанию с умолчаниями билдера.</summary>
    public PackageBuilder Versions(params string[] versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        foreach (var version in versions)
        {
            Version(version);
        }

        return this;
    }

    /// <summary>Добавляет или настраивает версию в источнике по умолчанию.</summary>
    public PackageBuilder Version(string version, Action<VersionBuilder>? configure = null)
    {
        new SourceBlockBuilder(_package.GetOrCreateBlock(DefaultSource), _model, _defaultFramework).Version(version, configure);
        return this;
    }

    /// <summary>Описывает блок источника явно — для второго и последующих источников.</summary>
    public PackageBuilder From(string source, Action<SourceBlockBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new SourceBlockBuilder(_package.GetOrCreateBlock(_model.GetSource(source).Source), _model, _defaultFramework));
        return this;
    }

    /// <summary>
    /// Помечает: индекс пакета в этом источнике не собран (блока нет — <c>GetVersionIndex</c> вернёт
    /// <see langword="null"/>). Явный маркер ради читаемости теста.
    /// </summary>
    public PackageBuilder IndexNotCollected(string source)
    {
        if (_package.FindBlock(_model.GetSource(source).Source) is not null)
        {
            throw new InvalidOperationException($"Индекс пакета «{_package.Id}» в источнике «{source}» уже описан.");
        }

        return this;
    }

    /// <summary>Помечает индекс пакета в источнике как неполный с причиной; пустой блок создаётся.</summary>
    public PackageBuilder IndexIncomplete(string source, MetadataUnavailableReason reason, string? detail = null)
    {
        _package.GetOrCreateBlock(_model.GetSource(source).Source).Completeness = Completeness.Incomplete(reason, detail);
        return this;
    }

    /// <summary>Задаёт применимые источники (source mapping); по умолчанию применимы все. Порядок перечисления не важен: snapshot отдаёт их в порядке приоритета источников.</summary>
    public PackageBuilder AllowedSources(params string[] sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _package.AllowedSources = [.. sources.Select(name => _model.GetSource(name).Source)];
        return this;
    }
}

/// <summary>Блок источника: индекс версий пакета в одном источнике.</summary>
public sealed class SourceBlockBuilder
{
    private readonly SourceBlockEntry _block;
    private readonly RepositoryModel _model;
    private readonly string _defaultFramework;

    internal SourceBlockBuilder(SourceBlockEntry block, RepositoryModel model, string defaultFramework)
    {
        _block = block;
        _model = model;
        _defaultFramework = defaultFramework;
    }

    /// <summary>Добавляет версии с умолчаниями билдера.</summary>
    public SourceBlockBuilder Versions(params string[] versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        foreach (var version in versions)
        {
            Version(version);
        }

        return this;
    }

    /// <summary>
    /// Добавляет или настраивает версию. Новая версия получает умолчания билдера: групп нет (NoDependencies),
    /// assets — <c>lib</c> с TFM по умолчанию, доступность подтверждена.
    /// </summary>
    public SourceBlockBuilder Version(string version, Action<VersionBuilder>? configure = null)
    {
        var parsed = PackageVersion.Parse(version);
        var isNew = _block.Find(parsed) is null;
        var entry = _block.GetOrCreate(parsed, _model.AccessContext);

        if (isNew)
        {
            // Умолчание билдера: запись версии есть — групп нет, assets lib с TFM по умолчанию, доступность подтверждена.
            entry.HasMetadata = true;
            entry.Assets = PackageAssets.FromFolders(
                [new PackageAssetFolder(PackageAssetFolder.Lib, [TargetFrameworks.ParseFromFeed(_defaultFramework)])]);
            entry.Availability = FixtureDefaults.DefaultAvailability(_model.AccessContext);
        }

        configure?.Invoke(new VersionBuilder(entry, _defaultFramework, _model.AccessContext));
        return this;
    }

    /// <summary>Помечает индекс неполным с причиной.</summary>
    public SourceBlockBuilder Incomplete(MetadataUnavailableReason reason, string? detail = null)
    {
        _block.Completeness = Completeness.Incomplete(reason, detail);
        return this;
    }

    /// <summary>Задаёт время обновления индекса.</summary>
    public SourceBlockBuilder UpdatedAt(DateTimeOffset updatedAt)
    {
        _block.UpdatedAt = updatedAt;
        return this;
    }
}

/// <summary>
/// Версия пакета в источнике — прямой редактор записи версии. Умолчания новой версии: групп нет
/// (NoDependencies), assets известны — <c>lib</c> с TFM по умолчанию, доступность подтверждена (<c>Available</c>,
/// HTTP 206, одна попытка, <see cref="FixtureDefaults.CheckedAt"/>, контекст доступа репозитория).
/// </summary>
/// <remarks>
/// Методы <c>CheckedAt</c> и <c>AccessContext</c> действуют на записи доступности, созданные после них.
/// </remarks>
public sealed class VersionBuilder
{
    private readonly VersionEntry _entry;

    // Ключ — исходное имя TFM группы, как его отдал feed («» — catch-all без targetFramework).
    private readonly Dictionary<string, List<PackageDependency>> _groups = [];
    private string _currentGroup;
    private bool _groupsKnown;
    private MetadataUnavailableReason _unknownGroupsReason = MetadataUnavailableReason.NotCollected;
    private string? _unknownGroupsDetail;
    private readonly List<PackageAssetFolder> _assetFolders = [];
    private bool _assetsKnown;
    private MetadataUnavailableReason _unknownAssetsReason = MetadataUnavailableReason.NotCollected;
    private string? _unknownAssetsDetail;
    private AccessContext _accessContext;
    private DateTimeOffset _checkedAt = FixtureDefaults.CheckedAt;

    internal VersionBuilder(VersionEntry entry, string defaultFramework, AccessContext accessContext)
    {
        _entry = entry;
        _currentGroup = defaultFramework;
        _accessContext = accessContext;

        switch (entry.Groups)
        {
            case DependencyGroupSet.Known known:
                _groupsKnown = true;
                foreach (var group in known.Groups)
                {
                    _groups[group.FrameworkName] = [.. group.Dependencies];
                }

                break;

            case DependencyGroupSet.Unknown unknown:
                _groupsKnown = false;
                _unknownGroupsReason = unknown.Reason;
                _unknownGroupsDetail = unknown.Detail;
                break;
        }

        switch (entry.Assets)
        {
            case PackageAssets.Known knownAssets:
                _assetsKnown = true;
                _assetFolders.AddRange(knownAssets.Folders);
                break;

            case PackageAssets.Unknown unknownAssets:
                _assetsKnown = false;
                _unknownAssetsReason = unknownAssets.Reason;
                _unknownAssetsDetail = unknownAssets.Detail;
                break;
        }
    }

    /// <summary>Добавляет зависимость в текущую группу (по умолчанию — группа TFM по умолчанию билдера).</summary>
    public VersionBuilder DependsOn(string id, string range)
    {
        EnsureGroupsAllowed();
        if (!_groups.TryGetValue(_currentGroup, out var dependencies))
        {
            dependencies = [];
            _groups[_currentGroup] = dependencies;
        }

        var framework = TargetFrameworks.ParseFromFeed(_currentGroup);
        dependencies.Add(new PackageDependency(PackageId.Create(id), PackageVersionRange.Parse(range), framework));
        StoreGroups();
        return this;
    }

    /// <summary>
    /// Переключает текущую группу для последующих <c>DependsOn</c>; группа появится при первой зависимости.
    /// Пустая строка — catch-all группа без targetFramework.
    /// </summary>
    public VersionBuilder Group(string framework)
    {
        EnsureGroupsAllowed();
        ArgumentNullException.ThrowIfNull(framework);
        _currentGroup = framework;
        return this;
    }

    /// <summary>Добавляет пустую группу для TFM (пустая строка — catch-all группа без targetFramework).</summary>
    public VersionBuilder EmptyGroup(string framework)
    {
        EnsureGroupsAllowed();
        ArgumentNullException.ThrowIfNull(framework);
        if (!_groups.ContainsKey(framework))
        {
            _groups[framework] = [];
            StoreGroups();
        }

        return this;
    }

    /// <summary>Групп нет — подтверждённое отсутствие зависимостей (NoDependencies).</summary>
    public VersionBuilder NoGroups()
    {
        _groups.Clear();
        _groupsKnown = true;
        StoreGroups();
        return this;
    }

    /// <summary>Группы неизвестны с причиной.</summary>
    public VersionBuilder GroupsUnknown(MetadataUnavailableReason reason, string? detail = null)
    {
        _groups.Clear();
        _groupsKnown = false;
        _unknownGroupsReason = reason;
        _unknownGroupsDetail = detail;
        StoreGroups();
        return this;
    }

    /// <summary>Assets известны, и их нет — meta-пакет.</summary>
    public VersionBuilder NoAssets()
    {
        _assetFolders.Clear();
        _assetsKnown = true;
        StoreAssets();
        return this;
    }

    /// <summary>Assets неизвестны с причиной.</summary>
    public VersionBuilder AssetsUnknown(MetadataUnavailableReason reason, string? detail = null)
    {
        _assetFolders.Clear();
        _assetsKnown = false;
        _unknownAssetsReason = reason;
        _unknownAssetsDetail = detail;
        StoreAssets();
        return this;
    }

    /// <summary>Задаёт TFM папки <c>lib</c>.</summary>
    public VersionBuilder Lib(params string[] frameworks) => AssetFolder(PackageAssetFolder.Lib, frameworks);

    /// <summary>Задаёт TFM папки <c>ref</c>.</summary>
    public VersionBuilder Ref(params string[] frameworks) => AssetFolder(PackageAssetFolder.Ref, frameworks);

    /// <summary>Задаёт TFM папки assets по имени (<c>lib</c>, <c>ref</c>, <c>build</c>, <c>runtimes</c>…).</summary>
    public VersionBuilder AssetFolder(string folder, params string[] frameworks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(frameworks);
        _assetFolders.RemoveAll(existing => existing.Folder == folder);
        _assetFolders.Add(new PackageAssetFolder(folder, [.. frameworks.Select(TargetFrameworks.ParseFromFeed)]));
        _assetsKnown = true;
        StoreAssets();
        return this;
    }

    /// <summary>Подтверждённая доступность: пробный GET вернул <paramref name="httpStatus"/> (200 или 206).</summary>
    public VersionBuilder Available(int httpStatus = 206, int attempts = 1)
    {
        _entry.Availability = DownloadAvailability.Available(attempts, httpStatus, _checkedAt, _accessContext);
        return this;
    }

    /// <summary>Подтверждённая недоступность: 403 (Forbidden), 404 (NotFound) или 410 (Gone).</summary>
    public VersionBuilder Unavailable(int httpStatus = 403)
    {
        var reason = httpStatus switch
        {
            403 => AvailabilityReason.Forbidden,
            404 => AvailabilityReason.NotFound,
            410 => AvailabilityReason.Gone,
            _ => throw new ArgumentOutOfRangeException(nameof(httpStatus), httpStatus, "Подтверждённая недоступность — это 403, 404 или 410."),
        };
        _entry.Availability = DownloadAvailability.Unavailable(reason, attempts: 1, httpStatus, _checkedAt, _accessContext);
        return this;
    }

    /// <summary>
    /// Неопределённая доступность с причиной: <c>NotChecked</c> и <c>AccessContextMismatch</c> — без попыток,
    /// иначе — одна попытка без HTTP-статуса.
    /// </summary>
    public VersionBuilder AvailabilityUnknown(AvailabilityReason reason) =>
        AvailabilityUnknown(
            reason,
            reason is AvailabilityReason.NotChecked or AvailabilityReason.AccessContextMismatch ? 0 : 1,
            null);

    /// <summary>Неопределённая доступность с причиной, числом попыток и HTTP-статусом.</summary>
    public VersionBuilder AvailabilityUnknown(AvailabilityReason reason, int attempts, int? httpStatus)
    {
        _entry.Availability = DownloadAvailability.Unknown(reason, attempts, httpStatus, attempts > 0 ? _checkedAt : null, _accessContext);
        return this;
    }

    /// <summary>Задаёт результат проверки скачиваемости целиком.</summary>
    public VersionBuilder Availability(DownloadAvailability availability)
    {
        ArgumentNullException.ThrowIfNull(availability);
        _entry.Availability = availability;
        _accessContext = availability.AccessContext;
        _entry.AccessContext = _accessContext;
        return this;
    }

    /// <summary>
    /// Записи метаданных нет — версия перечислена в индексе, но метаданные не собраны (или повреждены, или
    /// истекли). Результат проверки скачиваемости при этом не хранится.
    /// </summary>
    public VersionBuilder Missing(MetadataUnavailableReason reason = MetadataUnavailableReason.NotCollected, string? detail = null)
    {
        _entry.HasMetadata = false;
        _entry.MissingReason = reason;
        _entry.MissingDetail = detail;
        _entry.Availability = null;
        return this;
    }

    /// <summary>Задаёт listed-статус.</summary>
    public VersionBuilder Listed(bool listed = true)
    {
        _entry.Listed = listed ? ListedStatus.Listed : ListedStatus.Unlisted;
        return this;
    }

    /// <summary>Задаёт хеш содержимого или метаданных.</summary>
    public VersionBuilder ContentHash(string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        _entry.ContentHash = contentHash;
        return this;
    }

    /// <summary>Задаёт время получения метаданных.</summary>
    public VersionBuilder RetrievedAt(DateTimeOffset retrievedAt)
    {
        _entry.RetrievedAt = retrievedAt;
        return this;
    }

    /// <summary>Задаёт время проверки скачиваемости для записей, созданных после этого вызова.</summary>
    public VersionBuilder CheckedAt(DateTimeOffset checkedAt)
    {
        _checkedAt = checkedAt;
        return this;
    }

    /// <summary>Задаёт контекст доступа записи для проверок и отсутствия записи, созданных после этого вызова.</summary>
    public VersionBuilder WithAccessContext(string id)
    {
        _accessContext = AccessContext.Create(id);
        _entry.AccessContext = _accessContext;
        return this;
    }

    private void EnsureGroupsAllowed()
    {
        if (!_groupsKnown)
        {
            throw new InvalidOperationException("Зависимости нельзя добавить версии с неизвестными группами (GroupsUnknown).");
        }
    }

    private void StoreGroups()
    {
        _entry.Groups = !_groupsKnown
            ? new DependencyGroupSet.Unknown(_unknownGroupsReason, _unknownGroupsDetail)
            : _groups.Count == 0
                ? DependencyGroupSet.NoDependencies()
                : DependencyGroupSet.FromGroups(_groups.Select(pair => new DependencyGroup(
                    TargetFrameworks.ParseFromFeed(pair.Key),
                    pair.Value,
                    frameworkName: pair.Key.Length == 0 ? null : pair.Key)));
    }

    private void StoreAssets()
    {
        _entry.Assets = _assetsKnown
            ? PackageAssets.FromFolders(_assetFolders)
            : new PackageAssets.Unknown(_unknownAssetsReason, _unknownAssetsDetail);
    }
}
