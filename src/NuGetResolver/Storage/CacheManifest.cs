using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>
/// Источник в манифесте кеша: только ключ NuGet.Config, адрес service index, приоритет и признак аутентификации
/// (ТЗ §4.4, §9.2). Никаких секретов: учётные данные в манифест не попадают ни в каком виде.
/// </summary>
public sealed record CacheSourceEntry
{
    /// <summary>Создаёт запись источника манифеста.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> — <see langword="null"/>.</exception>
    public CacheSourceEntry(PackageSource source, int priority, bool authenticated = false)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Priority = priority;
        Authenticated = authenticated;
    }

    /// <summary>Источник: ключ NuGet.Config и адрес service index без секретов.</summary>
    public PackageSource Source { get; }

    /// <summary>Приоритет источника: меньше — выше; при равных приоритетах порядок объявления.</summary>
    public int Priority { get; }

    /// <summary>Источник аутентифицированный: к его доверенным адресам применяются общие учётные данные.</summary>
    public bool Authenticated { get; }
}

/// <summary>
/// Манифест кеша (ТЗ §9.2, раскладка схемы 1): версия схемы, время создания, политика приоритета источников и список
/// источников — те и только те источники, которые snapshot считает частью кеша.
/// </summary>
/// <remarks>
/// <para>Два источника, дающие один ключ кеша (имена отличаются только регистром), в одном манифесте недопустимы:
/// их данные лежали бы в одном каталоге и слились бы.</para>
/// <para>Равенство — по содержимому.</para>
/// </remarks>
public sealed class CacheManifest : IEquatable<CacheManifest>
{
    /// <summary>Версия схемы раскладки кеша, которую читает и пишет этот код.</summary>
    public const int CurrentSchemaVersion = 1;

    private readonly CacheSourceEntry[] _sources;

    /// <summary>Создаёт манифест текущей версии схемы.</summary>
    /// <param name="createdAt">Время создания манифеста.</param>
    /// <param name="sourcePriority">Политика приоритета источников, действовавшая при сборе.</param>
    /// <param name="sources">Источники в порядке объявления; хотя бы один.</param>
    /// <exception cref="ArgumentException">Нет источников, источник повторяется или два источника дают один ключ кеша.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Неизвестная политика приоритета.</exception>
    public CacheManifest(DateTimeOffset createdAt, SourcePriorityPolicy sourcePriority, IReadOnlyList<CacheSourceEntry> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (!Enum.IsDefined(sourcePriority))
        {
            throw new ArgumentOutOfRangeException(nameof(sourcePriority), sourcePriority, "Неизвестная политика приоритета источников.");
        }

        if (sources.Count == 0)
        {
            throw new ArgumentException("Манифест кеша требует хотя бы один источник.", nameof(sources));
        }

        var namesByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var list = new List<CacheSourceEntry>(sources.Count);
        foreach (var entry in sources)
        {
            if (entry is null)
            {
                throw new ArgumentException("Список источников манифеста содержит null.", nameof(sources));
            }

            var key = CachePath.SourceKey(entry.Source.Name);
            if (namesByKey.TryGetValue(key, out var other))
            {
                throw new ArgumentException(
                    $"Источник «{entry.Source.Name}» даёт тот же ключ кеша «{key}», что и источник «{other}»: " +
                    "данные разных источников в одном каталоге слились бы. Используйте одно написание имени.",
                    nameof(sources));
            }

            namesByKey.Add(key, entry.Source.Name);
            list.Add(entry);
        }

        CreatedAt = createdAt;
        SourcePriority = sourcePriority;
        _sources = [.. list];
    }

    /// <summary>Версия схемы записи манифеста.</summary>
    public int SchemaVersion => CurrentSchemaVersion;

    /// <summary>Время создания манифеста.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Политика приоритета источников, действовавшая при сборе.</summary>
    public SourcePriorityPolicy SourcePriority { get; }

    /// <summary>Источники в порядке объявления.</summary>
    public IReadOnlyList<CacheSourceEntry> Sources => _sources;

    /// <inheritdoc />
    public bool Equals(CacheManifest? other) =>
        other is not null
        && CreatedAt.Equals(other.CreatedAt)
        && SourcePriority == other.SourcePriority
        && _sources.AsSpan().SequenceEqual(other._sources);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is CacheManifest other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(CreatedAt, SourcePriority, _sources.Length);
}
