using NuGet.Frameworks;
using NuGetResolver.Configuration;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Configuration;

/// <summary>
/// Файловые фикстуры <c>requirements.json</c> из <c>tests/NuGetResolver.Tests/Fixtures/requirements/</c>
/// (ТЗ §4.1–4.2, §13): корректные файлы читаются через <see cref="RequirementsFile"/> в ожидаемую модель,
/// некорректные отклоняются со статусом <c>InvalidInput</c>, указывая строку и колонку проблемы.
/// </summary>
/// <remarks>
/// Строка и колонка в <c>InvalidFiles</c> — позиция первого символа проблемного токена (с единицы, колонка в
/// символах), вычисленная по тексту файла, а не по выводу парсера. Полный перечень файлов закреплён тестом
/// <c>Fixture_directory_contains_exactly_the_expected_files</c>: каждый файл обязан быть проверен.
/// </remarks>
public sealed class RequirementsFixtureTests
{
    private const string SpecExample = RequirementsFixtures.SpecExample;

    /// <summary>Пример из ТЗ §4.1 — построчно, как в спецификации.</summary>
    private static readonly string[] SpecExampleLines =
    [
        "{",
        "  \"targetFramework\": \"net8.0\",",
        "  \"optimization\": \"minimal\",",
        "  \"allowPrerelease\": false,",
        "  \"packages\": {",
        "    \"PackageA\": \"*\",",
        "    \"PackageB\": \"[3.0.0,4.0.0)\",",
        "    \"PackageC\": \"[5.0.0]\"",
        "  },",
        "  \"constraints\": {",
        "    \"PackageD\": \"[2.10.0,)\",",
        "    \"PackageE\": \"(2.0.0,)\",",
        "    \"PackageF\": \"(,4.0.0)\"",
        "  }",
        "}",
    ];

    /// <summary>Некорректная фикстура: где в файле проблема и что сообщение обязано назвать.</summary>
    private readonly record struct InvalidFixture(string Name, string? Path, int? Line, int? Column, string[] MessageAnchors);

    /// <summary>
    /// Все некорректные фикстуры: ожидаемый путь в JSON, строка и колонка первого символа проблемного токена
    /// (или <see langword="null"/>, если места нет) и части сообщения — имена полей и значения из самого файла.
    /// </summary>
    private static readonly InvalidFixture[] InvalidFiles =
    [
        // --- JSON и структура документа
        new("invalid-malformed-json.json", "$.packages", 5, 3, ["JSON"]),
        new("invalid-missing-target-framework.json", "$.targetFramework", null, null, ["targetFramework"]),
        new("invalid-missing-packages.json", "$.packages", null, null, ["packages"]),
        new("invalid-empty-packages.json", "$.packages", null, null, ["packages"]),
        new("invalid-packages-not-an-object.json", "$.packages", 3, 15, ["packages"]),
        new("invalid-root-is-null.json", "$", 1, 1, ["targetFramework", "packages"]),
        new("invalid-root-is-array.json", "$", 1, 1, ["targetFramework", "packages"]),
        new("invalid-unknown-root-field.json", "$.sources", 6, 3, ["sources", "packages", "constraints", "optimization", "allowPrerelease"]),
        new("invalid-unknown-field-in-section-entry.json", """$.packages["PackageA"]""", 4, 17, ["PackageA", "packages"]),

        // --- Необязательные поля
        new("invalid-unknown-optimization.json", "$.optimization", 3, 19, ["fastest", "minimal", "latest"]),
        new("invalid-optimization-not-string.json", "$.optimization", 3, 19, ["optimization"]),
        new("invalid-allow-prerelease-not-bool.json", "$.allowPrerelease", 3, 22, ["allowPrerelease"]),

        // --- TFM и диапазоны
        new("invalid-target-framework.json", "$.targetFramework", 2, 22, ["targetFramework", "garbage"]),
        new("invalid-target-framework-empty.json", "$.targetFramework", 2, 22, ["targetFramework"]),
        new("invalid-target-framework-trailing-space.json", "$.targetFramework", 2, 22, ["net8.0 "]),
        new("invalid-version-range-unterminated.json", """$.packages["PackageA"]""", 4, 17, ["[1.0.0"]),
        new("invalid-version-range-not-a-version.json", """$.packages["PackageA"]""", 4, 17, ["abc"]),
        new("invalid-version-range-empty.json", """$.packages["PackageA"]""", 4, 17, ["packages"]),
        new("invalid-floating-range.json", """$.packages["PackageA"]""", 4, 17, ["1.0.0-*", "floating"]),

        // --- Политика prerelease, дубликаты, кодировка
        new("invalid-prerelease-under-default-policy.json", """$.packages["PackageA"]""", 4, 17, ["5.0.0-beta", "allowPrerelease"]),
        new("invalid-prerelease-under-explicit-false.json", """$.packages["PackageA"]""", 5, 17, ["5.0.0-beta", "allowPrerelease"]),
        new("invalid-duplicate-id-after-case-normalization.json", """$.packages["packagea"]""", 5, 5, ["packagea", "PackageA"]),
        new("invalid-duplicate-json-key.json", """$.packages["PackageA"]""", 5, 5, ["PackageA"]),
        new("invalid-utf16-with-bom.json", null, null, null, ["UTF-8"]),
    ];

