using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>Вид имени, из которого построен ключ кеша.</summary>
internal enum CacheNameKind
{
    /// <summary>Имя источника (ключ NuGet.Config).</summary>
    Source = 0,

    /// <summary>ID пакета.</summary>
    Package = 1,

    /// <summary>Версия пакета.</summary>
    Version = 2,

    /// <summary>Идентификатор контекста доступа.</summary>
    AccessContext = 3,
}

/// <summary>
/// Реестр «ключ кеша → исходное имя» (ТЗ §9.2: не допускать конфликтов регистра). Ключ строится в нижнем регистре,
/// поэтому два имени, отличающиеся только регистром, дали бы один каталог и их данные слились бы; реестр замечает
/// это по именам, сохранённым внутри файлов, и сообщает о конфликте вместо слияния.
/// </summary>
/// <remarks>
/// <para>Состояние процесса не используется: реестр живёт один сеанс — его заполняют заново при открытии snapshot'а
/// (по всем файлам кеша) и при открытии записи (по манифесту и по перезаписываемым файлам).</para>
/// <para>«То же имя» зависит от вида: имена источников и идентификаторы контекста сравниваются ординально (так их
/// сравнивает модель), ID пакетов — как <see cref="PackageId"/> (без учёта регистра), версии — по NuGet.</para>
/// </remarks>
internal sealed class CacheNameRegistry
{
    private readonly Dictionary<(CacheNameKind Kind, string Key), Entry> _entries = [];

    private readonly record struct Entry(string Identity, string Name, string Where);

    /// <summary>Источник, записанный под ключом.</summary>
    /// <exception cref="CacheException">Под тем же ключом уже записан источник с другим именем.</exception>
    public void RegisterSource(string key, string name, string where) =>
        Register(CacheNameKind.Source, key, name, name, where, "источник");

    /// <summary>Пакет, записанный под ключом.</summary>
    /// <exception cref="CacheException">Под тем же ключом уже записан другой пакет.</exception>
    public void RegisterPackage(string key, PackageId id, string where) =>
        Register(CacheNameKind.Package, key, id.NormalizedValue, id.Value, where, "пакет");

    /// <summary>Версия, записанная под ключом.</summary>
    /// <exception cref="CacheException">Под тем же ключом уже записана другая версия.</exception>
    public void RegisterVersion(string key, PackageVersion version, string where) =>
        Register(CacheNameKind.Version, key, version.ToNormalizedString(), version.ToNormalizedString(), where, "версия");

    /// <summary>Контекст доступа, записанный под ключом.</summary>
    /// <exception cref="CacheException">Под тем же ключом уже записан другой контекст доступа.</exception>
    public void RegisterAccessContext(string key, string id, string where) =>
        Register(CacheNameKind.AccessContext, key, id, id, where, "контекст доступа");

    private void Register(CacheNameKind kind, string key, string identity, string name, string where, string what)
    {
        if (_entries.TryGetValue((kind, key), out var existing))
        {
            if (string.Equals(existing.Identity, identity, StringComparison.Ordinal))
            {
                return;
            }

            throw new CacheException(
                $"Ключ кеша «{key}» занят двумя разными именами: {what} «{name}» ({where}) и {what} «{existing.Name}» ({existing.Where}). " +
                "Данные разных имён не сливаются: используйте прежнее написание имени или удалите каталог кеша.");
        }

        _entries[(kind, key)] = new Entry(identity, name, where);
    }
}
