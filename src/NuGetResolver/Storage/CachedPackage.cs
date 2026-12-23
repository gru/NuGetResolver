using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>
/// Версия, о которой кеш хранит хоть одну запись: адрес и результат проверки скачиваемости — тот же, что отвечает
/// <see cref="FileMetadataSnapshot.GetAvailability"/> по этому адресу, с политикой чтения, применённой при открытии
/// snapshot.
/// </summary>
/// <param name="Identity">Источник, ID и нормализованная версия.</param>
/// <param name="Listed">Версия входит в индекс версий пакета в этом источнике; false у unlisted-версии, от которой осталась запись метаданных, и у версии пакета с повреждённым или отсутствующим индексом.</param>
/// <param name="Availability">Результат проверки скачиваемости; <c>NotChecked</c>, если записи нет.</param>
public sealed record CachedVersion(SourcedPackageIdentity Identity, bool Listed, DownloadAvailability Availability);

/// <summary>
/// Пакет одного источника в кеше: пара «источник + ID», у которой есть индекс версий или хоть одна запись — метаданные
/// версии или результат проверки скачиваемости. Пакет с пустым индексом входит без версий.
/// </summary>
/// <param name="Source">Источник.</param>
/// <param name="Id">ID пакета.</param>
/// <param name="Versions">Версии по возрастанию.</param>
public sealed record CachedPackage(PackageSource Source, PackageId Id, IReadOnlyList<CachedVersion> Versions)
{
    /// <summary>Равенство по источнику, ID и содержимому версий.</summary>
    public bool Equals(CachedPackage? other) =>
        other is not null && Source.Equals(other.Source) && Id.Equals(other.Id) && Versions.SequenceEqual(other.Versions);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Source, Id, Versions.Count);
}

/// <summary>
/// Перечисление кеша из прочитанного содержимого (<see cref="FileSnapshotData"/>) — без чтения файлов: то, что
/// snapshot уже держит в памяти, в порядке источников по приоритету, затем ID; версии пакета — по возрастанию.
/// </summary>
internal static class CacheEnumeration
{
    public static IReadOnlyList<CachedPackage> Build(FileSnapshotData data, DownloadAvailability notChecked)
    {
        // Позиция источника в порядке приоритета. Записей источника вне Sources не бывает — loader их не читает, —
        // но порядок нужен и там: такие источники идут последними, по имени.
        var rank = new Dictionary<PackageSource, int>();
        for (var index = 0; index < data.Sources.Count; index++)
        {
            rank.TryAdd(data.Sources[index], index);
        }

        var packages = new Dictionary<SourcePackageKey, Dictionary<PackageVersion, bool>>();
        foreach (var pair in data.Indexes)
        {
            EnterPackage(pair.Key);
            foreach (var version in pair.Value.Versions)
            {
                EnterVersion(pair.Key, version, listed: true);
            }
        }

        foreach (var identity in data.Metadata.Keys)
        {
            EnterVersion(new SourcePackageKey(identity.Source, identity.Id), identity.Version, listed: false);
        }

        foreach (var identity in data.Availability.Keys)
        {
            EnterVersion(new SourcePackageKey(identity.Source, identity.Id), identity.Version, listed: false);
        }

        var result = new List<CachedPackage>(packages.Count);
        foreach (var pair in packages)
        {
            var versions = new List<CachedVersion>(pair.Value.Count);
            foreach (var version in pair.Value.Keys.OrderBy(static version => version, Comparer<PackageVersion>.Default))
            {
                var identity = new SourcedPackageIdentity(pair.Key.Source, pair.Key.Id, version);
                versions.Add(new CachedVersion(identity, pair.Value[version], AvailabilityOf(identity)));
            }

            result.Add(new CachedPackage(pair.Key.Source, pair.Key.Id, versions));
        }

        result.Sort(ComparePackages);
        return result;

        void EnterPackage(SourcePackageKey package)
        {
            if (!packages.ContainsKey(package))
            {
                packages[package] = [];
            }
        }

        // Версия индекса — listed; версия только с записью метаданных или доступности — тоже часть кеша, но unlisted.
        void EnterVersion(SourcePackageKey package, PackageVersion version, bool listed)
        {
            EnterPackage(package);
            var versions = packages[package];
            versions[version] = listed || versions.GetValueOrDefault(version);
        }

        DownloadAvailability AvailabilityOf(SourcedPackageIdentity identity) =>
            data.Availability.TryGetValue(identity, out var availability) ? availability : notChecked;

        int ComparePackages(CachedPackage left, CachedPackage right)
        {
            var bySource = CompareSources(left.Source, right.Source);
            return bySource != 0 ? bySource : left.Id.CompareTo(right.Id);
        }

        int CompareSources(PackageSource left, PackageSource right)
        {
            var leftRank = rank.GetValueOrDefault(left, int.MaxValue);
            var rightRank = rank.GetValueOrDefault(right, int.MaxValue);
            return leftRank != rightRank ? leftRank.CompareTo(rightRank) : string.CompareOrdinal(left.Name, right.Name);
        }
    }
}
