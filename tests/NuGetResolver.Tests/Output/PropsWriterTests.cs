using System.Globalization;
using System.Text;
using System.Xml.Linq;
using NuGetResolver.Domain;
using NuGetResolver.Output;
using NuGetResolver.Solver;
using NuGetResolver.Tests.Storage;
using NuGetResolver.Tests.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;
using static NuGetResolver.Tests.Solver.SearchScenarioHelpers;

namespace NuGetResolver.Tests.Output;

/// <summary>
/// Вывод <c>Directory.Packages.props</c> (задача 5; ТЗ §5, §13 — T13, T17, T18, T23): образец §5 побайтово,
/// детерминированность, настоящий каталог поиска, атомарная запись и неудачная запись без ущерба для прежнего файла.
/// Вид файла — решения владельца: без объявления XML, первой идёт именованная группа pins.
/// </summary>
public sealed class PropsWriterTests
{
    private const string T13Fixture = "t13-root-also-transitive.json";
    private const string T17Fixture = SearchFixtureScenarios.T17Fixture;

    // Строки <PropertyGroup> — одинаковы во всех файлах.
    private static readonly string[] PropertyGroupLines =
    [
        "  <PropertyGroup>",
        "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>",
        "    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>",
        "  </PropertyGroup>",
    ];

    // Образец ТЗ §5: файл начинается сразу с Project, один ItemGroup без атрибутов, без перевода строки в конце.
    private static readonly string[] SampleLines =
    [
        "<Project>",
        .. PropertyGroupLines,
        "  <ItemGroup>",
        "    <PackageVersion Include=\"PackageA\" Version=\"5.0.0\" />",
        "    <PackageVersion Include=\"PackageB\" Version=\"3.2.0\" />",
        "    <PackageVersion Include=\"PackageC\" Version=\"5.0.0\" />",
        "    <PackageVersion Include=\"PackageD\" Version=\"2.10.0\" />",
        "  </ItemGroup>",
        "</Project>",
    ];

    private static readonly string SampleXml = string.Join("\r\n", SampleLines);

    private static CatalogEntry[] SampleCatalog() =>
    [
        Root("PackageA", "5.0.0"), Root("PackageB", "3.2.0"), Root("PackageC", "5.0.0"), Root("PackageD", "2.10.0"),
    ];

    private static TestRequirementsBuilder ExampleOfSection7(OptimizationStrategy strategy) =>
        TestRequirements.Roots(("A", "*"), ("B", "*")).Constraints(("C", "[2.10.0,)")).Optimization(strategy);

    // ---- Образец §5 побайтово ----

    [Fact]
    public void The_sample_of_spec_section_5_is_rendered_byte_for_byte()
    {
        var xml = PropsWriter.Render(SampleCatalog());

        Assert.Equal(SampleLines, Lines(xml));
        Assert.StartsWith("<Project>", xml);
        Assert.EndsWith("</Project>", xml);
    }

    // ---- Группы: pins первой с Label, roots второй без атрибутов; сортировка по ID внутри группы ----

    [Fact]
    public void Pins_come_first_in_a_labelled_group_then_roots_in_a_plain_group_each_sorted_by_id()
    {
        CatalogEntry[] catalog =
        [
            Root("packageb", "4.0.0"), Root("PackageA", "5.0.0"), Pin("PackageC", "2.10.0"), Pin("packaged", "1.0.0"),
        ];

        var xml = PropsWriter.Render(catalog);

        Assert.Equal(
        [
            "<Project>",
            .. PropertyGroupLines,
            "  <ItemGroup Label=\"Pins\">",
            "    <PackageVersion Include=\"PackageC\" Version=\"2.10.0\" />",
            "    <PackageVersion Include=\"packaged\" Version=\"1.0.0\" />",
            "  </ItemGroup>",
            "  <ItemGroup>",
            "    <PackageVersion Include=\"PackageA\" Version=\"5.0.0\" />",
            "    <PackageVersion Include=\"packageb\" Version=\"4.0.0\" />",
            "  </ItemGroup>",
            "</Project>",
        ], Lines(xml));
    }

    [Fact]
    public void A_group_without_entries_is_not_written()
    {
        // Только roots: группы pins нет и пустой группы нет — файл как образец §5.
        Assert.Equal(SampleLines, Lines(PropsWriter.Render(SampleCatalog())));

        // Пустой каталог: один PropertyGroup.
        Assert.Equal(["<Project>", .. PropertyGroupLines, "</Project>"], Lines(PropsWriter.Render([])));
    }

    // ---- T18: повторный запуск с тем же snapshot — побайтово идентичный XML ----