    /// <summary>Строки теории: файл, путь, строка, колонка, части сообщения.</summary>
    public static IEnumerable<object?[]> InvalidFixtures() =>
        [.. InvalidFiles.Select(fixture => new object?[] { fixture.Name, fixture.Path, fixture.Line, fixture.Column, fixture.MessageAnchors })];

    // --- Пример из ТЗ §4.1 -------------------------------------------------------------------------------------------

    [Fact]
    public void Spec_example_fixture_is_exactly_the_example_from_the_spec()
    {
        Assert.Equal(SpecExampleLines, RequirementsFixtures.ReadLines(SpecExample));
    }

    [Fact]
    public void Spec_example_targetFramework_is_NuGetFramework_net8_0()
    {
        Assert.Equal(NuGetFramework.Parse("net8.0"), Load(SpecExample).TargetFramework);
    }

    [Fact]
    public void Spec_example_reads_the_explicit_minimal_and_false()
    {
        var requirements = Load(SpecExample);

        Assert.Equal((OptimizationStrategy.Minimal, PrereleasePolicy.Disallowed), (requirements.Optimization, requirements.Prerelease));
    }

    [Fact]
    public void Spec_example_roots_keep_their_ranges()
    {
        Assert.Equal(
            [("PackageA", "(, )"), ("PackageB", "[3.0.0, 4.0.0)"), ("PackageC", "[5.0.0, 5.0.0]")],
            Load(SpecExample).Roots.Select(root => (root.Id.Value, root.Range.ToString())).ToArray());
    }

    [Fact]
    public void Spec_example_constraint_only_entries_keep_their_ranges()
    {
        Assert.Equal(
            [("PackageD", "[2.10.0, )"), ("PackageE", "(2.0.0, )"), ("PackageF", "(, 4.0.0)")],
            Load(SpecExample).Constraints.Select(constraint => (constraint.Id.Value, constraint.Range.ToString())).ToArray());
    }

