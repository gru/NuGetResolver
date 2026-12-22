using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Времена и источник по умолчанию для синтетического репозитория: без часов, детерминированно.
/// </summary>
public static class FixtureDefaults
{
    /// <summary>Время обновления индекса версий, если не задано иначе.</summary>
    public static DateTimeOffset UpdatedAt { get; } = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Время проверки скачиваемости, если не задано иначе.</summary>
    public static DateTimeOffset CheckedAt { get; } = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Ключ источника, который билдер создаёт, если источник не объявлен явно.</summary>
    public const string NuGetOrg = "nuget.org";

    /// <summary>Адрес источника по умолчанию.</summary>
    public const string NuGetOrgUrl = "https://api.nuget.org/v3/index.json";

    /// <summary>Подтверждённая доступность по умолчанию: один пробный GET, HTTP 206.</summary>
    public static DownloadAvailability DefaultAvailability(AccessContext accessContext) =>
        DownloadAvailability.Available(1, 206, CheckedAt, accessContext);
}

/// <summary>
/// Изменяемая модель синтетического репозитория — то, что описывает и JSON-фикстура, и билдер. Из неё строится
/// и <see cref="InMemorySnapshot"/>, и перечислимое содержимое (<see cref="FixtureRepository"/>); поэтому билдер
/// и эквивалентная фикстура обязаны давать одинаковый ответ контракта.
/// </summary>
internal sealed class RepositoryModel
{
    public string SnapshotId { get; set; } = "test";

    public SourcePriorityPolicy Priority { get; set; } = SourcePriorityPolicy.ExplicitPriority;

    public AccessContext AccessContext { get; set; } = AccessContext.Anonymous;

    /// <summary>Источники в порядке приоритета (для ExplicitPriority — от высокого к низкому).</summary>
    public List<SourceEntry> Sources { get; } = [];

    /// <summary>Пакеты; порядок объявления не важен — материализация упорядочивает по ID.</summary>
    public List<PackageEntry> Packages { get; } = [];

    public SourceEntry? FindSource(string name) =>
        Sources.FirstOrDefault(entry => string.Equals(entry.Source.Name, name, StringComparison.Ordinal));

    public SourceEntry GetSource(string name) =>
        FindSource(name) ?? throw new InvalidOperationException($"Источник «{name}» не объявлен: вызовите Source(…).");
}

/// <summary>Источник и его состояние в snapshot.</summary>
internal sealed class SourceEntry
{
    public required PackageSource Source { get; init; }

    public SourceState State { get; set; } = SourceState.IsAvailable();
}

/// <summary>Пакет: применимые источники (source mapping) и блоки источников.</summary>
internal sealed class PackageEntry
{
    private readonly List<SourceBlockEntry> _blocks = [];

    public required PackageId Id { get; init; }

    /// <summary>Применимые источники или <see langword="null"/> — все источники snapshot.</summary>
    public List<PackageSource>? AllowedSources { get; set; }

    public IReadOnlyList<SourceBlockEntry> Blocks => _blocks;

    public SourceBlockEntry? FindBlock(PackageSource source) =>
        _blocks.FirstOrDefault(block => block.Source.Equals(source));

    public SourceBlockEntry GetOrCreateBlock(PackageSource source)
    {
        var block = FindBlock(source);
        if (block is null)
        {
            block = new SourceBlockEntry { Source = source };
            _blocks.Add(block);
        }

        return block;
    }
}

/// <summary>Индекс версий пакета в одном источнике: версии, полнота и время обновления.</summary>
internal sealed class SourceBlockEntry
{
    private readonly List<VersionEntry> _versions = [];

    public required PackageSource Source { get; init; }

    public Completeness Completeness { get; set; } = Completeness.Complete;

    public DateTimeOffset UpdatedAt { get; set; } = FixtureDefaults.UpdatedAt;

    public IReadOnlyList<VersionEntry> Versions => _versions;

    public VersionEntry? Find(PackageVersion version) =>
        _versions.FirstOrDefault(entry => entry.Version.Equals(version));

