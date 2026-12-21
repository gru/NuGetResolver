namespace NuGetResolver.Domain;

/// <summary>
/// Identity пакета: ID + версия, без привязки к feed (ТЗ §10.1). Одна и та же identity может быть опубликована
/// в нескольких feeds с разными метаданными — они не смешиваются.
/// </summary>
public sealed record PackageIdentity
{
    /// <summary>Создаёт identity пакета.</summary>
    public PackageIdentity(PackageId id, PackageVersion version)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Version = version ?? throw new ArgumentNullException(nameof(version));
    }

    /// <summary>ID пакета.</summary>
    public PackageId Id { get; }

    /// <summary>Версия пакета.</summary>
    public PackageVersion Version { get; }

    /// <summary>Каноническая запись «ID версия» — как в примере диагностики ТЗ §12.</summary>
    public override string ToString() => $"{Id} {Version}";
}

/// <summary>
/// Identity версии пакета в конкретном feed: feed + ID + нормализованная версия.
/// </summary>
/// <remarks>
/// Единица, для которой хранятся метаданные и результат проверки скачиваемости (ТЗ §9.4: проверка выполняется
/// отдельно для каждой комбинации feed + package ID + нормализованная версия; статус доступности одного feed
/// на другой не переносится).
/// </remarks>
public sealed record SourcedPackageIdentity
{
    /// <summary>Создаёт identity версии в feed.</summary>
    public SourcedPackageIdentity(PackageSource source, PackageId id, PackageVersion version)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Version = version ?? throw new ArgumentNullException(nameof(version));
    }

    /// <summary>Feed, из которого взяты метаданные версии.</summary>
    public PackageSource Source { get; }

    /// <summary>ID пакета.</summary>
    public PackageId Id { get; }

    /// <summary>Версия пакета.</summary>
    public PackageVersion Version { get; }

    /// <summary>Identity без привязки к feed.</summary>
    public PackageIdentity ToIdentity() => new(Id, Version);

    /// <summary>Каноническая запись «ID версия (feed)».</summary>
    public override string ToString() => $"{Id} {Version} ({Source.Name})";
}