    // --- Корректные фикстуры -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(RequirementsFixtures.SpecExample)]
    [InlineData(RequirementsFixtures.OnlyRequiredFields)]
    [InlineData(RequirementsFixtures.Utf8BomCrlf)]
    [InlineData(RequirementsFixtures.LatestWithPrerelease)]
    [InlineData(RequirementsFixtures.RangeForms)]
    [InlineData(RequirementsFixtures.OneIdInBothSections)]
    [InlineData(RequirementsFixtures.DisjointRangesInBothSections)]
    public void Every_valid_fixture_parses_successfully(string name)
    {
        var result = RequirementsFile.Load(RequirementsFixtures.PathOf(name));

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Only_required_fields_fixture_gives_the_defaults()
    {
        var requirements = Load(RequirementsFixtures.OnlyRequiredFields);

        Assert.Equal((OptimizationStrategy.Minimal, PrereleasePolicy.Disallowed, 0), (requirements.Optimization, requirements.Prerelease, requirements.Constraints.Count));
    }

    [Fact]
    public void Latest_with_prerelease_fixture_reads_the_explicit_settings()
    {
        var requirements = Load(RequirementsFixtures.LatestWithPrerelease);

        Assert.Equal((NuGetFramework.Parse("net10.0"), OptimizationStrategy.Latest, PrereleasePolicy.Allowed), (requirements.TargetFramework, requirements.Optimization, requirements.Prerelease));
    }

    [Theory]
    [InlineData("Any", "(, )")]
    [InlineData("Exact", "[2.10.0, 2.10.0]")]
    [InlineData("AtLeast", "[2.10.0, )")]
    [InlineData("Above", "(2.0.0, )")]
    [InlineData("Below", "(, 3.0.0)")]
    [InlineData("Between", "[2.0.0, 3.0.0)")]
    [InlineData("Bare", "[1.0.0, )")]
    [InlineData("NumericOrder", "(2.9.0, )")]
    public void T02_Range_forms_fixture_maps_every_range_form_to_its_model_range(string id, string canonicalRange)
    {
        var root = Assert.Single(Load(RequirementsFixtures.RangeForms).Roots, root => root.Id.Value == id);

        Assert.Equal(canonicalRange, root.Range.ToString());
    }

    [Fact]
    public void T03_One_id_in_both_sections_fixture_is_a_single_root_with_two_ranges()
    {
        var requirements = Load(RequirementsFixtures.OneIdInBothSections);
        var root = Assert.Single(requirements.Roots);

        Assert.True(root.HasConstraint);
        Assert.Empty(requirements.Constraints);
    }

    [Fact]
    public void Utf8_bom_and_crlf_fixture_parses_like_its_plain_twin()
    {
        // Файл, сохранённый редактором в Windows: BOM UTF-8 и переводы строк CRLF.
        var plain = Load(RequirementsFixtures.OnlyRequiredFields);
        var windows = Load(RequirementsFixtures.Utf8BomCrlf);

        Assert.Equal(Describe(plain), Describe(windows));
    }

    // --- Некорректные фикстуры ---------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(InvalidFixtures))]
    public void Every_invalid_fixture_is_InvalidInput_pointing_at_the_problem(
        string name, string? path, int? line, int? column, string[] messageAnchors)
    {
        var result = RequirementsFile.Load(RequirementsFixtures.PathOf(name));

        Assert.False(result.IsSuccess);
        Assert.Null(result.Requirements);

        var error = Assert.Single(result.Errors);

        Assert.Equal(SearchStatus.InvalidInput, error.Status);
        Assert.Equal(path, error.Path);
        Assert.Equal(line, error.LineNumber);
        Assert.Equal(column, error.LinePosition);
        foreach (var anchor in messageAnchors)
        {
            Assert.Contains(anchor, error.Message, StringComparison.Ordinal);
        }
    }

    // T23 (часть «невалидный JSON»): повреждённый requirements.json отклоняется со статусом InvalidInput,
    // указывает место синтаксической ошибки и называет её причину по-русски.
    [Fact]
    public void T23_Malformed_json_fixture_is_InvalidInput_with_the_position_and_a_Russian_cause()
    {
        var result = RequirementsFile.Load(RequirementsFixtures.PathOf("invalid-malformed-json.json"));

        Assert.False(result.IsSuccess);
        Assert.Null(result.Requirements);

        var error = Assert.Single(result.Errors);

        Assert.Equal(SearchStatus.InvalidInput, error.Status);
        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.Equal("$.packages", error.Path);
        Assert.Equal(5, error.LineNumber);
        Assert.Equal(3, error.LinePosition);
        Assert.Equal("Некорректный JSON: перед закрывающей скобкой стоит лишняя запятая.", error.Message);
    }

    [Fact]
    public void Fixture_directory_contains_exactly_the_expected_files()
    {
        string[] expected = [.. RequirementsFixtures.ValidFiles, .. InvalidFiles.Select(fixture => fixture.Name)];

        Array.Sort(expected, StringComparer.Ordinal);

        // Новый файл обязан получить тест, а удалённый — уйти из этого перечня.
        Assert.Equal(expected, RequirementsFixtures.ListFileNames());
    }

    // --- Помощники ---------------------------------------------------------------------------------------------------

    private static Requirements Load(string name)
    {
        var result = RequirementsFile.Load(RequirementsFixtures.PathOf(name));

        Assert.True(result.IsSuccess, result.ToString());

        return result.Requirements!;
    }

    private static string Describe(Requirements requirements) =>
        $"{TargetFrameworks.GetCanonicalName(requirements.TargetFramework)} {requirements.Optimization} {requirements.Prerelease}: " +
        string.Join(
            "; ",
            requirements.Roots
                .Select(root => $"{root.Id.Value}={root.Range}{(root.HasConstraint ? $" (constraint {root.ConstraintRange})" : "")}")
                .Concat(requirements.Constraints.Select(constraint => $"{constraint.Id.Value}~{constraint.Range}")));
}