    /// <summary>
    /// Запись версии либо новая запись для версии, которая лишь перечислена в индексе: без записи метаданных
    /// (<see cref="VersionEntry.HasMetadata"/> = false) и без результата проверки.
    /// </summary>
    public VersionEntry GetOrCreate(PackageVersion version, AccessContext accessContext)
    {
        var entry = Find(version);
        if (entry is null)
        {
            entry = new VersionEntry { Version = version, AccessContext = accessContext };
            _versions.Add(entry);
        }

        return entry;
    }
}

/// <summary>Одна версия пакета в одном источнике: метаданные (или причина их отсутствия) и доступность.</summary>
internal sealed class VersionEntry
{
    public required PackageVersion Version { get; init; }

    /// <summary>Есть ли запись метаданных; иначе версия есть в индексе, но метаданные не собраны.</summary>
    public bool HasMetadata { get; set; }

    public MetadataUnavailableReason MissingReason { get; set; } = MetadataUnavailableReason.NotCollected;

    public string? MissingDetail { get; set; }

    public DependencyGroupSet Groups { get; set; } = DependencyGroupSet.NoDependencies();

    public PackageAssets Assets { get; set; } = new PackageAssets.Unknown(MetadataUnavailableReason.NotCollected);

    public ListedStatus Listed { get; set; } = ListedStatus.Unknown;

    public string? ContentHash { get; set; }

    public DateTimeOffset? RetrievedAt { get; set; }

    /// <summary>
    /// Результат проверки скачиваемости или <see langword="null"/> — записи нет (контракт вернёт NotChecked
    /// в <see cref="AccessContext"/>).
    /// </summary>
    public DownloadAvailability? Availability { get; set; }

    /// <summary>Контекст доступа записи, когда результата проверки нет.</summary>
    public AccessContext AccessContext { get; set; } = AccessContext.Anonymous;
}

/// <summary>Источник в <see cref="FixtureRepository"/>: ключ NuGet.Config, адрес и состояние.</summary>
public sealed record FixtureSourceEntry(PackageSource Source, SourceState State);

/// <summary>Версия в <see cref="FixtureRepository"/>: метаданные (или причина отсутствия) и доступность.</summary>
public sealed record FixtureVersionEntry(PackageVersion Version, PackageVersionMetadataState Metadata, DownloadAvailability Availability);

/// <summary>Блок источника в <see cref="FixtureRepository"/>: индекс и записи версий.</summary>
public sealed class FixtureSourceBlock : IEquatable<FixtureSourceBlock>
{
    public FixtureSourceBlock(PackageSource source, PackageVersionIndex index, IReadOnlyList<FixtureVersionEntry> versions)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Index = index ?? throw new ArgumentNullException(nameof(index));
        Versions = versions ?? throw new ArgumentNullException(nameof(versions));
    }

    /// <summary>Источник, которому принадлежит блок.</summary>
    public PackageSource Source { get; }

    /// <summary>Индекс версий — те же данные, что возвращает <c>GetVersionIndex</c>.</summary>
    public PackageVersionIndex Index { get; }

    /// <summary>Записи версий в порядке возрастания версий.</summary>
    public IReadOnlyList<FixtureVersionEntry> Versions { get; }

    public bool Equals(FixtureSourceBlock? other) =>
        other is not null
        && Source.Equals(other.Source)
        && Index.Equals(other.Index)
        && FixtureEquality.Same(Versions, other.Versions);

    public override bool Equals(object? obj) => obj is FixtureSourceBlock other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Source, Index, FixtureEquality.Hash(Versions));
}

/// <summary>Пакет в <see cref="FixtureRepository"/>: применимые источники и блоки источников.</summary>
public sealed class FixturePackageEntry : IEquatable<FixturePackageEntry>
{
    public FixturePackageEntry(PackageId id, IReadOnlyList<PackageSource>? allowedSources, IReadOnlyList<FixtureSourceBlock> blocks)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Blocks = blocks ?? throw new ArgumentNullException(nameof(blocks));
        AllowedSources = allowedSources;
    }

    public PackageId Id { get; }

    /// <summary>Применимые источники (source mapping) или <see langword="null"/> — все источники snapshot.</summary>
    public IReadOnlyList<PackageSource>? AllowedSources { get; }

    /// <summary>Блоки источников, упорядоченные по имени источника.</summary>
    public IReadOnlyList<FixtureSourceBlock> Blocks { get; }

    public bool Equals(FixturePackageEntry? other) =>
        other is not null
        && Id.Equals(other.Id)
        && FixtureEquality.Same(AllowedSources, other.AllowedSources)
        && FixtureEquality.Same(Blocks, other.Blocks);

    public override bool Equals(object? obj) => obj is FixturePackageEntry other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Id, FixtureEquality.Hash(AllowedSources), FixtureEquality.Hash(Blocks));
}

