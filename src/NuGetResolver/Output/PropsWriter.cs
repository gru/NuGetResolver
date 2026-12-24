using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using NuGetResolver.Domain;
using NuGetResolver.Solver;

namespace NuGetResolver.Output;

/// <summary>
/// Вывод результата поиска в <c>Directory.Packages.props</c> (задача 5; ТЗ §5): детерминированный XML по каталогу
/// результата и атомарная запись файла. Зависит только от типов результата Solver'а: без JSON, сети и консоли,
/// единственный I/O — запись файла.
/// </summary>
/// <remarks>
/// <para>Файл начинается сразу с <c>Project</c>, без объявления XML (решение владельца, 2026-12-23 — как в образце
/// §5). Первая группа (<c>ItemGroup Label="Pins"</c>) — дополнительные pins, вторая, без атрибутов, — roots; внутри
/// каждой группы записи отсортированы по ID; группа без записей не пишется. Для MSBuild и NuGet несколько
/// <c>ItemGroup</c> — один набор <c>PackageVersion</c>.</para>
/// <para><c>PropertyGroup</c> не пишется: файл сам не включает центральное управление версиями и transitive pinning —
/// оба свойства задаёт другой props-файл solution (решение владельца, 2026-12-24; образец §5 обновлён).</para>
/// <para>Формат фиксирован: UTF-8 без BOM, переводы строки CRLF, отступ в два пробела, без комментариев и без
/// завершающего пробела — он не зависит от платформы, культуры и порядка записей на входе (T18).</para>
/// </remarks>
public static class PropsWriter
{
    /// <summary>
    /// Значение атрибута MSBuild <c>Label</c> у группы дополнительных pins: сборка и NuGet его игнорируют, он только
    /// называет группу.
    /// </summary>
    public const string PinsGroupLabel = "Pins";

    private const string NewLine = "\r\n";
    private const string Indentation = "  ";

    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Рендерит <c>Directory.Packages.props</c> по каталогу результата поиска (ТЗ §5): <c>Project</c> с группами
    /// записей <c>PackageVersion</c> — по одной на элемент каталога, с его написанием ID и нормализованной версией.
    /// Ключи CPM файл не содержит — см. замечания класса.
    /// </summary>
    /// <param name="catalog">
    /// Записи каталога — <see cref="SearchResult.Catalog"/>: по одной на root и на дополнительный pin; обычные
    /// транзитивные пакеты в него не входят. Порядок на входе не влияет на результат.
    /// </param>
    /// <returns>
    /// Содержимое файла: начинается с <c>Project</c> и заканчивается его закрывающим тегом — без объявления XML и без
    /// завершающего пробела.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="catalog"/> — <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Каталог содержит <see langword="null"/> либо две записи с одним ID (равенство без учёта регистра): «ровно одну
    /// запись на ID» тогда гарантировать нельзя.
    /// </exception>
    public static string Render(IReadOnlyList<CatalogEntry> catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var entries = new CatalogEntry[catalog.Count];
        for (var index = 0; index < catalog.Count; index++)
        {
            entries[index] = catalog[index] ?? throw new ArgumentException("Каталог содержит null.", nameof(catalog));
        }

        Array.Sort(entries, static (left, right) => Comparer<PackageId>.Default.Compare(left.Id, right.Id));
        for (var index = 1; index < entries.Length; index++)
        {
            if (entries[index - 1].Id.Equals(entries[index].Id))
            {
                throw new ArgumentException($"Каталог содержит две записи для «{entries[index].Id.Value}».", nameof(catalog));
            }
        }

        // Записи уже отсортированы по ID: группы наследуют этот порядок.
        var pins = new List<CatalogEntry>();
        var roots = new List<CatalogEntry>();
        foreach (var entry in entries)
        {
            (entry is CatalogEntry.Pin ? pins : roots).Add(entry);
        }

        // Файл — только каталог: PropertyGroup с ключами CPM не пишется, их задаёт другой props-файл solution.
        var project = new XElement("Project");
        AddGroup(project, PinsGroupLabel, pins);
        AddGroup(project, label: null, roots);

        return Serialize(project);
    }

    /// <summary>
    /// Атомарно записывает файл (ТЗ §5, §12): содержимое пишется во временный файл в том же каталоге, поток
    /// закрывается, затем временный файл переименовывается поверх прежнего. Прерванная или неудачная запись оставляет
    /// прежний файл нетронутым: виден либо старый файл, либо новый.
    /// </summary>
    /// <remarks>
    /// Каталог назначения должен существовать — он не создаётся: опечатка в пути должна быть ошибкой, а не новым
    /// деревом каталогов. Времененный файл после сбоя не оставляется.
    /// </remarks>
    /// <param name="path">Путь к файлу; относительный путь разрешается от текущего каталога.</param>
    /// <param name="xml">Содержимое — обычно результат <see cref="Render"/>; кодируется в UTF-8 без BOM.</param>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> или <paramref name="xml"/> — <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="path"/> пуст либо не содержит имени файла.</exception>
    /// <exception cref="IOException">
    /// Записать файл не удалось: каталог назначения недоступен, путь занят каталогом, нет места.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">Нет прав на запись в каталог назначения.</exception>
    public static void WriteAtomically(string path, string xml)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(xml);

        var fullPath = Path.GetFullPath(path);
        if (Path.GetFileName(fullPath).Length == 0)
        {
            throw new ArgumentException("Путь не содержит имени файла.", nameof(path));
        }

        // Временный файл лежит в каталоге итогового файла: переименование не пересекает файловые системы.
        var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var content = Utf8WithoutBom.GetBytes(xml);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content, 0, content.Length);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            // После сбоя временный файл не оставляется; после успешного переименования его уже нет.
            TryDelete(temporaryPath);
        }
    }

    // Группа без записей не пишется; Label есть только у группы pins.
    private static void AddGroup(XElement project, string? label, List<CatalogEntry> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        var group = new XElement("ItemGroup", entries.Select(ToPackageVersion));
        if (label is not null)
        {
            group.Add(new XAttribute("Label", label));
        }

        project.Add(group);
    }

    // Атрибуты строит XElement — экранирование корректно; ID — в написании каталога (у root — секции packages,
    // у pin — индекса пакета), версия — нормализованная, единая для всего файла.
    private static XElement ToPackageVersion(CatalogEntry entry) =>
        new("PackageVersion",
            new XAttribute("Include", entry.Id.Value),
            new XAttribute("Version", entry.Version.ToNormalizedString()));

    // Перевод строки и отступ заданы явно — результат не зависит от перевода строки платформы; StringWriter
    // инвариантной культуры — ничего не форматируется по текущей культуре; объявление XML не пишется.
    private static string Serialize(XElement root)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = Indentation,
            NewLineChars = NewLine,
            OmitXmlDeclaration = true,
        };

        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, settings))
        {
            root.WriteTo(writer);
        }

        return text.ToString();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Не удалось удалить — временный файл остаётся; ошибка записи важнее и уходит вызывающему.
        }
    }
}
