using System.Reflection;
using System.Text;
using NuGet.Frameworks;
using NuGetResolver.Configuration;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Configuration;

/// <summary>
/// Строгий парсер <c>requirements.json</c> (задача 1, п. 4; ТЗ §4.1–4.2, §12): формат — и только формат.
/// Семантика версий, диапазонов, TFM и ID проверяется тестами Domain, здесь — как JSON приводится к модели
/// и как отклоняется недопустимый ввод (<c>InvalidInput</c>).
/// </summary>
public sealed class RequirementsParserTests
{
    /// <summary>Пример из ТЗ §4.1.</summary>
    private const string SpecExample = """
        {
          "targetFramework": "net8.0",
          "optimization": "minimal",
          "allowPrerelease": false,
          "packages": {
            "PackageA": "*",
            "PackageB": "[3.0.0,4.0.0)",
            "PackageC": "[5.0.0]"
          },
          "constraints": {
            "PackageD": "[2.10.0,)",
            "PackageE": "(2.0.0,)",
            "PackageF": "(,4.0.0)"
          }
        }
        """;

    private static Requirements ParseSuccessfully(string json)
    {
        var result = RequirementsParser.Parse(json);

        Assert.True(result.IsSuccess, result.ToString());
        Assert.Empty(result.Errors);
        Assert.Null(result.FirstError);
        Assert.NotNull(result.Requirements);

        return result.Requirements!;
    }

    private static InputError ParseSingleError(string json)
    {
        var result = RequirementsParser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Requirements);
        Assert.NotEmpty(result.Errors);

        var error = Assert.Single(result.Errors);
        Assert.Equal(SearchStatus.InvalidInput, error.Status);
        Assert.Equal(error, result.FirstError);