/// <summary>
/// Синтетический репозиторий, прочитанный из фикстуры или собранный билдером: <see cref="InMemorySnapshot"/> для
/// Solver'а и перечислимое содержимое для задач, которым нужно то же самое записать в кеш или имитировать feed.
/// Два репозитория равны, когда совпадают всё их содержимое.
/// </summary>
public sealed class FixtureRepository : IEquatable<FixtureRepository>
{
    private FixtureRepository(
        string snapshotId,
        SourcePriorityPolicy priority,
        AccessContext accessContext,
        InMemorySnapshot snapshot,
        IReadOnlyList<FixtureSourceEntry> sources,
        IReadOnlyList<FixturePackageEntry> packages)
    {
        SnapshotId = snapshotId;
        SourcePriority = priority;
        AccessContext = accessContext;
        Snapshot = snapshot;
        Sources = sources;
        Packages = packages;
    }

    /// <summary>Идентификатор snapshot — то же, что <c>IMetadataSnapshot.SnapshotId</c>.</summary>
    public string SnapshotId { get; }

    /// <summary>Политика выбора источника.</summary>
    public SourcePriorityPolicy SourcePriority { get; }

    /// <summary>Контекст доступа по умолчанию для записей без своего контекста.</summary>
    public AccessContext AccessContext { get; }

    /// <summary>Snapshot для чтения через контракт <see cref="IMetadataSnapshot"/>.</summary>
    public InMemorySnapshot Snapshot { get; }

    /// <summary>Источники в порядке приоритета с их состояниями.</summary>
    public IReadOnlyList<FixtureSourceEntry> Sources { get; }

    /// <summary>Пакеты, упорядоченные по ID.</summary>
    public IReadOnlyList<FixturePackageEntry> Packages { get; }

    /// <summary>Пакет с данным ID (равенство без учёта регистра).</summary>
    /// <exception cref="InvalidOperationException">Пакет не описан в репозитории.</exception>
    public FixturePackageEntry Package(PackageId id) =>
        Packages.FirstOrDefault(entry => entry.Id.Equals(id))
        ?? throw new InvalidOperationException($"Пакет «{id}» не описан в репозитории.");

    /// <summary>Строит репозиторий из модели, проверив её непротиворечивость.</summary>
    /// <exception cref="InvalidOperationException">Модель противоречива: повторяющийся источник, пакет или версия.</exception>
    internal static FixtureRepository Materialize(RepositoryModel model)
    {
        var sources = model.Sources.Select(static entry => entry.Source).ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (!names.Add(source.Name))
            {
                throw new InvalidOperationException($"Источник «{source.Name}» объявлен в репозитории более одного раза.");
            }
        }

        for (var i = 0; i < model.Packages.Count; i++)
        {
            for (var j = i + 1; j < model.Packages.Count; j++)
            {
                if (model.Packages[i].Id.Equals(model.Packages[j].Id))
                {
                    throw new InvalidOperationException(
                        $"Пакет «{model.Packages[i].Id}» описан в репозитории более одного раза (ID сравниваются без учёта регистра).");
                }
            }
        }

        var states = new Dictionary<PackageSource, SourceState>();
        foreach (var entry in model.Sources)
        {
            states[entry.Source] = entry.State;
        }

        var allowed = new Dictionary<PackageId, IReadOnlyList<PackageSource>>();
        var indexes = new Dictionary<SourcePackageKey, PackageVersionIndex>();
        var metadata = new Dictionary<SourcedPackageIdentity, PackageVersionMetadataState>();
        var availability = new Dictionary<SourcedPackageIdentity, DownloadAvailability>();
        var packages = new List<FixturePackageEntry>();

