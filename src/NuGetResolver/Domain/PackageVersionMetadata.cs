using System.Collections.Immutable;
using NuGet.Frameworks;

namespace NuGetResolver.Domain;

/// <summary>
/// Папка assets пакета (lib, ref, …) и TFM, для которых она содержит файлы (ТЗ §9.2: <c>assets: { lib: [net6.0, net8.0] }</c>).
/// </summary>
public sealed record PackageAssetFolder
{
    private readonly ImmutableArray<NuGetFramework> _frameworks;

    /// <summary>Папка компиляционных сборок.</summary>
    public const string Lib = "lib";

    /// <summary>Папка reference-сборок.</summary>
    public const string Ref = "ref";

    /// <summary>Создаёт описание папки assets.</summary>
    public PackageAssetFolder(string folder, IEnumerable<NuGetFramework> frameworks)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ArgumentException("Имя папки assets должно быть непустым.", nameof(folder));
        }

        ArgumentNullException.ThrowIfNull(frameworks);

        var list = new List<NuGetFramework>();
        foreach (var framework in frameworks)
        {
            if (framework is null)
            {
                throw new ArgumentException("Список TFM содержит null.", nameof(frameworks));
            }

            if (!list.Contains(framework))
            {
                list.Add(framework);
            }
        }

        Folder = folder;
        _frameworks = [.. list.OrderBy(static f => f, NuGetFrameworkSorter.Instance)];
    }

    /// <summary>Имя папки внутри пакета.</summary>
    public string Folder { get; }

    /// <summary>TFM, для которых в папке есть файлы; упорядочены детерминированно.</summary>
    public IReadOnlyList<NuGetFramework> Frameworks => _frameworks;

    /// <summary>Равенство по имени папки и содержимому TFM.</summary>
    public bool Equals(PackageAssetFolder? other) =>
        other is not null
        && Folder == other.Folder
        && CollectionEquality.AreEquivalent(_frameworks, other._frameworks);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Folder, CollectionEquality.GetHash(_frameworks));
}

/// <summary>
/// Сведения о совместимых assets версии пакета (ТЗ §9.1, §10.3). Могут быть неизвестны.
/// </summary>
/// <remarks>
/// Наличие подходящей dependency group само по себе не доказывает наличие совместимых compile/runtime assets,
/// и наоборот: meta-пакеты и пакеты без lib-assets не отбрасываются только по этой причине. Решение о
/// совместимости принимает Solver; модель лишь различает «известно» и «неизвестно». Равенство — по содержимому.
/// </remarks>
public abstract record PackageAssets
{
    private PackageAssets()
    {
    }

    /// <summary>
    /// Assets известны: список папок с TFM. Пустой список — подтверждено, что у пакета нет assets (meta-пакет).
    /// </summary>
    public sealed record Known : PackageAssets
    {
        private readonly ImmutableArray<PackageAssetFolder> _folders;

        /// <summary>Создаёт известный набор папок assets; одна запись на папку.</summary>
        /// <exception cref="ArgumentException">Папка встречается более одного раза.</exception>
        public Known(IEnumerable<PackageAssetFolder> folders)
        {
            ArgumentNullException.ThrowIfNull(folders);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<PackageAssetFolder>();
            foreach (var assetFolder in folders)
            {
                if (assetFolder is null)
                {
                    throw new ArgumentException("Набор assets содержит null.", nameof(folders));
                }

                if (!seen.Add(assetFolder.Folder))
                {
                    throw new ArgumentException(
                        $"Папка assets \"{assetFolder.Folder}\" встречается более одного раза.", nameof(folders));
                }

                list.Add(assetFolder);
            }

            _folders = [.. list.OrderBy(static f => f.Folder, StringComparer.Ordinal)];
        }

        /// <summary>Папки assets с TFM, упорядоченные по имени.</summary>
        public IReadOnlyList<PackageAssetFolder> Folders => _folders;

        /// <summary>TFM, для которых есть lib-assets, или <see langword="null"/>, если папки lib нет.</summary>
        public IReadOnlyList<NuGetFramework>? LibFrameworks
        {
            get
            {
                foreach (var folder in _folders)
                {
                    if (folder.Folder == PackageAssetFolder.Lib)
                    {
                        return folder.Frameworks;
                    }
                }

                return null;
            }
        }

        /// <summary>Равенство по содержимому папок.</summary>
        public bool Equals(Known? other) =>
            other is not null && CollectionEquality.AreEquivalent(_folders, other._folders);