    [Fact]
    public void T18_The_input_order_of_the_catalog_does_not_change_the_xml()
    {
        CatalogEntry[] shuffled =
        [
            Root("PackageC", "5.0.0"), Root("PackageD", "2.10.0"), Root("PackageA", "5.0.0"), Root("PackageB", "3.2.0"),
        ];

        Assert.Equal(SampleXml, PropsWriter.Render(shuffled));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public void T18_Rendering_does_not_depend_on_the_current_culture(string cultureName)
    {
        // В турецкой культуре «i» и «I» — не пара «строчная/прописная», в немецкой «ß» сортируется как «ss».
        var previous = CultureInfo.CurrentCulture;
        string xml;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            xml = PropsWriter.Render(SampleCatalog());
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        Assert.Equal(SampleXml, xml);
    }

    [Fact]
    public void T18_A_repeated_run_on_the_same_snapshot_writes_byte_identical_files()
    {
        using var directory = new CacheTestDirectory();
        var path = Path.Combine(directory.TestRoot, "Directory.Packages.props");
        var first = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));
        var second = Search(RepositoryFixtures.Load(T17Fixture).Snapshot, ExampleOfSection7(OptimizationStrategy.Latest));
        var firstXml = PropsWriter.Render(first.Catalog);
        var secondXml = PropsWriter.Render(second.Catalog);
        Assert.Equal(firstXml, secondXml);

        PropsWriter.WriteAtomically(path, firstXml);
        var firstBytes = File.ReadAllBytes(path);
        PropsWriter.WriteAtomically(path, secondXml);