        foreach (var package in model.Packages.OrderBy(static entry => entry.Id))
        {
            IReadOnlyList<PackageSource>? allowedSources = null;
            if (package.AllowedSources is not null)
            {
                foreach (var source in package.AllowedSources)
                {
                    if (package.AllowedSources.Count(existing => existing.Equals(source)) > 1)
                    {
                        throw new InvalidOperationException(
                            $"В применимых источниках пакета «{package.Id}» источник «{source.Name}» указан более одного раза.");
                    }
                }

                // Порядок применимых источников — порядок приоритета snapshot (объявления), а не перечисления в mapping:
                // так требует контракт GetSources («в порядке SourcePriority»).
                allowedSources = [.. sources.Where(package.AllowedSources!.Contains)];
                allowed[package.Id] = allowedSources;
            }

            var blocks = new List<FixtureSourceBlock>();
            foreach (var block in package.Blocks.OrderBy(static entry => entry.Source.Name, StringComparer.Ordinal))
            {
                var entries = new List<FixtureVersionEntry>();
                foreach (var version in block.Versions)
                {
                    var identity = new SourcedPackageIdentity(block.Source, package.Id, version.Version);
                    if (entries.Any(existing => existing.Version.Equals(version.Version)))
                    {
                        throw new InvalidOperationException(
                            $"В индексе пакета «{package.Id}» источника «{block.Source.Name}» версия «{version.Version}» встречается более одного раза.");
                    }

                    PackageVersionMetadataState state;
                    if (version.HasMetadata)
                    {
                        state = new PackageVersionMetadataState.Found(new PackageVersionMetadata(
                            identity, version.Groups, version.Assets, version.Listed, version.ContentHash, version.RetrievedAt));
                    }
                    else
                    {
                        state = new PackageVersionMetadataState.Missing(version.MissingReason, version.MissingDetail);
                    }

                    metadata[identity] = state;
                    if (version.Availability is { } availabilityRecord)
                    {
                        availability[identity] = availabilityRecord;
                    }

                    entries.Add(new FixtureVersionEntry(
                        version.Version,
                        state,
                        version.Availability ?? DownloadAvailability.NotChecked(version.AccessContext)));
                }

                entries.Sort(static (left, right) => left.Version.CompareTo(right.Version));

                var index = new PackageVersionIndex(
                    block.Source, package.Id, entries.Select(static entry => entry.Version), block.Completeness, block.UpdatedAt);
                indexes[new SourcePackageKey(block.Source, package.Id)] = index;
                blocks.Add(new FixtureSourceBlock(block.Source, index, entries));
            }

            packages.Add(new FixturePackageEntry(package.Id, allowedSources, blocks));
        }

        var snapshot = new InMemorySnapshot(
            model.SnapshotId, sources, model.Priority, model.AccessContext, states, allowed, indexes, metadata, availability);
        return new FixtureRepository(
            model.SnapshotId,
            model.Priority,
            model.AccessContext,
            snapshot,
            model.Sources.Select(static entry => new FixtureSourceEntry(entry.Source, entry.State)).ToArray(),
            packages);
    }

    public bool Equals(FixtureRepository? other) =>
        other is not null
        && string.Equals(SnapshotId, other.SnapshotId, StringComparison.Ordinal)
        && SourcePriority == other.SourcePriority
        && AccessContext.Equals(other.AccessContext)
        && FixtureEquality.Same(Sources, other.Sources)
        && FixtureEquality.Same(Packages, other.Packages);

    public override bool Equals(object? obj) => obj is FixtureRepository other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(SnapshotId, SourcePriority, AccessContext, FixtureEquality.Hash(Sources), FixtureEquality.Hash(Packages));
}

/// <summary>Сравнение списков по содержимому для записей фикстуры.</summary>
internal static class FixtureEquality
{
    public static bool Same<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return left is not null && right is not null && left.SequenceEqual(right);
    }

    public static int Hash<T>(IReadOnlyList<T>? items)
    {
        if (items is null)
        {
            return 0;
        }

        var hash = new HashCode();
        foreach (var item in items)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }
}