        /// <inheritdoc />
        public override int GetHashCode() => CollectionEquality.GetHash(_folders);
    }

    /// <summary>
    /// Assets неизвестны: не получены из метаданных, не дозагружены из <c>.nupkg</c> — с нормализованной причиной.
    /// </summary>
    public sealed record Unknown : PackageAssets
    {
        /// <summary>Создаёт состояние «неизвестно» с причиной.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Неизвестная причина.</exception>
        public Unknown(MetadataUnavailableReason reason, string? detail = null)
        {
            if (!Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(nameof(reason), reason, "Неизвестная причина неизвестных assets.");
            }

            Reason = reason;
            Detail = detail;
        }

        /// <summary>Нормализованная причина, по которой assets неизвестны.</summary>
        public MetadataUnavailableReason Reason { get; }

        /// <summary>Детали причины — без секретов.</summary>
        public string? Detail { get; }
    }

    /// <summary>Известный набор папок assets.</summary>
    public static PackageAssets FromFolders(IEnumerable<PackageAssetFolder> folders) => new Known(folders);
}

/// <summary>
/// Listed-статус версии (ТЗ §9.2, хранится, если известен). Наличие в списке и метаданные не заменяют
/// подтверждение скачиваемости.
/// </summary>
public enum ListedStatus
{
    /// <summary>Версия опубликована в списке пакета.</summary>
    Listed = 0,

    /// <summary>Версия скрыта из списка (unlisted).</summary>
    Unlisted = 1,

    /// <summary>Статус версии неизвестен.</summary>
    Unknown = 2,
}

/// <summary>
/// Нормализованные метаданные одной версии пакета в одном feed (ТЗ §9.2).
/// </summary>
/// <remarks>
/// Хранит dependency groups для всех TFM, сведения об assets, listed-статус, хеш содержимого и время получения
/// метаданных. Результат проверки скачиваемости хранится отдельно (<see cref="DownloadAvailability"/>):
/// метаданные и listed-статус его не заменяют. Срок жизни метаданных (<see cref="RetrievedAt"/>) независим
/// от TTL доступности (ТЗ §9.4 п. 7).
/// </remarks>
public sealed record PackageVersionMetadata
{
    /// <summary>Создаёт метаданные версии.</summary>
    /// <param name="identity">Версия пакета и feed.</param>
    /// <param name="dependencyGroups">Dependency groups по всем TFM либо признак неизвестности.</param>
    /// <param name="assets">Сведения об assets либо признак неизвестности.</param>
    /// <param name="listed">Listed-статус, если известен.</param>
    /// <param name="contentHash">Хеш содержимого или метаданных, если получен.</param>
    /// <param name="retrievedAt">Время получения метаданных или <see langword="null"/>, если неизвестно.</param>
    public PackageVersionMetadata(
        SourcedPackageIdentity identity,
        DependencyGroupSet dependencyGroups,
        PackageAssets assets,
        ListedStatus listed = ListedStatus.Unknown,
        string? contentHash = null,
        DateTimeOffset? retrievedAt = null)
    {
        if (!Enum.IsDefined(listed))
        {
            throw new ArgumentOutOfRangeException(nameof(listed), listed, "Неизвестный listed-статус.");
        }

        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
        DependencyGroups = dependencyGroups ?? throw new ArgumentNullException(nameof(dependencyGroups));
        Assets = assets ?? throw new ArgumentNullException(nameof(assets));
        Listed = listed;
        ContentHash = contentHash;
        RetrievedAt = retrievedAt;
    }

    /// <summary>Версия пакета и feed, из которого получены метаданные.</summary>
    public SourcedPackageIdentity Identity { get; }

    /// <summary>Dependency groups по всем TFM либо признак неизвестных метаданных.</summary>
    public DependencyGroupSet DependencyGroups { get; }

    /// <summary>Сведения о совместимых assets либо признак неизвестности.</summary>
    public PackageAssets Assets { get; }

    /// <summary>Listed-статус версии, если известен.</summary>
    public ListedStatus Listed { get; }

    /// <summary>Хеш содержимого или метаданных, если получен.</summary>
    public string? ContentHash { get; }

    /// <summary>
    /// Время получения метаданных — для оценки срока жизни метаданных при refresh; <see langword="null"/>,
    /// если неизвестно (например, синтетические данные).
    /// </summary>
    public DateTimeOffset? RetrievedAt { get; }
}