        Assert.Equal(firstBytes, File.ReadAllBytes(path));
        Assert.Equal(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(firstXml), firstBytes);
    }

    // ---- T17: minimal против latest — настоящий каталог поиска ----

    [Fact]
    public void T17_Latest_renders_the_pin_in_the_first_group_and_the_roots_in_the_second()
    {
        // ТЗ §7: «latest: A 5.0.0, B 4.0.0, дополнительный pin C 2.10.0»; транзитивный E в props не попадает.
        var result = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Latest));

        var xml = PropsWriter.Render(result.Catalog);

        Assert.Equal(
        [
            "<Project>",
            .. PropertyGroupLines,
            "  <ItemGroup Label=\"Pins\">",
            "    <PackageVersion Include=\"C\" Version=\"2.10.0\" />",
            "  </ItemGroup>",
            "  <ItemGroup>",
            "    <PackageVersion Include=\"A\" Version=\"5.0.0\" />",
            "    <PackageVersion Include=\"B\" Version=\"4.0.0\" />",
            "  </ItemGroup>",
            "</Project>",
        ], Lines(xml));
        AssertWrittenEntries(result, xml);
    }

    [Fact]
    public void T17_Minimal_renders_only_the_roots_and_no_pins_group()
    {
        // ТЗ §7: «minimal: A 5.0.0, B 3.0.0 (C естественно 3.0.0, дополнительных pins нет)».
        var result = Search(T17Fixture, ExampleOfSection7(OptimizationStrategy.Minimal));

        var xml = PropsWriter.Render(result.Catalog);

        Assert.Equal(
        [
            "<Project>",
            .. PropertyGroupLines,
            "  <ItemGroup>",
            "    <PackageVersion Include=\"A\" Version=\"5.0.0\" />",
            "    <PackageVersion Include=\"B\" Version=\"3.0.0\" />",
            "  </ItemGroup>",
            "</Project>",
        ], Lines(xml));
        AssertWrittenEntries(result, xml);
    }

    // ---- T13: root одновременно транзитивен — остаётся в выходном каталоге одной записью ----

    [Fact]
    public void T13_Root_that_is_also_transitive_is_written_once()
    {
        var result = Search(T13Fixture, TestRequirements.Roots(("PackageA", "*"), ("PackageB", "*")));

        var xml = PropsWriter.Render(result.Catalog);

        Assert.Equal(
        [
            "<Project>",
            .. PropertyGroupLines,
            "  <ItemGroup>",
            "    <PackageVersion Include=\"PackageA\" Version=\"3.0.0\" />",
            "    <PackageVersion Include=\"PackageB\" Version=\"2.0.0\" />",
            "  </ItemGroup>",
            "</Project>",
        ], Lines(xml));
        AssertWrittenEntries(result, xml);
    }

    // ---- Неверные аргументы ----

    [Fact]
    public void A_null_catalog_is_an_argument_error()
    {
        Assert.Throws<ArgumentNullException>(() => PropsWriter.Render(null!));
    }

    [Fact]
    public void A_null_entry_or_a_repeated_id_is_an_argument_error()
    {
        Assert.Throws<ArgumentException>(() => PropsWriter.Render([Root("A", "1.0.0"), null!]));
        Assert.Throws<ArgumentException>(() => PropsWriter.Render([Root("A", "1.0.0"), Root("a", "2.0.0")]));
        Assert.Throws<ArgumentException>(() => PropsWriter.Render([Root("A", "1.0.0"), Pin("A", "2.0.0")]));
    }

    [Fact]
    public void WriteAtomically_rejects_an_empty_path_a_path_without_file_name_or_null_content()
    {
        Assert.Throws<ArgumentNullException>(() => PropsWriter.WriteAtomically(null!, SampleXml));
        Assert.Throws<ArgumentException>(() => PropsWriter.WriteAtomically(string.Empty, SampleXml));
        Assert.Throws<ArgumentNullException>(() => PropsWriter.WriteAtomically("Directory.Packages.props", null!));
        Assert.Throws<ArgumentException>(() => PropsWriter.WriteAtomically("Directory.Packages.props" + Path.DirectorySeparatorChar, SampleXml));
    }

    // ---- Успешная запись: UTF-8 без BOM, CRLF, замена целиком, без временных файлов ----

    [Fact]
    public void WriteAtomically_writes_utf8_without_bom_with_crlf_and_leaves_no_temp_file()
    {
        using var directory = new CacheTestDirectory();
        var path = Path.Combine(directory.TestRoot, "Directory.Packages.props");

        PropsWriter.WriteAtomically(path, SampleXml);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(SampleXml), bytes);
        Assert.Equal((byte)'<', bytes[0]);
        Assert.Equal(["Directory.Packages.props"], directory.FilesUnder(directory.TestRoot));
    }

    [Fact]
    public void WriteAtomically_replaces_an_existing_file_as_a_whole()
    {
        using var directory = new CacheTestDirectory();
        var path = Path.Combine(directory.TestRoot, "Directory.Packages.props");
        File.WriteAllText(path, "<Project>old</Project>");

        PropsWriter.WriteAtomically(path, SampleXml);

        Assert.Equal(SampleLines, Lines(File.ReadAllText(path)));
        Assert.Equal(["Directory.Packages.props"], directory.FilesUnder(directory.TestRoot));
    }

    [Fact]
    public void A_missing_destination_directory_is_an_error_and_is_not_created()
    {
        using var directory = new CacheTestDirectory();
        var path = Path.Combine(directory.TestRoot, "missing", "Directory.Packages.props");

        Assert.ThrowsAny<IOException>(() => PropsWriter.WriteAtomically(path, SampleXml));

        Assert.Empty(Directory.GetFileSystemEntries(directory.TestRoot));
    }

    // ---- T23: неудачная запись не портит прежний результат и не оставляет временных файлов ----

    // Временный файл лежит в каталоге итогового файла (переименование не пересекает файловые системы): каталог,
    // закрытый на запись, не принимает новую запись, а прежний файл остаётся побайтово прежним.
    [Fact]
    public void T23_A_locked_directory_keeps_the_existing_file_and_leaves_no_temp_file()
    {
        using var directory = new CacheTestDirectory();
        var path = Path.Combine(directory.TestRoot, "Directory.Packages.props");
        PropsWriter.WriteAtomically(path, SampleXml);
        var before = File.ReadAllBytes(path);
        File.SetAttributes(directory.TestRoot, FileAttributes.ReadOnly);
        try
        {
            if (CanWriteInto(directory.TestRoot))
            {
                // Права не действуют (например, процесс запущен от root): проверка ничего не доказывает.
                return;
            }

            var error = Record.Exception(() => PropsWriter.WriteAtomically(path, "<Project>new</Project>"));

            AssertIoError(error);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(["Directory.Packages.props"], directory.FilesUnder(directory.TestRoot));
        }
        finally
        {
            File.SetAttributes(directory.TestRoot, FileAttributes.Normal);
        }
    }

    [Fact]
    public void T23_A_path_occupied_by_a_directory_is_left_alone_and_leaves_no_temp_file()
    {
        using var directory = new CacheTestDirectory();
        var path = Path.Combine(directory.TestRoot, "Directory.Packages.props");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "marker"), "keep");

        var error = Record.Exception(() => PropsWriter.WriteAtomically(path, SampleXml));

        AssertIoError(error);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(path, "marker")));
        Assert.Equal(["Directory.Packages.props", "Directory.Packages.props/marker"], directory.EntriesUnder(directory.TestRoot));
    }

    private static CatalogEntry Root(string id, string version, int rank = 0) =>
        new CatalogEntry.Root(Id(id), Version(version), rank);

    private static CatalogEntry Pin(string id, string version) =>
        new CatalogEntry.Pin(
            Id(id),
            Version(version),
            new PinJustification(
                PinReasonKind.UserConstraint, Proven: true, WithoutPin: [],
                new Diagnostic(DiagnosticSeverity.Info, DiagnosticCode.PinAdded, "Добавлен дополнительный pin.")));

    private static string[] Lines(string xml) => xml.Split("\r\n");

    /// <summary>Записи файла «ID версия» в порядке файла.</summary>
    private static (string Id, string Version)[] Entries(string xml) =>
        [.. XDocument.Parse(xml).Descendants("PackageVersion")
            .Select(entry => (entry.Attribute("Include")!.Value, entry.Attribute("Version")!.Value))];

    // В файле ровно записи каталога — ни потерянных, ни лишних (транзитивные пакеты не выводятся).
    private static void AssertWrittenEntries(SearchResult result, string xml) =>
        Assert.Equal([.. CatalogOf(result).Order()], [.. Entries(xml).Order()]);

    // Ошибка записи — ошибка ввода-вывода или прав доступа, без обёрток в типы других слоёв.
    private static void AssertIoError(Exception? error) =>
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());

    private static bool CanWriteInto(string directory)
    {
        var probe = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
