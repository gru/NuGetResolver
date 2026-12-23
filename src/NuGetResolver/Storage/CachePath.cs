using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NuGetResolver.Domain;

namespace NuGetResolver.Storage;

/// <summary>
/// Безопасные ключи файлов и каталогов кеша (ТЗ §9.2: нормализовать пути, не допускать path traversal и конфликтов
/// регистра). Имена источников, ID пакетов, версии и идентификаторы контекста доступа никогда не становятся частями
/// пути как есть — только через ключ, построенный здесь.
/// </summary>
/// <remarks>
/// <para>Правило ключа: нижний регистр (invariant); каждый символ вне <c>[a-z0-9._-]</c> кодируется percent-encoding
/// по UTF-8 (сам «%» — как <c>%25</c>, поэтому закодированную последовательность нельзя подделать буквальным текстом);
/// итог состоит только из символов <c>[a-z0-9._-]</c> и escape-последовательностей <c>%XX</c> (строчные цифры) —
/// то есть из класса <c>^[a-z0-9._-]+$</c> плюс percent-encoding, без единого сырого символа вне его — и не совпадает
/// с «.» или «..» (иначе добавляется «_»). Ключ всегда состоит только из символов нижнего регистра ASCII, поэтому
/// на файловых системах без учёта регистра два разных ключа не могут столкнуться, а разделителей пути и NUL в нём
/// не бывает.</para>
/// <para>Ключ пакета строится из нормализованного написания ID (<see cref="PackageId.NormalizedValue"/>) с приведением
/// к нижнему регистру только ASCII-букв: он согласован с равенством <see cref="PackageId"/> (равные ID в любом регистре —
/// один каталог, разные — разные), тогда как приведение исходного текста к нижнему регистру на не-ASCII буквах с
/// равенством расходится («µ» и «Μ» равны, «K» U+212A и «K» — нет). Не-ASCII буквы всё равно кодируются percent-encoding.
/// Ключ версии — из нормализованной строки версии: равные по NuGet версии дают один файл.</para>
/// <para>Разные имена, дающие один ключ (отличие только регистром), здесь не различаются — их обнаруживают запись
/// и открытие snapshot'а по именам, сохранённым внутри файлов (<c>CacheNameRegistry</c>).</para>
/// </remarks>
public static class CachePath
{
    /// <summary>Имя файла манифеста в корне кеша.</summary>
    internal const string ManifestFile = "manifest.json";

    /// <summary>Каталог состояний источников.</summary>
    internal const string SourcesDirectory = "sources";

    /// <summary>Каталог индексов версий и метаданных версий.</summary>
    internal const string PackagesDirectory = "packages";

    /// <summary>Каталог результатов проверки скачиваемости.</summary>
    internal const string AvailabilityDirectory = "availability";

    /// <summary>Имя файла индекса версий пакета в источнике.</summary>
    internal const string IndexFile = "index.json";

    /// <summary>Расширение JSON-файлов кеша.</summary>
    internal const string JsonExtension = ".json";

    /// <summary>Окончание временного файла атомарной записи.</summary>
    internal const string TempSuffix = ".tmp";

    // Ключ: символы [a-z0-9._-] и escape-последовательности percent-encoding «%XX» строчными цифрами. Сам «%» в класс
    // [a-z0-9._-] не входит, поэтому закодированное имя соответствует классу вместе с escape-последовательностями.
    private static readonly Regex KeyPattern = new("^(?:[a-z0-9._-]|%[0-9a-f]{2})+$", RegexOptions.CultureInvariant);

    // Временный файл атомарной записи: <имя файла>.<32 шестнадцатеричные цифры>.tmp — в том же каталоге, что и итоговый файл.
    private static readonly Regex TempFilePattern = new(@"^.+\.[0-9a-f]{32}\.tmp$", RegexOptions.CultureInvariant);

    /// <summary>Ключ источника по ключу NuGet.Config (имени источника).</summary>
    /// <exception cref="ArgumentException">Имя пусто или состоит только из пробельных символов.</exception>
    public static string SourceKey(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Build(name.ToLowerInvariant(), nameof(name));
    }

    /// <summary>Ключ каталога пакета по ID.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> — <see langword="null"/>.</exception>
    public static string PackageKey(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Build(AsciiLower(id.NormalizedValue), nameof(id));
    }

    /// <summary>Ключ файла версии.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="version"/> — <see langword="null"/>.</exception>
    public static string VersionKey(PackageVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return Build(version.ToNormalizedString(), nameof(version));
    }

