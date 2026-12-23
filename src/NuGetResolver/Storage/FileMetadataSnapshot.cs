using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>Ключ индекса версий в памяти: пара «источник + ID».</summary>
internal readonly record struct SourcePackageKey(PackageSource Source, PackageId Id);

/// <summary>Содержимое файлового кеша, прочитанное за один проход.</summary>
internal sealed class FileSnapshotData
{
    public required IReadOnlyList<PackageSource> Sources { get; init; }

    public required SourcePriorityPolicy SourcePriority { get; init; }

    public required IReadOnlyDictionary<PackageSource, SourceState> SourceStates { get; init; }

    public required IReadOnlyDictionary<SourcePackageKey, PackageVersionIndex> Indexes { get; init; }

    public required IReadOnlyDictionary<SourcedPackageIdentity, PackageVersionMetadataState> Metadata { get; init; }

    public required IReadOnlyDictionary<SourcedPackageIdentity, DownloadAvailability> Availability { get; init; }

    public required AccessContext AccessContext { get; init; }
}

/// <summary>
/// Snapshot файлового кеша (ТЗ §3 «Snapshot», §9.3): весь кеш читается в память при открытии (<see cref="CacheStore.OpenSnapshot"/>),
/// дальше snapshot отвечает только из памяти. Не меняется, не ходит в сеть и не смотрит на текущее время: повторные
/// чтения одного адреса дают одинаковый ответ всё время жизни snapshot — так требует Solver, перечитывающий
/// snapshot на каждом узле каждой оценки.
/// </summary>
/// <remarks>
/// <para>Источники snapshot — источники манифеста, в порядке приоритета; source mappings не реализуются:
/// <see cref="GetSources"/> возвращает все источники.</para>
/// <para>Повреждённые записи не прерывают открытие: индекс считается отсутствующим, метаданные версии —
/// <c>Missing(Corrupted)</c>, результат проверки — <c>Unknown(Corrupted)</c>, состояние источника —
/// <c>Unavailable(Corrupted)</c>; путь каждой попадает в <see cref="CorruptedFiles"/>, соседи не затрагиваются.
/// Ссылка на месте записи читается так же, как нечитаемый файл.</para>
/// <para>Потокобезопасен для чтения: после открытия ничего не меняется.</para>
/// </remarks>
public sealed class FileMetadataSnapshot : IMetadataSnapshot
{
    private readonly IReadOnlyList<PackageSource> _sources;
    private readonly IReadOnlyDictionary<PackageSource, SourceState> _sourceStates;
    private readonly IReadOnlyDictionary<SourcePackageKey, PackageVersionIndex> _indexes;
    private readonly IReadOnlyDictionary<SourcedPackageIdentity, PackageVersionMetadataState> _metadata;
    private readonly IReadOnlyDictionary<SourcedPackageIdentity, DownloadAvailability> _availability;
    private readonly DownloadAvailability _notChecked;

    internal FileMetadataSnapshot(string snapshotId, IReadOnlyList<string> corruptedFiles, FileSnapshotData data)
    {
        SnapshotId = snapshotId;
        CorruptedFiles = corruptedFiles;
        _sources = data.Sources;
        SourcePriority = data.SourcePriority;
        _sourceStates = data.SourceStates;
        _indexes = data.Indexes;
        _metadata = data.Metadata;
        _availability = data.Availability;
        _notChecked = DownloadAvailability.NotChecked(data.AccessContext);
        Packages = CacheEnumeration.Build(data, _notChecked);
    }

    /// <inheritdoc />
    public string SnapshotId { get; }

    /// <summary>
    /// Повреждённые и отсутствующие там, где они обязательны, записи кеша — относительные пути с «/»,
    /// в ординальном порядке. Сюда же попадают символические ссылки, вставшие на месте записи или каталога
    /// записей: они не читаются и не обходятся, поэтому для snapshot'а всё за ними отсутствует. Пусто у целого кеша.
    /// </summary>
    public IReadOnlyList<string> CorruptedFiles { get; }

    /// <inheritdoc />
    public IReadOnlyList<PackageSource> Sources => _sources;

    /// <summary>
    /// Перечисление кеша — всё, что snapshot прочитал: по одному <see cref="CachedPackage"/> на пару «источник + ID»
    /// (с индексом или с хоть одной записью), источники в порядке <see cref="SourcePriority"/>, затем ID; версии
    /// пакета — по возрастанию. Доступность каждой версии — тот же ответ, что <see cref="GetAvailability"/>.
    /// </summary>
    public IReadOnlyList<CachedPackage> Packages { get; }

    /// <inheritdoc />
    public SourcePriorityPolicy SourcePriority { get; }

    /// <summary>Все источники snapshot в порядке <see cref="SourcePriority"/>: source mappings не реализуются.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> — <see langword="null"/>.</exception>
    public IReadOnlyList<PackageSource> GetSources(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _sources;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">Источник не входит в snapshot (его нет в манифесте кеша).</exception>
    public SourceState GetSourceState(PackageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sourceStates.TryGetValue(source, out var state))
        {
            throw new ArgumentException($"Источник «{source.Name}» не входит в snapshot «{SnapshotId}»: его нет в manifest.json.", nameof(source));
        }

        return state;
    }

    /// <inheritdoc />
    public PackageVersionIndex? GetVersionIndex(PackageSource source, PackageId id)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(id);
        return _indexes.TryGetValue(new SourcePackageKey(source, id), out var index) ? index : null;
    }

    /// <inheritdoc />
    public PackageVersionMetadataState GetVersionMetadata(SourcedPackageIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return _metadata.TryGetValue(identity, out var state)
            ? state
            : new PackageVersionMetadataState.Missing(MetadataUnavailableReason.NotCollected);
    }

    /// <inheritdoc />
    public DownloadAvailability GetAvailability(SourcedPackageIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return _availability.TryGetValue(identity, out var availability) ? availability : _notChecked;
    }
}
