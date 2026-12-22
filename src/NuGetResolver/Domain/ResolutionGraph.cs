namespace NuGetResolver.Domain;

/// <summary>
/// Узел разрешённого графа (ТЗ §3 «Граф», §10.1): одна версия пакета в одном feed с теми фактами, по которым
/// график проверяется на допустимость (ТЗ §6.1) — полные метаданные версии (dependency groups по всем TFM,
/// assets) и результат проверки скачиваемости именно в этом feed.
/// </summary>
/// <remarks>
/// <para>Узел несёт только факты, без решения о допустимости: применимую группу зависимостей, совместимость с TFM
/// и доступность оценивает Solver по <see cref="Metadata"/>, а не доверяет готовым выводам. Поэтому один и тот же
/// тип описывает и узел построенного графа, и узел графа, заданного явно (для негативных тестов правил §6.1).</para>
/// <para>Доступность хранится рядом с метаданными, но относится к тому же feed, что и <see cref="Metadata"/>:
/// статус доступности одного feed на другой не переносится (ТЗ §9.4 п. 5).</para>
/// </remarks>
public sealed record ResolvedPackage
{
    /// <summary>Создаёт узел графа.</summary>
    /// <param name="Metadata">Метаданные версии в feed: ID, версия, dependency groups, assets.</param>
    /// <param name="Availability">Результат проверки скачиваемости этой версии в этом же feed.</param>
    public ResolvedPackage(PackageVersionMetadata Metadata, DownloadAvailability Availability)
    {
        this.Metadata = Metadata ?? throw new ArgumentNullException(nameof(Metadata));
        this.Availability = Availability ?? throw new ArgumentNullException(nameof(Availability));
    }

    /// <summary>Метаданные версии в feed.</summary>
    public PackageVersionMetadata Metadata { get; }

    /// <summary>Результат проверки скачиваемости версии в том же feed.</summary>
    public DownloadAvailability Availability { get; }

    /// <summary>ID пакета.</summary>
    public PackageId Id => Metadata.Identity.Id;

    /// <summary>Версия пакета.</summary>
    public PackageVersion Version => Metadata.Identity.Version;

    /// <summary>Версия пакета и feed, из которого взяты метаданные.</summary>
    public SourcedPackageIdentity Identity => Metadata.Identity;

    /// <summary>Каноническая запись «ID версия (feed)».</summary>
    public override string ToString() => Metadata.Identity.ToString();
}

/// <summary>
/// Граф зависимостей (ТЗ §3 «Граф», §6.1): набор узлов — выбранных версий пакетов. Рёбра не хранятся: они
/// выводятся из метаданных узлов выбором применимой группы зависимостей к целевому TFM. Валидатор Solver'а сверяет
/// метаданные узла с snapshot, поэтому «подправить» узел — забыть ребро или сменить assets — тоже нельзя.
/// </summary>
/// <remarks>
/// <para>Узлы упорядочены по ID, затем по версии. Конструктор намеренно не отвергает дефекты — два узла с одним
/// ID, недостижимые узлы, узлы с недоступной версией: иначе нарушения правил §6.1 нечем было бы выразить в
/// негативных тестах. Допустимость графа определяет только валидатор Solver'а.</para>
/// <para>Равенство — по содержимому.</para>
/// </remarks>
public sealed class ResolutionGraph : IEquatable<ResolutionGraph>
{
    /// <summary>Создаёт граф из узлов; порядок входа не важен.</summary>
    /// <exception cref="ArgumentException">Список содержит null.</exception>
    public ResolutionGraph(IReadOnlyList<ResolvedPackage> packages)
    {
        ArgumentNullException.ThrowIfNull(packages);

        var list = new List<ResolvedPackage>(packages.Count);
        foreach (var package in packages)
        {
            list.Add(package ?? throw new ArgumentException("Граф содержит null-узел.", nameof(packages)));
        }

        list.Sort(static (left, right) =>
        {
            var byId = left.Id.CompareTo(right.Id);
            return byId != 0 ? byId : left.Version.CompareTo(right.Version);
        });

        Packages = list;
    }

    /// <summary>Узлы графа, упорядоченные по ID, затем по версии.</summary>
    public IReadOnlyList<ResolvedPackage> Packages { get; }

    /// <summary>Узел с данным ID или <see langword="null"/>; при нескольких узлах с одним ID — первый по порядку.</summary>
    public ResolvedPackage? Find(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Packages.FirstOrDefault(package => package.Id.Equals(id));
    }

    /// <inheritdoc />
    public bool Equals(ResolutionGraph? other) =>
        other is not null && Packages.SequenceEqual(other.Packages);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ResolutionGraph other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var package in Packages)
        {
            hash.Add(package);
        }

        return hash.ToHashCode();
    }

    /// <summary>Краткая запись «узлов: N».</summary>
    public override string ToString() => $"узлов: {Packages.Count}";
}