    /// <summary>Ключ каталога контекста доступа: по идентификатору контекста, никогда по секрету.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> — <see langword="null"/>.</exception>
    public static string AccessKey(AccessContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Build(context.Id.ToLowerInvariant(), nameof(context));
    }

    /// <summary>Соответствует ли текст правилу ключа.</summary>
    internal static bool IsKey(string text) => KeyPattern.IsMatch(text);

    /// <summary>Является ли имя файла оставшимся временным файлом атомарной записи.</summary>
    internal static bool IsTempFile(string fileName) => TempFilePattern.IsMatch(fileName);

    /// <summary>Файл состояния источника.</summary>
    internal static string SourceStateFile(string sourceKey) => $"{SourcesDirectory}/{sourceKey}{JsonExtension}";

    /// <summary>Каталог данных источника: индексы и метаданные всех его пакетов.</summary>
    internal static string SourcePackageDirectory(string sourceKey) => $"{PackagesDirectory}/{sourceKey}";

    /// <summary>Каталог пакета в источнике.</summary>
    internal static string PackageDirectory(string sourceKey, string idKey) => $"{SourcePackageDirectory(sourceKey)}/{idKey}";

    /// <summary>Файл индекса версий.</summary>
    internal static string IndexFileOf(string sourceKey, string idKey) => $"{PackageDirectory(sourceKey, idKey)}/{IndexFile}";

    /// <summary>Файл метаданных версии.</summary>
    internal static string VersionFileOf(string sourceKey, string idKey, string versionKey) =>
        $"{PackageDirectory(sourceKey, idKey)}/{versionKey}{JsonExtension}";

    /// <summary>Каталог результатов проверки скачиваемости одного источника в контексте доступа.</summary>
    internal static string SourceAvailabilityDirectory(string accessKey, string sourceKey) => $"{AvailabilityDirectory}/{accessKey}/{sourceKey}";

    /// <summary>Файл результата проверки скачиваемости.</summary>
    internal static string AvailabilityFileOf(string accessKey, string sourceKey, string idKey, string versionKey) =>
        $"{SourceAvailabilityDirectory(accessKey, sourceKey)}/{idKey}/{versionKey}{JsonExtension}";

    /// <summary>Относительный путь кеша с «/» превращает в полный путь файловой системы внутри корня кеша.</summary>
    /// <exception cref="CacheException">Путь выходит за пределы корня кеша.</exception>
    internal static string ToSystemPath(string rootFullPath, string relativePath)
    {
        var combined = Path.GetFullPath(Path.Combine(rootFullPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(RootPrefix(rootFullPath), StringComparison.Ordinal))
        {
            throw new CacheException($"Путь «{relativePath}» выходит за пределы корня кеша.", path: relativePath);
        }

        return combined;
    }

    /// <summary>Относительный путь файла кеша с разделителем «/».</summary>
    internal static string RelativePath(string rootFullPath, string fullPath) =>
        fullPath[RootPrefix(rootFullPath).Length..].Replace(Path.DirectorySeparatorChar, '/');

    // Нижний регистр только для ASCII-букв: не-ASCII буквы приведение к нижнему регистру смешало бы там, где
    // равенство ID их различает.
    private static string AsciiLower(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= 'A' and <= 'Z')
            {
                chars[i] = (char)(chars[i] + ('a' - 'A'));
            }
        }

        return new string(chars);
    }

    private static string RootPrefix(string rootFullPath) =>
        rootFullPath.EndsWith(Path.DirectorySeparatorChar) ? rootFullPath : rootFullPath + Path.DirectorySeparatorChar;

    private static string Build(string lowercased, string parameterName)
    {
        var builder = new StringBuilder(lowercased.Length);
        var text = lowercased.AsSpan();
        Span<byte> bytes = stackalloc byte[4];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-')
            {
                builder.Append(c);
                continue;
            }

            // Суррогатная пара кодируется по кодовым единицам UTF-16: последовательность байтов та же, что у символа целиком.
            var count = Encoding.UTF8.GetBytes(text.Slice(i, 1), bytes);
            for (var j = 0; j < count; j++)
            {
                builder.Append('%').Append(bytes[j].ToString("x2", CultureInfo.InvariantCulture));
            }
        }

        if (builder.Length == 0)
        {
            throw new ArgumentException("Ключ кеша не может быть пустым.", parameterName);
        }

        var key = builder.ToString();
        return key is "." or ".." ? key + "_" : key;
    }
}
