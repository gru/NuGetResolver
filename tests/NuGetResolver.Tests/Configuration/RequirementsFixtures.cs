namespace NuGetResolver.Tests.Configuration;

/// <summary>
/// JSON-фикстуры <c>requirements.json</c> (ТЗ §4.1): файлы в
/// <c>tests/NuGetResolver.Tests/Fixtures/requirements/</c>.
/// </summary>
/// <remarks>
/// <para>Файлы с префиксом <c>valid-</c> — корректный ввод, который обязан разбираться; с префиксом
/// <c>invalid-</c> — ввод, который обязан отклоняться со статусом <c>InvalidInput</c>. Каждый файл закреплён
/// тестом в <see cref="RequirementsFixtureTests"/>; перечень файлов проверяет
/// <c>Fixture_directory_contains_exactly_the_expected_files</c>.</para>
/// <para>Каталог ищется от каталога сборки тестов вверх до корня решения (по <c>NuGetResolver.sln</c>), поэтому
/// тесты не зависят от текущего каталога запуска и файлы не нужно копировать в выходной каталог.</para>
/// </remarks>
internal static class RequirementsFixtures
{
    private const string RelativePath = "tests/NuGetResolver.Tests/Fixtures/requirements";

    /// <summary>Пример из ТЗ §4.1 — байт-в-байт.</summary>
    public const string SpecExample = "valid-spec-example.json";

    /// <summary>Только обязательные поля: остальное — значения по умолчанию.</summary>
    public const string OnlyRequiredFields = "valid-only-required-fields.json";

    /// <summary>То же, что <see cref="OnlyRequiredFields"/>, но с BOM UTF-8 и переводами строк CRLF.</summary>
    public const string Utf8BomCrlf = "valid-utf8-bom-crlf.json";

    /// <summary>Явные настройки: net10.0, «latest», разрешённые prerelease.</summary>
    public const string LatestWithPrerelease = "valid-latest-with-prerelease.json";

    /// <summary>Все формы диапазонов ТЗ §4.2 в одном файле.</summary>
    public const string RangeForms = "valid-range-forms.json";

    /// <summary>Один ID в обеих секциях в разном регистре (T03).</summary>
    public const string OneIdInBothSections = "valid-one-id-in-both-sections.json";

    /// <summary>Непересекающиеся диапазоны одного ID в двух секциях — корректный ввод (T03).</summary>
    public const string DisjointRangesInBothSections = "valid-disjoint-ranges-in-both-sections.json";

    /// <summary>Все корректные фикстуры.</summary>
    public static readonly string[] ValidFiles =
    [
        SpecExample,
        OnlyRequiredFields,
        Utf8BomCrlf,
        LatestWithPrerelease,
        RangeForms,
        OneIdInBothSections,
        DisjointRangesInBothSections,
    ];

    /// <summary>Каталог фикстур.</summary>
    public static string DirectoryPath { get; } = Locate();

    /// <summary>Полный путь к фикстуре.</summary>
    public static string PathOf(string name) => Path.Combine(DirectoryPath, name);

    /// <summary>Строки фикстуры (независимо от окончания строк LF или CRLF).</summary>
    public static string[] ReadLines(string name) => File.ReadAllLines(PathOf(name));

    /// <summary>Имена всех JSON-файлов каталога в ординальном порядке.</summary>
    public static string[] ListFileNames() =>
        [.. System.IO.Directory.GetFiles(DirectoryPath, "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    private static string Locate()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "NuGetResolver.sln")))
            {
                continue;
            }

            var fixtures = Path.Combine(directory.FullName, RelativePath);
            if (!System.IO.Directory.Exists(fixtures))
            {
                throw new DirectoryNotFoundException($"Каталог фикстур не найден: {fixtures}.");
            }

            return fixtures;
        }

        throw new DirectoryNotFoundException(
            "Над каталогом сборки тестов не найден корень решения с NuGetResolver.sln — фикстуры недоступны.");
    }
}
