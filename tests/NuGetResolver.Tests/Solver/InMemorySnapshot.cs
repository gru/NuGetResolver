using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>Метод контракта <see cref="IMetadataSnapshot"/>, к которому было обращение.</summary>
public enum SnapshotCallKind
{
    /// <summary><c>GetSources</c> — источники, применимые к ID.</summary>
    GetSources = 0,

    /// <summary><c>GetSourceState</c> — состояние источника.</summary>
    GetSourceState = 1,

    /// <summary><c>GetVersionIndex</c> — индекс версий пакета в источнике.</summary>
    GetVersionIndex = 2,

    /// <summary><c>GetVersionMetadata</c> — метаданные версии в источнике.</summary>
    GetVersionMetadata = 3,

    /// <summary><c>GetAvailability</c> — результат проверки скачиваемости версии в источнике.</summary>
    GetAvailability = 4,
}

/// <summary>Одно обращение к контракту: метод и адрес, с которым обратились.</summary>
public sealed record SnapshotCall(SnapshotCallKind Method, PackageId? Id, PackageSource? Source, PackageVersion? Version);

/// <summary>
/// Журнал обращений к <see cref="InMemorySnapshot"/>: чем именно воспользовался читатель. Нужен тестам,
/// утверждающим «ID не запрашивался» (constraint-only, недостижимый pin) и «повторный вызов не читает метаданные».
/// </summary>
public sealed class SnapshotCallLog
{
    private readonly List<SnapshotCall> _calls = [];

    /// <summary>Общее число обращений к методам контракта (свойства не считаются).</summary>
    public int Count => _calls.Count;

    /// <summary>Все обращения в порядке поступления.</summary>
    public IReadOnlyList<SnapshotCall> Calls => _calls;

    /// <summary>ID, с которыми обращались, — без повторов (равенство без учёта регистра), в порядке первого обращения.</summary>
    public IReadOnlyList<PackageId> RequestedIds =>
        _calls.Where(static call => call.Id is not null).Select(static call => call.Id!).Distinct().ToArray();

    /// <summary>Число обращений к методу с данным ID.</summary>
    public int CountOf(SnapshotCallKind method, PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _calls.Count(call => call.Method == method && call.Id is not null && call.Id.Equals(id));
    }

    /// <summary>Число обращений к методу.</summary>
    public int CountOf(SnapshotCallKind method) => _calls.Count(call => call.Method == method);

    /// <summary>Обращались ли с данным ID к какому-либо методу.</summary>
    public bool WasRequested(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _calls.Any(call => call.Id is not null && call.Id.Equals(id));
    }

    /// <summary>Очищает журнал.</summary>
    public void Reset() => _calls.Clear();

    internal void Add(SnapshotCall call) => _calls.Add(call);
}

/// <summary>Ключ индекса версий: пара «источник + ID».</summary>
internal readonly record struct SourcePackageKey(PackageSource Source, PackageId Id);

/// <summary>
/// In-memory реализация контракта чтения метаданных (ТЗ §3 «Snapshot», §8): синтетический репозиторий целиком
/// в памяти, только чтение, без сети и файлов. Неизменяем после построения.
/// </summary>
/// <remarks>
/// <para>Семантика отсутствия данных повторяет контракт: неизвестная пара (источник, ID) — <see langword="null"/>
/// от <c>GetVersionIndex</c> (в том числе для источника вне snapshot); версия без записи — <c>Missing(NotCollected)</c>;
/// версия без результата проверки — <c>NotChecked</c> в контексте доступа записи. Обращение к источнику вне
/// snapshot через <c>GetSourceState</c> — ошибка программирования (<see cref="ArgumentException"/>).</para>
/// <para>Построение — только через <see cref="SnapshotBuilder"/> и загрузчик фикстур: обе дороги ведут через
/// одну модель (<c>RepositoryModel</c>) и одну материализацию, поэтому дают одну семантику.</para>
/// </remarks>
public sealed class InMemorySnapshot : IMetadataSnapshot
{
    private readonly IReadOnlyList<PackageSource> _sources;
    private readonly Dictionary<PackageSource, SourceState> _sourceStates;
    private readonly Dictionary<PackageId, IReadOnlyList<PackageSource>> _allowedSources;
    private readonly Dictionary<SourcePackageKey, PackageVersionIndex> _indexes;
    private readonly Dictionary<SourcedPackageIdentity, PackageVersionMetadataState> _metadata;
    private readonly Dictionary<SourcedPackageIdentity, DownloadAvailability> _availability;

    internal InMemorySnapshot(
        string snapshotId,
        IReadOnlyList<PackageSource> sources,
        SourcePriorityPolicy priority,
        AccessContext accessContext,
        Dictionary<PackageSource, SourceState> sourceStates,
        Dictionary<PackageId, IReadOnlyList<PackageSource>> allowedSources,
        Dictionary<SourcePackageKey, PackageVersionIndex> indexes,
        Dictionary<SourcedPackageIdentity, PackageVersionMetadataState> metadata,
        Dictionary<SourcedPackageIdentity, DownloadAvailability> availability)
    {
        SnapshotId = snapshotId;
        _sources = sources;
        SourcePriority = priority;
        AccessContext = accessContext;
        _sourceStates = sourceStates;
        _allowedSources = allowedSources;
        _indexes = indexes;
        _metadata = metadata;
        _availability = availability;
    }

    /// <inheritdoc />
    public string SnapshotId { get; }

    /// <inheritdoc />
    public IReadOnlyList<PackageSource> Sources => _sources;

    /// <inheritdoc />
    public SourcePriorityPolicy SourcePriority { get; }

    /// <summary>Контекст доступа по умолчанию: его получают записи без результата проверки.</summary>
    public AccessContext AccessContext { get; }

    /// <summary>Журнал обращений к методам контракта.</summary>
    public SnapshotCallLog Calls { get; } = new();

    /// <inheritdoc />
    public IReadOnlyList<PackageSource> GetSources(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        Calls.Add(new SnapshotCall(SnapshotCallKind.GetSources, id, null, null));

        return _allowedSources.TryGetValue(id, out var sources) ? sources : _sources;
    }

    /// <inheritdoc />
    public SourceState GetSourceState(PackageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Calls.Add(new SnapshotCall(SnapshotCallKind.GetSourceState, null, source, null));

        if (!_sourceStates.TryGetValue(source, out var state))
        {
            throw new ArgumentException($"Источник «{source.Name}» не входит в snapshot «{SnapshotId}».", nameof(source));
        }

        return state;
    }

    /// <inheritdoc />
    public PackageVersionIndex? GetVersionIndex(PackageSource source, PackageId id)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(id);
        Calls.Add(new SnapshotCall(SnapshotCallKind.GetVersionIndex, id, source, null));

        return _indexes.TryGetValue(new SourcePackageKey(source, id), out var index) ? index : null;
    }

    /// <inheritdoc />
    public PackageVersionMetadataState GetVersionMetadata(SourcedPackageIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Calls.Add(new SnapshotCall(SnapshotCallKind.GetVersionMetadata, identity.Id, identity.Source, identity.Version));

        return _metadata.TryGetValue(identity, out var state)
            ? state
            : new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected);
    }

    /// <inheritdoc />
    public DownloadAvailability GetAvailability(SourcedPackageIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Calls.Add(new SnapshotCall(SnapshotCallKind.GetAvailability, identity.Id, identity.Source, identity.Version));

        return _availability.TryGetValue(identity, out var availability)
            ? availability
            : DownloadAvailability.NotChecked(AccessContext);
    }
}