        return error;
    }

    // --- Успешный разбор ---------------------------------------------------------------------------------------------

    [Fact]
    public void Spec_example_from_4_1_parses_into_the_domain_model()
    {
        var requirements = ParseSuccessfully(SpecExample);

        Assert.Equal(NuGetFramework.Parse("net8.0"), requirements.TargetFramework);
        Assert.Equal(OptimizationStrategy.Minimal, requirements.Optimization);
        Assert.Equal(PrereleasePolicy.Disallowed, requirements.Prerelease);

        Assert.Equal(["PackageA", "PackageB", "PackageC"], requirements.Roots.Select(static r => r.Id.Value));
        Assert.Equal(
            ["(, )", "[3.0.0, 4.0.0)", "[5.0.0, 5.0.0]"],
            requirements.Roots.Select(static r => r.Range.ToString()));
        Assert.All(requirements.Roots, static r => Assert.False(r.HasConstraint));

        Assert.Equal(["PackageD", "PackageE", "PackageF"], requirements.Constraints.Select(static c => c.Id.Value));
        Assert.Equal(
            ["[2.10.0, )", "(2.0.0, )", "(, 4.0.0)"],
            requirements.Constraints.Select(static c => c.Range.ToString()));
    }

    [Fact]
    public void Only_targetFramework_and_packages_are_required_and_defaults_are_minimal_and_no_prerelease()
    {
        var requirements = ParseSuccessfully("""{"targetFramework":"net8.0","packages":{"PackageA":"*"}}""");

        Assert.Equal(OptimizationStrategy.Minimal, requirements.Optimization);
        Assert.Equal(PrereleasePolicy.Disallowed, requirements.Prerelease);
        Assert.Empty(requirements.Constraints);
        Assert.Equal("PackageA", Assert.Single(requirements.Roots).Id.Value);
    }

    [Theory]
    [InlineData("minimal", OptimizationStrategy.Minimal)]
    [InlineData("latest", OptimizationStrategy.Latest)]
    public void Optimization_mode_is_read_from_input(string mode, OptimizationStrategy expected)
    {
        var requirements = ParseSuccessfully($$$"""{"targetFramework":"net8.0","optimization":"{{{mode}}}","packages":{"PackageA":"*"}}""");

        Assert.Equal(expected, requirements.Optimization);
    }

    [Fact]
    public void AllowPrerelease_true_is_read_from_input()
    {
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","allowPrerelease":true,"packages":{"PackageA":"[5.0.0-beta]"}}""");

        Assert.Equal(PrereleasePolicy.Allowed, requirements.Prerelease);
    }

    [Fact]
    public void Field_order_and_whitespace_do_not_matter()
    {
        var requirements = ParseSuccessfully(
            """
            {
              "constraints" : { "PackageD" : "[2.10.0,)" } ,
              "packages": { "PackageA": "*" },
              "allowPrerelease": false,
              "targetFramework": "net8.0"
            }
            """);

        Assert.Equal(NuGetFramework.Parse("net8.0"), requirements.TargetFramework);
        Assert.Equal("PackageA", Assert.Single(requirements.Roots).Id.Value);
        Assert.Equal("PackageD", Assert.Single(requirements.Constraints).Id.Value);
    }

    [Fact]
    public void Empty_constraints_section_is_allowed()
    {
        var requirements = ParseSuccessfully("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"constraints":{}}""");

        Assert.Empty(requirements.Constraints);
    }

    // --- T02: диапазоны (ввод) ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("*", "(, )", "2.9.0", null)]
    [InlineData("[2.10.0]", "[2.10.0, 2.10.0]", "2.10.0", "2.10.1")]
    [InlineData("[2.10.0,)", "[2.10.0, )", "2.10.0", "2.9.0")]
    [InlineData("(2.0.0,)", "(2.0.0, )", "2.0.1", "2.0.0")]
    [InlineData("(,3.0.0)", "(, 3.0.0)", "2.10.0", "3.0.0")]
    [InlineData("[2.0.0,3.0.0)", "[2.0.0, 3.0.0)", "2.10.0", "3.0.0")]
    [InlineData("2.10.0", "[2.10.0, )", "2.10.0", "2.9.0")]
    [InlineData("1.0", "[1.0.0, )", "1.0.0", "0.9.9")]
    [InlineData("1.0.0.0", "[1.0.0, )", "1.0.0", "0.9.9")]
    public void T02_Ranges_follow_NuGet_VersionRange_semantics(string text, string canonical, string inside, string? outside)
    {
        var requirements = ParseSuccessfully($$$"""{"targetFramework":"net8.0","packages":{"PackageA":"{{{text}}}"}}""");

        var range = Assert.Single(requirements.Roots).Range;

        Assert.Equal(canonical, range.ToString());
        Assert.True(range.Satisfies(PackageVersion.Parse(inside)));
        if (outside is not null)
        {
            Assert.False(range.Satisfies(PackageVersion.Parse(outside)));
        }
    }

    [Fact]
    public void T02_Star_means_any_version_and_is_not_treated_as_a_floating_range()
    {
        var requirements = ParseSuccessfully("""{"targetFramework":"net8.0","packages":{"PackageA":"*"}}""");

        var range = Assert.Single(requirements.Roots).Range;

        Assert.True(range.IsAll);
        Assert.Same(PackageVersionRange.All, range);
        Assert.True(range.Satisfies(PackageVersion.Parse("1.0.0-beta")));
    }

    [Fact]
    public void T02_Version_order_is_NuGet_numeric_not_lexicographic()
    {
        // Строковое сравнение поставило бы «2.10.0» ниже «2.9.0»; у NuGet 2.10.0 > 2.9.0.
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","packages":{"PackageA":"[2.9.0,2.10.0]"}}""");

        var range = Assert.Single(requirements.Roots).Range;

        Assert.True(range.Satisfies(PackageVersion.Parse("2.10.0")));
        Assert.True(range.Satisfies(PackageVersion.Parse("2.9.0")));
        Assert.False(range.Satisfies(PackageVersion.Parse("2.10.1")));
        Assert.False(range.Satisfies(PackageVersion.Parse("2.8.9")));
    }

    [Theory]
    [InlineData("1.*")]
    [InlineData("1.0.*")]
    [InlineData("1.0.0-*")]
    [InlineData("*-*")]
    [InlineData("1.*-*")]
    public void T02_Floating_ranges_other_than_star_are_rejected_explicitly(string text)
    {
        var error = ParseSingleError($$$"""{"targetFramework":"net8.0","packages":{"PackageA":"{{{text}}}"}}""");

        Assert.Equal(InputErrorCode.InvalidVersionRange, error.Code);
        Assert.Equal("$.packages[\"PackageA\"]", error.Path);
        Assert.Contains("floating", error.Message, StringComparison.Ordinal);
    }

    // --- T03: ID без учёта регистра (ввод) ---------------------------------------------------------------------------

    [Fact]
    public void T03_One_id_in_both_sections_in_different_case_is_a_single_root_with_two_ranges()
    {
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","packages":{"PackageC":"[2.10.0,)"},"constraints":{"packagec":"[2.0.0,2.5.0)"}}""");

        var root = Assert.Single(requirements.Roots);

        // Регистр ID для вывода берётся из секции packages.
        Assert.Equal("PackageC", root.Id.Value);
        Assert.Equal("[2.10.0, )", root.Range.ToString());
        Assert.Equal("[2.0.0, 2.5.0)", root.ConstraintRange!.ToString());
        Assert.Empty(requirements.Constraints);
        Assert.True(requirements.TryGetConstraint(PackageId.Create("PACKAGEC"), out _));

        // Пересечение применяет Solver (задача 3), а не парсер: оба диапазона сохранены с происхождением.
        var constraints = requirements.GetUserConstraints(root.Id);

        Assert.Equal(2, constraints.Count);
        Assert.Equal(
            [RequirementsSection.Packages, RequirementsSection.Constraints],
            constraints.Select(static c => ((ConstraintSource.FromRequirements)c.Source).Section));
        Assert.Equal(["[2.10.0, )", "[2.0.0, 2.5.0)"], constraints.Select(static c => c.Range.ToString()));
    }

    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"*","PACKAGEA":"[1.0.0,)"}}""",
        "$.packages[\"PACKAGEA\"]",
        "$.packages[\"PackageA\"]")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"Root":"*"},"constraints":{"PackageA":"*","PACKAGEA":"[1.0.0,)"}}""",
        "$.constraints[\"PACKAGEA\"]",
        "$.constraints[\"PackageA\"]")]
    public void T03_Duplicate_ids_in_one_section_are_rejected_after_case_normalization(
        string json, string path, string firstPath)
    {
        var error = ParseSingleError(json);

        // Ошибка указывает на второе вхождение и называет первое.
        Assert.Equal(InputErrorCode.DuplicatePackageId, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Contains(firstPath, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T03_The_same_id_may_appear_in_packages_and_constraints_in_different_case()
    {
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","packages":{"PACKAGEC":"[2.10.0,)","packagea":"*"},"constraints":{"PackageC":"[2.0.0,2.5.0)","PackageA":"[1.0.0,)"}}""");

        Assert.Equal(["packagea", "PACKAGEC"], requirements.Roots.Select(static r => r.Id.Value));
        Assert.All(requirements.Roots, static r => Assert.True(r.HasConstraint));
        Assert.Empty(requirements.Constraints);
    }

    // --- InvalidInput: JSON и структура ------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t ")]
    [InlineData("{")]
    [InlineData("""{"targetFramework":""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*",}}""")]
    [InlineData("""{"targetFramework":"net8.0" "packages":{}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":1.0.0}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"\q"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"\uD800"}}""")]
    [InlineData("// требования\n{\"targetFramework\":\"net8.0\",\"packages\":{}}")]
    [InlineData("""{"targetFramework":"net8.0","packages":{},"allowPrerelease":tru}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{}} {"targetFramework":"net8.0"}""")]
    public void T23_Malformed_json_is_InvalidInput(string json)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    // System.Text.Json не локализуется; парсер называет причину по-русски, а не пересказывает английский текст
    // библиотеки с её советом «Change the reader options» (строгие опции чтения заданы намеренно).
    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*",}}""", "лишняя запятая")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"}} {"extra":1}""", "лишнее содержимое")]
    [InlineData("""{"targetFramework":""", "не закрыт объект или массив")]
    [InlineData("""{"targetFramework":"net8.0","packages":}""", "значение начинается с недопустимого символа")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*","PackageB":"*"}} true""", "лишнее содержимое")]
    [InlineData("""{"targetFramework":"net8.0","packages":{},"allowPrerelease":tru}""", "некорректный литерал")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"\q"}}""", "escape-последовательность")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":1.0.0}}""", "некорректно записано число")]
    [InlineData("""{"targetFramework" "net8.0","packages":{}}""", "пропущено двоеточие")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":01}}""", "ведущий ноль")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":1.}}""", "после десятичной точки")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":-}}""", "после знака числа")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":1e}}""", "после знака числа")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":1""", "документ обрывается")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"\u12"}}""", "четыре шестнадцатеричные цифры")]
    [InlineData("// требования\n{\"targetFramework\":\"net8.0\",\"packages\":{}}", "комментарии не допускаются")]
    public void T23_Syntax_errors_are_explained_in_Russian(string json, string cause)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.StartsWith("Некорректный JSON: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(cause, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Change the reader options", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Expected ", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(" is invalid", error.Message, StringComparison.Ordinal);
    }

    // Подсказка про комментарии относится только к «/»: для прочих недопустимых символов она сбивает с толку.
    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":+1}}""")]
    [InlineData("x")]
    public void T23_Syntax_error_without_a_comment_does_not_mention_comments(string json)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.Contains("значение начинается с недопустимого символа", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("комментарии", error.Message, StringComparison.Ordinal);
    }

    // «Лишняя» закрывающая скобка внутри массива: кроме ошибки типа (packages должен быть объектом) парсер
    // называет по-русски и саму синтаксическую ошибку — поэтому здесь две ошибки, а не одна.
    [Fact]
    public void T23_Closing_bracket_without_an_opening_one_is_explained_in_Russian()
    {
        var result = RequirementsParser.Parse("""{"targetFramework":"net8.0","packages":[1}]}""");

        Assert.False(result.IsSuccess);
        var syntax = Assert.Single(result.Errors, static error => error.Code == InputErrorCode.MalformedJson);
        Assert.Contains("закрывающая скобка без соответствующей открывающей", syntax.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(" is invalid", syntax.Message, StringComparison.Ordinal);
    }

    // Запасная ветка: сообщение библиотеки, для которого нет русской причины (оно может появиться в другой версии
    // .NET), не подменяется чужой причиной — маппинг возвращает пустую строку, а вызывающий код приводит текст
    // библиотеки как технические подробности. Через публичный API ветка сейчас недостижима: парсер проверяет тип
    // значения раньше, чем уходит вглубь, и все известные сообщения .NET 8 разобраны выше; поэтому проверяется
    // сама таблица причин, включая сообщение о глубине, которое через публичный API не получить.
    [Theory]
    [InlineData("Something no .NET version has said so far.")]
    [InlineData("The maximum configured depth of 64 has been exceeded. Cannot read next JSON array.")]
    public void T23_Unknown_library_message_has_no_russian_cause(string libraryMessage)
    {
        var describe = typeof(RequirementsParser).GetMethod("DescribeSyntaxProblem", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(describe);

        var cause = (string?)describe!.Invoke(null, [libraryMessage]);

        Assert.Equal(string.Empty, cause);
    }

    // Сообщение о неполной суррогатной паре называет тот суррогат, который остался без пары: старший без младшего
    // или младший без старшего.
    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"A":"\uD800"}}""", "старшего суррогата \\uD800", "не сопровождается младшим")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"A":"\uDBFFx"}}""", "старшего суррогата \\uDBFF", "не сопровождается младшим")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"A":"\uD800\n"}}""", "старшего суррогата \\uD800", "не сопровождается младшим")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"A":"\uD800\uD801"}}""", "старшего суррогата \\uD800", "не сопровождается младшим")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"A":"\uDC00"}}""", "младшего суррогата \\uDC00", "не имеет предшествующего старшего")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"A":"x\uDE00y"}}""", "младшего суррогата \\uDE00", "не имеет предшествующего старшего")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"A":"\uDC00\uD800"}}""", "младшего суррогата \\uDC00", "не имеет предшествующего старшего")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"B\uDC00C":"*"}}""", "младшего суррогата \\uDC00", "не имеет предшествующего старшего")]
    public void T23_Surrogate_pair_message_names_the_surrogate_that_lacks_its_pair(string json, string surrogate, string problem)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.Contains(surrogate, error.Message, StringComparison.Ordinal);
        Assert.Contains(problem, error.Message, StringComparison.Ordinal);
        Assert.Contains("неполная суррогатная пара UTF-16", error.Message, StringComparison.Ordinal);
    }

    // JSON (RFC 8259) допускает LF, CRLF и одиночный CR; строка и колонка ошибки считаются по этим границам.
    // Utf8JsonReader считает строки только по LF, поэтому для синтаксических ошибок offset пересчитывает парсер.
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void T23_Error_positions_are_the_same_for_LF_CRLF_and_CR_only_line_endings(string newline)
    {
        var json = "{"
            + newline + "  \"targetFramework\": \"net8.0\","
            + newline + "  \"packages\": {"
            + newline + "    \"PackageA\": \"bad\","
            + newline + "    \"Package B\": \"*\","
            + newline + "    \"PackageC\": \"x\""
            + newline + "  },"
            + newline + "  \"constraints\": {"
            + newline + "    \"PackageD\": \"1.*\""
            + newline + "  }"
            + newline + "}";

        var result = RequirementsParser.Parse(Encoding.UTF8.GetBytes(json));

        // Ошибки перечислены в порядке следования в документе: строка, затем колонка.
        Assert.Equal(
            new (InputErrorCode Code, string? Path, int Line, int Column)[]
            {
                (InputErrorCode.InvalidVersionRange, "$.packages[\"PackageA\"]", 4, 17),
                (InputErrorCode.InvalidPackageId, "$.packages[\"Package B\"]", 5, 5),
                (InputErrorCode.InvalidVersionRange, "$.packages[\"PackageC\"]", 6, 17),
                (InputErrorCode.InvalidVersionRange, "$.constraints[\"PackageD\"]", 9, 17),
            },
            result.Errors.Select(static e => (e.Code, e.Path, e.LineNumber!.Value, e.LinePosition!.Value)).ToArray());
    }

    [Theory]
    [InlineData("\n", 5, 3)]
    [InlineData("\r\n", 5, 3)]
    [InlineData("\r", 5, 3)]
    public void T23_Syntax_error_position_is_the_same_for_LF_CRLF_and_CR_only_line_endings(string newline, int line, int column)
    {
        var json = "{"
            + newline + "  \"targetFramework\": \"net8.0\","
            + newline + "  \"packages\": {"
            + newline + "    \"PackageA\": \"*\","
            + newline + "  }"
            + newline + "}";

        var result = RequirementsParser.Parse(Encoding.UTF8.GetBytes(json));

        Assert.False(result.IsSuccess);
        var error = Assert.Single(result.Errors);

        // Висячая запятая обнаруживается на закрывающей скобке объекта.
        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.Equal((line, column), (error.LineNumber, error.LinePosition));
    }

    [Fact]
    public void T23_Syntax_error_inside_a_CR_only_string_points_at_the_unescaped_line_break()
    {
        const string json = "{\r  \"targetFramework\": \"net8.0\",\r  \"packages\": {\r    \"PackageA\": \"*\r  }\r}";

        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.Equal((4, 19), (error.LineNumber, error.LinePosition));
        Assert.Contains("неэкранированный символ", error.Message, StringComparison.Ordinal);
    }

    // Строковый вход с буквальным одиночным суррогатом: перекодировка в UTF-8 молча заменила бы его на U+FFFD,
    // и парсер принял бы «исправленный» ID вместо ошибки ввода. Суррогаты перебираются в теле теста, а не через
    // InlineData: адаптер xUnit сериализует параметры теорий и одиночный суррогат в них не переживёт.
    [Fact]
    public void String_input_with_an_ill_formed_surrogate_pair_is_InvalidInput_instead_of_a_replaced_character()
    {
        foreach (var surrogate in new[] { '\ud800', '\udbff', '\udc00', '\udfff' })
        {
            var text = surrogate.ToString();
            var json = "{\"targetFramework\":\"net8.0\",\n  \"packages\": { \"A" + text + "B\": \"*\", \"C\": \"*\" },\n  \"constraints\": { \"D" + text + "\": \"*\" }}\n}";

            var result = RequirementsParser.Parse(json);

            Assert.False(result.IsSuccess, $"U+{(int)surrogate:X4}");
            Assert.Null(result.Requirements);
            var error = Assert.Single(result.Errors);

            Assert.Equal(SearchStatus.InvalidInput, error.Status);
            Assert.Equal(InputErrorCode.InvalidEncoding, error.Code);
            Assert.Equal(2, error.LineNumber);
            Assert.Equal(json.IndexOf(text, StringComparison.Ordinal) - json.IndexOf('\n'), error.LinePosition);
            Assert.Contains("суррогатн", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void String_input_with_a_well_formed_surrogate_pair_is_read_as_is()
    {
        var result = RequirementsParser.Parse("""{"targetFramework":"net8.0","packages":{"A":"*"},"x\ud83d\ude00y":1}""");

        // Корректная пара — не ошибка кодировки: документ доходит до семантической проверки.
        var error = Assert.Single(result.Errors);

        Assert.Equal(InputErrorCode.UnknownProperty, error.Code);
        Assert.Equal("$[\"x\U0001F600y\"]", error.Path);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{}]")]
    [InlineData("null")]
    [InlineData("12")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    public void Root_that_is_not_an_object_is_InvalidInput(string json)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.UnexpectedJsonType, error.Code);
        Assert.Equal("$", error.Path);
    }

    [Theory]
    [InlineData("""{"packages":{"PackageA":"*"}}""", "$.targetFramework")]
    [InlineData("""{"targetFramework":"net8.0"}""", "$.packages")]
    public void Missing_required_field_is_InvalidInput(string json, string path)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.MissingRequiredProperty, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Null(error.LineNumber);
        Assert.Null(error.LinePosition);
    }

    [Fact]
    public void Every_missing_required_field_is_reported()
    {
        var result = RequirementsParser.Parse("{}");

        Assert.False(result.IsSuccess);
        Assert.Equal(
            ["$.packages", "$.targetFramework"],
            result.Errors.Select(static e => e.Path).Order(StringComparer.Ordinal));
        Assert.All(result.Errors, static e => Assert.Equal(InputErrorCode.MissingRequiredProperty, e.Code));
    }

    [Fact]
    public void Empty_packages_is_InvalidInput()
    {
        var error = ParseSingleError("""{"targetFramework":"net8.0","packages":{}}""");

        Assert.Equal(InputErrorCode.EmptyPackages, error.Code);
        Assert.Equal("$.packages", error.Path);
    }

    [Theory]
    [InlineData("Minimal")]
    [InlineData("LATEST")]
    [InlineData("fastest")]
    [InlineData("")]
    [InlineData(" minimal")]
    public void Unknown_optimization_mode_is_InvalidInput(string mode)
    {
        var error = ParseSingleError($$$"""{"targetFramework":"net8.0","optimization":"{{{mode}}}","packages":{"PackageA":"*"}}""");

        Assert.Equal(InputErrorCode.UnknownOptimizationMode, error.Code);
        Assert.Equal("$.optimization", error.Path);
        Assert.Contains(mode, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sources")]
    [InlineData("TargetFramework")]
    [InlineData("Packages")]
    [InlineData("feeds")]
    public void Unknown_root_field_is_InvalidInput(string field)
    {
        var json = $$$"""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"{{{field}}}":{}}""";

        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.UnknownProperty, error.Code);
        Assert.Equal($"$.{field}", error.Path);
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Field_names_are_case_sensitive()
    {
        var result = RequirementsParser.Parse("""{"TargetFramework":"net8.0","packages":{"PackageA":"*"}}""");

        // «TargetFramework» — неизвестное поле, а не targetFramework: обязательного поля по-прежнему нет.
        Assert.Equal(
            [InputErrorCode.UnknownProperty, InputErrorCode.MissingRequiredProperty],
            result.Errors.Select(static e => e.Code));
        Assert.Equal(["$.TargetFramework", "$.targetFramework"], result.Errors.Select(static e => e.Path));
    }

    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":"false"}""", "$.allowPrerelease")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":1}""", "$.allowPrerelease")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":null}""", "$.allowPrerelease")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":["true"]}""", "$.allowPrerelease")]
    [InlineData("""{"targetFramework":"net8.0","optimization":true,"packages":{"PackageA":"*"}}""", "$.optimization")]
    [InlineData("""{"targetFramework":"net8.0","optimization":{},"packages":{"PackageA":"*"}}""", "$.optimization")]
    [InlineData("""{"targetFramework":8.0,"packages":{"PackageA":"*"}}""", "$.targetFramework")]
    [InlineData("""{"targetFramework":["net8.0"],"packages":{"PackageA":"*"}}""", "$.targetFramework")]
    [InlineData("""{"targetFramework":null,"packages":{"PackageA":"*"}}""", "$.targetFramework")]
    [InlineData("""{"targetFramework":"net8.0","packages":[]}""", "$.packages")]
    [InlineData("""{"targetFramework":"net8.0","packages":null}""", "$.packages")]
    [InlineData("""{"targetFramework":"net8.0","packages":"PackageA"}""", "$.packages")]
    [InlineData("""{"targetFramework":"net8.0","packages":[{"PackageA":"*"}]}""", "$.packages")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"constraints":null}""", "$.constraints")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"constraints":["PackageD"]}""", "$.constraints")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"constraints":{"PackageD":["[1.0.0)"]}}""", "$.constraints[\"PackageD\"]")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":null}}""", "$.packages[\"PackageA\"]")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":1}}""", "$.packages[\"PackageA\"]")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":true}}""", "$.packages[\"PackageA\"]")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":["*"]}}""", "$.packages[\"PackageA\"]")]
    public void Value_of_wrong_json_type_is_InvalidInput(string json, string path)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.UnexpectedJsonType, error.Code);
        Assert.Equal(path, error.Path);
    }

    [Fact]
    public void Object_with_fields_instead_of_a_range_string_inside_a_section_is_InvalidInput()
    {
        // Значение в секции — только строка-диапазон; поля внутри значений секций формат не знает.
        var error = ParseSingleError(
            """{"targetFramework":"net8.0","packages":{"PackageA":{"version":"[1.0.0)","reason":"needed"}}}""");

        Assert.Equal(InputErrorCode.UnexpectedJsonType, error.Code);
        Assert.Equal("$.packages[\"PackageA\"]", error.Path);
    }

    [Fact]
    public void Parsing_continues_after_an_error_inside_a_skipped_composite_value()
    {
        var result = RequirementsParser.Parse(
            """{"targetFramework":"net8.0","packages":{"PackageA":"*"},"constraints":{"PackageD":{"version":"[1.0.0)","nested":{"a":[1,2]}},"PackageE":"x"}}""");

        Assert.Equal(
            [InputErrorCode.UnexpectedJsonType, InputErrorCode.InvalidVersionRange],
            result.Errors.Select(static e => e.Code));
        Assert.Equal(["$.constraints[\"PackageD\"]", "$.constraints[\"PackageE\"]"], result.Errors.Select(static e => e.Path));
    }

    // --- InvalidInput: идентификаторы, диапазоны, TFM ----------------------------------------------------------------

    [Theory]
    [InlineData("Package A")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a\\\\b")]
    [InlineData("a\\\"b")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(" PackageA")]
    [InlineData("a..b")]
    [InlineData(".PackageA")]
    [InlineData("PackageA.")]
    [InlineData("-PackageA")]
    [InlineData("PackageA-")]
    [InlineData("a@b")]
    [InlineData("a+b")]
    public void Invalid_package_id_is_InvalidInput(string key)
    {
        // Параметр — ключ так, как он записан в JSON-тексте (уже с escape-последовательностями);
        // путь повторяет его в той же JSON-экранированной записи.
        var error = ParseSingleError($$$"""{"targetFramework":"net8.0","packages":{"{{{key}}}":"*"}}""");

        Assert.Equal(InputErrorCode.InvalidPackageId, error.Code);
        Assert.Equal($"$.packages[\"{key}\"]", error.Path);
    }

    // Два визуально одинаковых ID, различающихся невидимым format-символом, — это два разных root, которые потом
    // не найдутся в feed. Синтаксис ID NuGet таких символов не содержит, поэтому ввод отклоняется сразу.
    [Theory]
    [InlineData("Package\\u200BA", "Package\\u200bA")]
    [InlineData("\\u00AD", "\\u00ad")]
    [InlineData("a\\u180Eb", "a\\u180eb")]
    [InlineData("Package\\uFEFF", "Package\\ufeff")]
    [InlineData("Package\\u202E", "Package\\u202e")]
    public void Ids_with_invisible_format_characters_are_InvalidInput(string key, string escapedKey)
    {
        var error = ParseSingleError($$$"""{"targetFramework":"net8.0","packages":{"PackageA":"*","{{{key}}}":"*"}}""");

        Assert.Equal(InputErrorCode.InvalidPackageId, error.Code);
        Assert.Equal($"$.packages[\"{escapedKey}\"]", error.Path);
        Assert.Contains($"\"{escapedKey}\"", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[2.10.0")]
    [InlineData("abc")]
    [InlineData("1.0.0 ")]
    [InlineData(" 1.0.0")]
    [InlineData("")]
    [InlineData("(1.0.0,1.0.0)")]
    [InlineData("(2.0.0,1.0.0)")]
    [InlineData("1..0")]
    [InlineData("[1.0.0||2.0.0]")]
    public void Invalid_version_range_is_InvalidInput(string range)
    {
        var error = ParseSingleError($$$"""{"targetFramework":"net8.0","packages":{"PackageA":"{{{range}}}"}}""");

        Assert.Equal(InputErrorCode.InvalidVersionRange, error.Code);
        Assert.Equal("$.packages[\"PackageA\"]", error.Path);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("net")]
    [InlineData("any")]
    [InlineData("agnostic")]
    [InlineData("unsupported")]
    [InlineData("net8.0 ")]
    [InlineData(" net8.0")]
    [InlineData("")]
    [InlineData(".NETPortable,Version=v4.5")]
    [InlineData(".NETPortable,Version=v4.5,Profile=")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile999")]
    [InlineData(".NETPortable,Version=v4.5,Profile=a+b")]
    [InlineData(".NETPortable,Version=v4.5,Profile=garbage")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile7")]
    [InlineData("uap10.0")]
    [InlineData("xamarinios10")]
    [InlineData("tizen40")]
    [InlineData("win8")]
    [InlineData("sl5")]
    [InlineData("net10")]
    [InlineData("net11")]
    [InlineData("net12")]
    [InlineData("net1.0")]
    [InlineData("net100")]
    [InlineData("net110")]
    [InlineData("net120")]
    [InlineData("net1000")]
    [InlineData("net50")]
    [InlineData("net80")]
    [InlineData("net99")]
    [InlineData("net9999")]
    [InlineData("net99999")]
    [InlineData("net999999")]
    [InlineData("dotnet")]
    [InlineData("dnxcore50")]
    [InlineData("aspnet50")]
    [InlineData("win10")]
    public void Invalid_target_framework_is_InvalidInput(string framework)
    {
        var error = ParseSingleError($$$"""{"targetFramework":"{{{framework}}}","packages":{"PackageA":"*"}}""");

        Assert.Equal(InputErrorCode.InvalidTargetFramework, error.Code);
        Assert.Equal("$.targetFramework", error.Path);
        Assert.Contains(framework, error.Message, StringComparison.Ordinal);
    }

    // Строка, которую NuGet молча читает как другую платформу, — InvalidInput, и сообщение говорит, во что NuGet
    // её прочитал: иначе пользователь узнал бы о «.NET Framework 1.0» лишь из малопонятной ошибки в конце разрешения.
    [Theory]
    [InlineData("net10", ".NET Framework 1.0", "net10.0")]
    [InlineData("net11", ".NET Framework 1.1", "net10.0")]
    [InlineData("net12", ".NET Framework 1.2", "net10.0")]
    [InlineData("net50", "net5.0", "net5.0")]
    [InlineData("net80", "net8.0", "net8.0")]
    [InlineData("net9999", ".NET 9.9.9.9", "net9.9")]
    [InlineData("dotnet", ".NETPlatform,Version=v5.0", "net8.0")]
    [InlineData("win10", "Windows,Version=v1.0", "net8.0")]
    public void Target_framework_that_NuGet_reads_as_another_platform_is_InvalidInput_saying_how(string framework, string howNuGetReadsIt, string hint)
    {
        var error = ParseSingleError($$$"""{"targetFramework":"{{{framework}}}","packages":{"PackageA":"*"}}""");

        Assert.Equal(InputErrorCode.InvalidTargetFramework, error.Code);
        Assert.Equal("$.targetFramework", error.Path);
        Assert.Contains(howNuGetReadsIt, error.Message, StringComparison.Ordinal);
        Assert.Contains(hint, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("net6.0", "net6.0")]
    [InlineData("net8.0", "net8.0")]
    [InlineData("net10.0", "net10.0")]
    [InlineData("netcoreapp3.1", "netcoreapp3.1")]
    [InlineData("net472", "net472")]
    [InlineData("net48", "net48")]
    [InlineData("net481", "net481")]
    [InlineData("net45", "net45")]
    [InlineData("netstandard2.0", "netstandard2.0")]
    [InlineData("netstandard2.1", "netstandard2.1")]
    [InlineData(".NETCoreApp,Version=v8.0", "net8.0")]
    [InlineData(".NETFramework,Version=v4.7.2", "net472")]
    [InlineData("net8.0-windows10.0.19041", "net8.0-windows10.0.19041")]
    public void Target_frameworks_required_by_the_spec_are_accepted_with_their_canonical_names(string text, string canonical)
    {
        var requirements = ParseSuccessfully($$$"""{"targetFramework":"{{{text}}}","packages":{"PackageA":"*"}}""");

        Assert.Equal(canonical, TargetFrameworks.GetCanonicalName(requirements.TargetFramework));
    }

    [Theory]
    [InlineData("net8", "net8.0")]
    [InlineData("NET8.0", "net8.0")]
    [InlineData("netstandard2.0", "netstandard2.0")]
    [InlineData("net472", "net472")]
    public void TFM_is_read_as_NuGet_reads_it_including_short_and_upper_case_forms(string text, string canonical)
    {
        var requirements = ParseSuccessfully($$$"""{"targetFramework":"{{{text}}}","packages":{"PackageA":"*"}}""");

        Assert.Equal(canonical, TargetFrameworks.GetCanonicalName(requirements.TargetFramework));
    }

    // --- InvalidInput: политика prerelease ---------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-beta]"}}""")]
    [InlineData("""{"targetFramework":"net8.0","allowPrerelease":false,"packages":{"PackageA":"[5.0.0-beta]"}}""")]
    public void T16_Explicit_prerelease_version_under_disallowed_policy_is_InvalidInput(string json)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.PrereleaseNotAllowed, error.Code);
        Assert.Equal("$.packages[\"PackageA\"]", error.Path);
        Assert.Contains("5.0.0-beta", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"Root":"*"},"constraints":{"PackageD":"[3.0.0-preview.1]"}}""",
        "$.constraints[\"PackageD\"]")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageC":"[2.10.0,)"},"constraints":{"packagec":"[2.0.0-rc]"}}""",
        "$.constraints[\"packagec\"]")]
    public void T16_Explicit_prerelease_in_constraints_is_InvalidInput_with_the_path_of_that_entry(string json, string path)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.PrereleaseNotAllowed, error.Code);
        Assert.Equal(path, error.Path);
    }

    [Fact]
    public void T16_Explicit_prerelease_version_is_allowed_when_allowPrerelease_is_true()
    {
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","allowPrerelease":true,"packages":{"PackageA":"[5.0.0-beta]"}}""");

        Assert.Equal("[5.0.0-beta, 5.0.0-beta]", Assert.Single(requirements.Roots).Range.ToString());
    }

    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-BETA.1]"}}""",
        """$.packages["PackageA"]""",
        "[5.0.0-BETA.1]")]
    [InlineData(
        """{"targetFramework":"net8.0","allowPrerelease":false,"packages":{"Root":"*"},"constraints":{"PackageD":"[3.0.0-Preview.1]"}}""",
        """$.constraints["PackageD"]""",
        "[3.0.0-Preview.1]")]
    public void T16_Prerelease_not_allowed_message_quotes_the_range_as_written(string json, string path, string rangeText)
    {
        // Якорь сообщения — текст из самого ввода, а не нормализованная версия (с метками в нижнем регистре).
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.PrereleaseNotAllowed, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Contains($"\"{rangeText}\"", error.Message, StringComparison.Ordinal);
        Assert.Contains("allowPrerelease", error.Message, StringComparison.Ordinal);
    }

    // Диапазон, в котором нет ни одной стабильной версии: при запрещающей политике из него нечего выбирать —
    // ТЗ §4.1 требует диагностировать запрошенные prerelease, а не молча пропустить ввод (и не выяснять это
    // в Solver после сбора метаданных).
    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-beta,5.0.0)"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-beta,5.0.0-rc)"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-beta,5.0.0-beta.1)"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-beta,5.0.0-rc]"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"Root":"*"},"constraints":{"PackageD":"[3.0.0-preview.1,3.0.0)"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"Root":"*"},"constraints":{"packagec":"(1.0.0,1.0.0.1)"}}""")]
    public void T16_A_range_without_stable_versions_under_disallowed_policy_is_InvalidInput(string json)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.PrereleaseNotAllowed, error.Code);
        Assert.Contains("стабильн", error.Message, StringComparison.Ordinal);
        Assert.Contains("allowPrerelease", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T16_A_range_without_stable_versions_names_the_range_as_written_and_its_place()
    {
        var error = ParseSingleError("""{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-Beta,5.0.0)"}}""");

        Assert.Equal("""$.packages["PackageA"]""", error.Path);
        Assert.Contains("\"[5.0.0-Beta,5.0.0)\"", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Точно запрошена", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void T16_A_range_without_stable_versions_is_accepted_when_allowPrerelease_is_true()
    {
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","allowPrerelease":true,"packages":{"PackageA":"[5.0.0-beta,5.0.0)"}}""");

        Assert.Equal("[5.0.0-beta, 5.0.0)", Assert.Single(requirements.Roots).Range.ToString());
    }

    [Theory]
    [InlineData("[2.0.0-beta,3.0.0)", "[2.0.0-beta, 3.0.0)")]
    [InlineData("5.0.0-beta", "[5.0.0-beta, )")]
    [InlineData("[5.0.0-beta,5.0.0]", "[5.0.0-beta, 5.0.0]")]
    public void T16_Prerelease_bound_of_a_non_exact_range_with_stable_versions_is_not_an_input_error(string text, string canonical)
    {
        // Диапазон, а не ровно версия, и стабильные версии в нём есть: prerelease-кандидаты исключает политика
        // (Solver), поэтому такой ввод корректен и сохраняется как есть.
        var requirements = ParseSuccessfully($$$"""{"targetFramework":"net8.0","packages":{"PackageA":"{{{text}}}"}}""");

        var range = Assert.Single(requirements.Roots).Range;

        Assert.Equal(canonical, range.ToString());
        Assert.True(range.HasPrereleaseBounds);
        Assert.False(range.IsExact);
    }

    // --- Место ошибки: путь, строка, колонка ------------------------------------------------------------------------

    [Fact]
    public void Errors_carry_line_and_column_in_characters_and_come_in_document_order()
    {
        const string json = """
            {
              "targetFramework": "net8.0",
              "packages": {
                "PackageA": "*",
                "Package B": "[1.0.0,)"
              },
              "constraints": {
                "PackageD": "1.*",
                "Пакет": "x"
              }
            }
            """;

        // Колонки — в JSON после снятия отступа raw string: строки полей корня начинаются с 2 пробелов,
        // записи секций — с 4. Колонка 14 у «Пакет» — символьная: кириллица перед ней занимает в UTF-8 10 байтов.
        var result = RequirementsParser.Parse(json);

        Assert.Equal(3, result.Errors.Count);
        Assert.Equal(
            [
                (InputErrorCode.InvalidPackageId, "$.packages[\"Package B\"]", 5, 5),
                (InputErrorCode.InvalidVersionRange, "$.constraints[\"PackageD\"]", 8, 17),
                (InputErrorCode.InvalidVersionRange, "$.constraints[\"Пакет\"]", 9, 14),
            ],
            result.Errors.Select(static e => (e.Code, e.Path, e.LineNumber!.Value, e.LinePosition!.Value)));
    }

    [Fact]
    public void T23_Malformed_json_reports_the_line_and_column_of_the_bad_byte()
    {
        const string json = """
            {
              "targetFramework": "net8.0",
              "packages": {
                "PackageA": "*",
              }
            }
            """;

        var error = ParseSingleError(json);

        // Висячая запятая обнаруживается на закрывающей скобке объекта: строка 5, колонка 3.
        Assert.Equal(InputErrorCode.MalformedJson, error.Code);
        Assert.Equal("$.packages", error.Path);
        Assert.Equal(5, error.LineNumber);
        Assert.Equal(3, error.LinePosition);
    }

    [Fact]
    public void Duplicate_property_points_at_the_second_occurrence_and_names_the_first_one()
    {
        const string json = """
            {
              "targetFramework": "net8.0",
              "packages": { "PackageA": "*" },
              "constraints": { "PackageD": "[2.10.0,)" },
              "targetFramework": "net6.0"
            }
            """;

        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.DuplicateJsonProperty, error.Code);
        Assert.Equal("$.targetFramework", error.Path);
        Assert.Equal(5, error.LineNumber);
        Assert.Equal(3, error.LinePosition);
        Assert.Contains("строка 2, колонка 3", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*","PackageA":"[1.0.0)"}}""", "$.packages[\"PackageA\"]")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":true,"allowPrerelease":false}""", "$.allowPrerelease")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"constraints":{"PackageD":"*","PackageD":"*"}}""", "$.constraints[\"PackageD\"]")]
    public void Identical_keys_in_one_json_object_are_rejected(string json, string path)
    {
        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.DuplicateJsonProperty, error.Code);
        Assert.Equal(path, error.Path);
    }

    [Fact]
    public void Duplicate_keys_are_detected_even_when_the_first_value_is_invalid()
    {
        var result = RequirementsParser.Parse(
            """{"targetFramework":"net8.0","packages":{"PackageA":"bad","PACKAGEA":"*"}}""");

        // Первое вхождение невалидно, но дубликат после нормализации регистра всё равно найден.
        Assert.Equal(
            [InputErrorCode.InvalidVersionRange, InputErrorCode.DuplicatePackageId],
            result.Errors.Select(static e => e.Code));
        Assert.Equal("$.packages[\"PACKAGEA\"]", result.Errors[1].Path);
    }

    [Fact]
    public void Paths_are_json_paths_with_escaped_keys()
    {
        var error = ParseSingleError("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"foo bar":1}""");

        Assert.Equal("$[\"foo bar\"]", error.Path);

        var quoted = ParseSingleError("""{"targetFramework":"net8.0","packages":{"a\"b":"*"}}""");

        Assert.Equal("$.packages[\"a\\\"b\"]", quoted.Path);
    }

    [Fact]
    public void Error_to_string_contains_place_and_message()
    {
        var error = new InputError(InputErrorCode.InvalidVersionRange, "Сообщение.", "$.packages[\"A\"]", 3, 5);

        Assert.Equal("$.packages[\"A\"] (строка 3, колонка 5): Сообщение.", error.ToString());
        Assert.Equal(SearchStatus.InvalidInput, error.Status);
        Assert.Equal("Сообщение.", new InputError(InputErrorCode.MalformedJson, "Сообщение.").ToString());
        Assert.Equal("$.packages (строка 2): Сообщение.", new InputError(InputErrorCode.MalformedJson, "Сообщение.", "$.packages", 2).ToString());
    }

    // --- Вход: строки, байты, кодировка ------------------------------------------------------------------------------

    [Fact]
    public void String_and_byte_inputs_give_identical_results()
    {
        var fromText = RequirementsParser.Parse(SpecExample);
        var fromBytes = RequirementsParser.Parse(Encoding.UTF8.GetBytes(SpecExample));

        Assert.True(fromText.IsSuccess);
        Assert.Equal(fromText.Requirements!.Roots.Select(static r => (r.Id.Value, r.Range.ToString())),
            fromBytes.Requirements!.Roots.Select(static r => (r.Id.Value, r.Range.ToString())));
    }

    [Fact]
    public void Utf8_bom_is_accepted()
    {
        var withBom = Encoding.UTF8.Preamble.ToArray().Concat(Encoding.UTF8.GetBytes(SpecExample)).ToArray();

        var result = RequirementsParser.Parse(withBom);

        Assert.True(result.IsSuccess, result.ToString());
    }

    [Fact]
    public void Utf8_bom_does_not_shift_reported_positions()
    {
        const string json = "{\n  \"targetFramework\": \"net8.0\",\n  \"packages\": { \"PackageA\": \"bad\" }\n}";
        var withoutBom = RequirementsParser.Parse(json);
        var withBom = RequirementsParser.Parse(Encoding.UTF8.Preamble.ToArray().Concat(Encoding.UTF8.GetBytes(json)).ToArray());

        var expected = Assert.Single(withoutBom.Errors);

        Assert.Equal(InputErrorCode.InvalidVersionRange, expected.Code);
        Assert.Equal((3, 29), (expected.LineNumber, expected.LinePosition));
        Assert.Equal([expected], withBom.Errors);
    }

    // BOM — не символ документа: колонка в первой строке и в строке, идущей сразу за первым переводом, считается
    // от конца BOM, а не от начала файла. Ожидание вычисляется по тексту документа, а не по выводу парсера.
    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"bad"}}""")]
    [InlineData("{\n  \"targetFramework\": \"net8.0\",\n  \"packages\": { \"PackageA\": \"bad\" }\n}")]
    [InlineData("{\r\"packages\": { \"PackageA\": \"bad\" },\r\"targetFramework\": \"net8.0\"\r}")]
    [InlineData("\t { \"packages\": { \"PackageA\": \"bad\" }, \"targetFramework\": \"net8.0\" }")]
    public void Utf8_bom_does_not_shift_the_column_of_an_error_on_the_first_lines(string json)
    {
        var withoutBom = RequirementsParser.Parse(json);
        var withBom = RequirementsParser.Parse(Encoding.UTF8.Preamble.ToArray().Concat(Encoding.UTF8.GetBytes(json)).ToArray());

        var expected = Assert.Single(withoutBom.Errors);
        var index = json.IndexOf("\"bad\"", StringComparison.Ordinal);
        var lineStart = json.LastIndexOfAny(['\n', '\r'], index - 1) + 1;

        Assert.Equal(InputErrorCode.InvalidVersionRange, expected.Code);
        Assert.Equal(index - lineStart + 1, expected.LinePosition);
        Assert.Equal([expected], withBom.Errors);
    }

    // Строковый вход: ведущий U+FEFF парсер тоже считает BOM, поэтому позиция суррогата его не учитывает.
    [Fact]
    public void String_input_with_a_leading_bom_does_not_count_it_as_a_character()
    {
        var text = "\uFEFF{\"targetFramework\":\"net8.0\",\"packages\":{\"A\ud800B\":\"*\"}}";

        var result = RequirementsParser.Parse(text);

        var error = Assert.Single(result.Errors);

        Assert.Equal(InputErrorCode.InvalidEncoding, error.Code);
        Assert.Equal(1, error.LineNumber);
        Assert.Equal(text.IndexOf('\ud800'), error.LinePosition);
    }

    [Fact]
    public void Invalid_utf8_is_InvalidInput_and_does_not_throw()
    {
        // 0xC3 0x28 — недопустимая двухбайтовая последовательность внутри строкового значения.
        var bytes = Encoding.UTF8.GetBytes("""{"targetFramework":"net8.0","packages":{"a":""")
            .Concat(new byte[] { 0xC3, 0x28 })
            .Concat(Encoding.UTF8.GetBytes("\"}}"))
            .ToArray();

        var result = RequirementsParser.Parse(bytes);

        var error = Assert.Single(result.Errors);

        Assert.Equal(InputErrorCode.InvalidEncoding, error.Code);
        Assert.Null(error.Path);
        Assert.Null(error.LineNumber);
    }

    [Fact]
    public void Column_numbers_count_characters_not_bytes()
    {
        // До ошибки в той же строке — кириллица (2 байта на букву в UTF-8): колонка должна остаться символьной.
        const string json = "{\n  \"targetFramework\": \"net8.0\",\n  \"packages\": { \"Пакет\": \"x\" }\n}";

        var error = ParseSingleError(json);

        Assert.Equal(InputErrorCode.InvalidVersionRange, error.Code);
        Assert.Equal(3, error.LineNumber);
        Assert.Equal(26, error.LinePosition);
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("\uFEFF")]
    [InlineData("[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[")]
    public void Parser_never_throws_and_reports_InvalidInput_on_arbitrary_input(string json)
    {
        var result = RequirementsParser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Parser_never_throws_on_deep_nesting_inside_a_skipped_value()
    {
        var deep = new string('[', 100) + new string(']', 100);

        var result = RequirementsParser.Parse($$$"""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"x":{{{deep}}}}""");

        // Превышение глубины внутри пропускаемого значения — некорректный JSON, а не необработанное исключение.
        Assert.Equal(
            [InputErrorCode.UnknownProperty, InputErrorCode.MalformedJson],
            result.Errors.Select(static e => e.Code));
        Assert.Equal("$.x", result.Errors[1].Path);
    }

    [Fact]
    public void Null_text_is_a_programmer_error()
    {
        Assert.Throws<ArgumentNullException>(() => RequirementsParser.Parse((string?)null!));
    }

    [Fact]
    public void Parser_never_throws_and_keeps_its_result_invariants_on_seeded_mutations()
    {
        // Детерминированные мутации корректных документов и случайные строки из «опасного» алфавита:
        // парсер — граница ввода и обязан отвечать результатом, а не исключением.
        const string alphabet = "{}[]\" ,:*\\-._0123456789abcdefghijklmnopqrstuvwxyzABCENST\u00E3\u0000\n\r\tй";
        var random = new Random(20261221);
        var successes = 0;
        var failures = 0;

        for (var i = 0; i < 20_000; i++)
        {
            var text = i % 10 == 0 ? RandomText(random, alphabet) : Mutate(random, SpecExample, alphabet);
            var result = i % 3 == 0 ? RequirementsParser.Parse(Encoding.UTF8.GetBytes(text)) : RequirementsParser.Parse(text);

            if (result.IsSuccess)
            {
                successes++;
                Assert.Empty(result.Errors);
                Assert.NotNull(result.Requirements);
            }
            else
            {
                failures++;
                Assert.Null(result.Requirements);
                Assert.NotEmpty(result.Errors);
                Assert.All(result.Errors, static error =>
                {
                    Assert.Equal(SearchStatus.InvalidInput, error.Status);
                    Assert.False(string.IsNullOrWhiteSpace(error.Message));
                    Assert.True(error.LineNumber is null or >= 1);
                    Assert.True(error.LinePosition is null or >= 1);
                });
            }
        }

        // Мутации обязаны давать и те, и другие исходы — иначе набор ничего не проверяет.
        Assert.True(successes > 100);
        Assert.True(failures > 100);
    }

    private static string RandomText(Random random, string alphabet)
    {
        var length = random.Next(0, 40);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[random.Next(alphabet.Length)];
        }

        return new string(chars);
    }

    private static string Mutate(Random random, string text, string alphabet)
    {
        var builder = new StringBuilder(text);
        var operations = random.Next(1, 4);
        for (var i = 0; i < operations && builder.Length > 0; i++)
        {
            switch (random.Next(6))
            {
                case 0:
                    builder.Remove(random.Next(builder.Length), 1);
                    break;
                case 1:
                    builder.Insert(random.Next(builder.Length + 1), alphabet[random.Next(alphabet.Length)]);
                    break;
                case 2:
                    builder[random.Next(builder.Length)] = alphabet[random.Next(alphabet.Length)];
                    break;
                case 3:
                    var start = random.Next(builder.Length);
                    var count = Math.Min(random.Next(1, 8), builder.Length - start);
                    builder.Insert(random.Next(builder.Length + 1), builder.ToString(start, count));
                    break;
                case 4:
                    builder.Length = random.Next(builder.Length + 1);
                    break;
                default:
                    builder.Insert(random.Next(builder.Length + 1), "\"\\u" + random.Next(0, 65536).ToString("X4"));
                    break;
            }
        }

        return builder.ToString();
    }

    [Fact]
    public void Input_error_rejects_empty_messages_unknown_codes_and_zero_positions()
    {
        Assert.Throws<ArgumentException>(() => new InputError(InputErrorCode.MalformedJson, " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputError((InputErrorCode)int.MaxValue, "Текст."));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputError(InputErrorCode.MalformedJson, "Текст.", "$", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputError(InputErrorCode.MalformedJson, "Текст.", "$", 1, 0));
    }
}
