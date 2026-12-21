using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using NuGet.Frameworks;
using NuGetResolver.Configuration;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Configuration;

/// <summary>
/// Ввод <c>requirements.json</c> на уровне формата (ТЗ §4.1–4.2, §12, §13): что JSON даёт модели (T02, T03, T16,
/// значения по умолчанию) и что обязан отклоняться со статусом <c>InvalidInput</c>, указывая место и причину.
/// </summary>
/// <remarks>
/// Тесты написаны от ТЗ и задания, а не от реализации: там, где они не фиксируют код ошибки или формулировку,
/// проверяются статус <c>InvalidInput</c>, путь к месту в JSON и «якоря» сообщения — имена полей и сами значения
/// из ввода, по которым человек находит проблему. Файловые фикстуры — в <see cref="RequirementsFixtureTests"/>.
/// </remarks>
public sealed class RequirementsInputTests
{
    private const string OnlyRequiredFields = """{"targetFramework":"net8.0","packages":{"PackageA":"*"}}""";

    private const string OneIdInBothSections =
        """{"targetFramework":"net8.0","packages":{"PackageC":"[2.10.0,)"},"constraints":{"packagec":"[2.0.0,2.5.0)"}}""";

    private const string PackageEntryPath = """$.packages["PackageA"]""";

    // --- T02: диапазоны из JSON → модель -----------------------------------------------------------------------------

    [Theory]
    [InlineData("*", null, false, null, false)]
    [InlineData("[2.10.0]", "2.10.0", true, "2.10.0", true)]
    [InlineData("[2.10.0,)", "2.10.0", true, null, false)]
    [InlineData("(2.0.0,)", "2.0.0", false, null, false)]
    [InlineData("(,3.0.0)", null, false, "3.0.0", false)]
    [InlineData("[2.0.0,3.0.0)", "2.0.0", true, "3.0.0", false)]
    [InlineData("1.0.0", "1.0.0", true, null, false)]
    public void T02_Range_text_becomes_the_bounds_of_the_model(
        string text, string? minimum, bool minimumInclusive, string? maximum, bool maximumInclusive)
    {
        var range = SingleRoot(WithPackage(text)).Range;

        Assert.Equal(
            (minimum, minimumInclusive, maximum, maximumInclusive),
            (range.MinVersion?.ToNormalizedString(), range.IsMinInclusive, range.MaxVersion?.ToNormalizedString(), range.IsMaxInclusive));
    }

    [Theory]
    [InlineData("*", "0.0.1", null)]
    [InlineData("[2.10.0]", "2.10.0", "2.10.1")]
    [InlineData("[2.10.0,)", "2.10.0", "2.9.0")]
    [InlineData("(2.0.0,)", "2.0.1", "2.0.0")]
    [InlineData("(,3.0.0)", "2.10.0", "3.0.0")]
    [InlineData("[2.0.0,3.0.0)", "2.0.0", "3.0.0")]
    [InlineData("1.0.0", "1.0.0", "0.9.9")]
    public void T02_Range_accepts_the_version_inside_and_rejects_the_version_just_outside(string text, string inside, string? outside)
    {
        var range = SingleRoot(WithPackage(text)).Range;

        Assert.True(range.Satisfies(PackageVersion.Parse(inside)));
        if (outside is not null)
        {
            Assert.False(range.Satisfies(PackageVersion.Parse(outside)));
        }
    }

    [Fact]
    public void T02_Bare_version_is_an_inclusive_minimum_not_an_exact_version()
    {
        var range = SingleRoot(WithPackage("1.0.0")).Range;

        // Ровно версию задаёт только «[1.0.0]»; bare version читается как «[1.0.0, )» (ТЗ §4.2).
        Assert.False(range.IsExact);
        Assert.True(range.Satisfies(PackageVersion.Parse("1.0.1")));
    }

    [Theory]
    [InlineData("(2.9.0,)", "2.10.0")]
    [InlineData("(,2.10.0)", "2.9.0")]
    [InlineData("[2.9.0,2.10.0]", "2.10.0")]
    public void T02_Version_order_is_numeric_2_10_0_is_above_2_9_0(string text, string version)
    {
        // Строковое сравнение поставило бы «2.10.0» ниже «2.9.0» («1» < «9») и отклонило бы эту версию.
        var range = SingleRoot(WithPackage(text)).Range;

        Assert.True(range.Satisfies(PackageVersion.Parse(version)));
    }

    [Theory]
    [InlineData("1.0.0-*")]
    [InlineData("1.*")]
    [InlineData("1.*-*")]
    [InlineData("[*,2.0.0)")]
    public void T02_Floating_ranges_other_than_star_are_InvalidInput(string range)
    {
        RejectedAt(WithPackage(range), PackageEntryPath, range, "floating");
    }

    // --- T03: один ID в двух секциях, регистр, дубли -----------------------------------------------------------------

    [Fact]
    public void T03_One_id_in_both_sections_in_different_case_is_a_single_root()
    {
        var requirements = ParseSuccessfully(OneIdInBothSections);

        var root = Assert.Single(requirements.Roots);

        Assert.Equal(PackageId.Create("PACKAGEC"), root.Id);
        Assert.Empty(requirements.Constraints);
    }

    [Fact]
    public void T03_Such_a_root_carries_the_range_of_each_section()
    {
        var root = Assert.Single(ParseSuccessfully(OneIdInBothSections).Roots);

        Assert.Equal(
            (PackageVersionRange.Parse("[2.10.0,)"), (PackageVersionRange?)PackageVersionRange.Parse("[2.0.0,2.5.0)")),
            (root.Range, root.ConstraintRange));
    }

    [Fact]
    public void T03_Each_range_of_such_a_root_keeps_its_section_of_origin()
    {
        var requirements = ParseSuccessfully(OneIdInBothSections);
        var root = Assert.Single(requirements.Roots);

        Assert.Equal(
            [(RequirementsSection.Packages, "[2.10.0, )"), (RequirementsSection.Constraints, "[2.0.0, 2.5.0)")],
            requirements.GetUserConstraints(root.Id)
                .Select(constraint => (((ConstraintSource.FromRequirements)constraint.Source).Section, constraint.Range.ToString()))
                .ToArray());
    }

    [Fact]
    public void T03_Disjoint_ranges_of_one_id_in_both_sections_are_valid_input()
    {
        // Пустое пересечение для root — ошибка разрешения (Solver), а не ввода (ТЗ §4.1): оба диапазона сохранены.
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","packages":{"PackageC":"[1.0.0]"},"constraints":{"PACKAGEC":"[2.0.0]"}}""");

        var root = Assert.Single(requirements.Roots);

        Assert.Null(root.Range.IntersectWith(root.ConstraintRange!));
    }

    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"*","packagea":"[1.0.0,)"}}""",
        """$.packages["packagea"]""",
        "packagea",
        "PackageA")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"packagea":"*","PackageA":"[1.0.0,)"}}""",
        """$.packages["PackageA"]""",
        "PackageA",
        "packagea")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"Root":"*"},"constraints":{"PackageA":"*","packagea":"[1.0.0,)"}}""",
        """$.constraints["packagea"]""",
        "packagea",
        "PackageA")]
    public void T03_Duplicate_ids_in_one_section_after_case_normalization_are_InvalidInput(
        string json, string path, string second, string first)
    {
        // Ошибка указывает на второе вхождение и называет оба написания.
        RejectedAt(json, path, second, first);
    }

    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"*","PackageA":"[1.0.0,)"}}""",
        """$.packages["PackageA"]""",
        "PackageA")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"Root":"*"},"constraints":{"PackageD":"*","PackageD":"*"}}""",
        """$.constraints["PackageD"]""",
        "PackageD")]
    public void T03_Identical_keys_in_one_section_object_are_InvalidInput(string json, string path, string key)
    {
        RejectedAt(json, path, key);
    }

    // --- T16: prerelease на уровне ввода -----------------------------------------------------------------------------

    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"[5.0.0-beta]"}}""",
        PackageEntryPath)]
    [InlineData(
        """{"targetFramework":"net8.0","allowPrerelease":false,"packages":{"PackageA":"[5.0.0-beta]"}}""",
        PackageEntryPath)]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"Root":"*"},"constraints":{"PackageA":"[5.0.0-beta]"}}""",
        """$.constraints["PackageA"]""")]
    public void T16_Exact_prerelease_version_under_disallowed_policy_is_InvalidInput(string json, string path)
    {
        // Политика не задана или явно запрещает: точно запрошенная prerelease-версия диагностируется, а не пропускается.
        RejectedAt(json, path, "5.0.0-beta", "allowPrerelease");
    }

    [Fact]
    public void T16_Exact_prerelease_version_is_accepted_when_allowPrerelease_is_true()
    {
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","allowPrerelease":true,"packages":{"PackageA":"[5.0.0-beta]"}}""");

        Assert.Equal(PackageVersionRange.Exact(PackageVersion.Parse("5.0.0-beta")), Assert.Single(requirements.Roots).Range);
    }

    // --- Значения по умолчанию и targetFramework ---------------------------------------------------------------------

    [Fact]
    public void Optimization_defaults_to_minimal()
    {
        Assert.Equal(OptimizationStrategy.Minimal, ParseSuccessfully(OnlyRequiredFields).Optimization);
    }

    [Fact]
    public void AllowPrerelease_defaults_to_false()
    {
        Assert.Equal(PrereleasePolicy.Disallowed, ParseSuccessfully(OnlyRequiredFields).Prerelease);
    }

    [Fact]
    public void Constraints_are_empty_when_absent()
    {
        Assert.Empty(ParseSuccessfully(OnlyRequiredFields).Constraints);
    }

    [Fact]
    public void Optimization_latest_is_read()
    {
        var requirements = ParseSuccessfully(
            """{"targetFramework":"net8.0","optimization":"latest","packages":{"PackageA":"*"}}""");

        Assert.Equal(OptimizationStrategy.Latest, requirements.Optimization);
    }

    [Fact]
    public void TargetFramework_net8_0_becomes_NuGetFramework_net8_0()
    {
        var framework = ParseSuccessfully(OnlyRequiredFields).TargetFramework;

        Assert.Equal((".NETCoreApp", new Version(8, 0, 0, 0), "net8.0"), (framework.Framework, framework.Version, framework.GetShortFolderName()));
        Assert.Equal(NuGetFramework.Parse("net8.0"), framework);
    }

    // --- InvalidInput: JSON и структура документа --------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t ")]
    [InlineData("{")]
    [InlineData("""{"targetFramework":""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*",}}""")]
    [InlineData("""{"targetFramework":"net8.0" "packages":{"PackageA":"*"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":}""")]
    [InlineData("// требования\n{\"targetFramework\":\"net8.0\",\"packages\":{\"PackageA\":\"*\"}}")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"}} {"extra":1}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":tru}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"\uD800"}}""")]
    public void T23_Broken_json_is_InvalidInput(string json)
    {
        var error = SingleInputError(json);

        // Текст синтаксической ошибки задаёт System.Text.Json и зависит от версии платформы; от парсера требуется
        // непустое сообщение и место в документе.
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void Missing_targetFramework_is_InvalidInput_naming_the_field()
    {
        RejectedAt("""{"packages":{"PackageA":"*"}}""", "$.targetFramework", "targetFramework");
    }

    [Fact]
    public void Missing_packages_is_InvalidInput_naming_the_field()
    {
        RejectedAt("""{"targetFramework":"net8.0"}""", "$.packages", "packages");
    }

    [Fact]
    public void Empty_packages_is_InvalidInput()
    {
        RejectedAt("""{"targetFramework":"net8.0","packages":{}}""", "$.packages", "packages");
    }

    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":["PackageA"]}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":"PackageA"}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":null}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":42}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":true}""")]
    public void Packages_that_is_not_an_object_is_InvalidInput(string json)
    {
        RejectedAt(json, "$.packages", "packages");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""[{"targetFramework":"net8.0","packages":{"PackageA":"*"}}]""")]
    public void Root_that_is_null_or_an_array_is_InvalidInput_pointing_at_the_root(string json)
    {
        var error = SingleInputError(json);

        // Ошибка указывает на корень и говорит, что там должно быть.
        Assert.Equal("$", error.Path);
        Assert.Equal(1, error.LineNumber);
        Assert.Contains("targetFramework", error.Message, StringComparison.Ordinal);
        Assert.Contains("packages", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sources")]
    [InlineData("feeds")]
    [InlineData("TargetFramework")]
    [InlineData("targetframework")]
    public void Unknown_root_field_is_InvalidInput_and_lists_the_allowed_fields(string field)
    {
        var json = $$$"""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"{{{field}}}":{}}""";

        RejectedAt(json, $"$.{field}", field, "targetFramework", "packages", "constraints", "optimization", "allowPrerelease");
    }

    [Fact]
    public void Object_with_fields_instead_of_a_range_string_inside_a_section_is_InvalidInput()
    {
        // Значение в секции — только строка-диапазон; поля внутри него формат не знает.
        RejectedAt(
            """{"targetFramework":"net8.0","packages":{"PackageA":{"version":"[1.0.0)","reason":"pinned"}}}""",
            PackageEntryPath,
            "PackageA");
    }

    [Theory]
    [InlineData("fastest")]
    [InlineData("Minimal")]
    [InlineData("LATEST")]
    [InlineData(" minimal")]
    public void Unknown_optimization_is_InvalidInput_and_lists_the_allowed_modes(string mode)
    {
        var json = $$$"""{"targetFramework":"net8.0","optimization":"{{{mode}}}","packages":{"PackageA":"*"}}""";

        RejectedAt(json, "$.optimization", mode, "minimal", "latest");
    }

    [Theory]
    [InlineData("""{"targetFramework":"net8.0","optimization":true,"packages":{"PackageA":"*"}}""")]
    [InlineData("""{"targetFramework":"net8.0","optimization":0,"packages":{"PackageA":"*"}}""")]
    [InlineData("""{"targetFramework":"net8.0","optimization":null,"packages":{"PackageA":"*"}}""")]
    [InlineData("""{"targetFramework":"net8.0","optimization":["latest"],"packages":{"PackageA":"*"}}""")]
    [InlineData("""{"targetFramework":"net8.0","optimization":{"mode":"latest"},"packages":{"PackageA":"*"}}""")]
    public void Optimization_that_is_not_a_string_is_InvalidInput(string json)
    {
        RejectedAt(json, "$.optimization", "optimization", "minimal", "latest");
    }

    [Theory]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":"false"}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":"true"}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":0}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":1}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":null}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"allowPrerelease":["true"]}""")]
    public void AllowPrerelease_that_is_not_a_boolean_is_InvalidInput(string json)
    {
        // Строки «true»/«false» и числа 0/1 — не логические значения: снисходительное чтение молча меняет политику.
        RejectedAt(json, "$.allowPrerelease", "allowPrerelease", "true", "false");
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("net8.0 ")]
    [InlineData("net")]
    [InlineData("8.0")]
    [InlineData(".NETPortable,Version=v4.5")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile999")]
    [InlineData(".NETPortable,Version=v4.5,Profile=a+b")]
    [InlineData("net10")]
    [InlineData("net12")]
    [InlineData("net9999")]
    [InlineData("dotnet")]
    [InlineData("win10")]
    public void Invalid_target_framework_is_InvalidInput_naming_the_value(string framework)
    {
        var json = $$$"""{"targetFramework":"{{{framework}}}","packages":{"PackageA":"*"}}""";

        RejectedAt(json, "$.targetFramework", "targetFramework", framework);
    }

    [Theory]
    [InlineData("[1.0.0")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("[1.0.0, abc")]
    [InlineData("[1.0.0||2.0.0]")]
    [InlineData("(1.0.0,1.0.0)")]
    public void Invalid_version_range_is_InvalidInput_naming_the_value(string range)
    {
        RejectedAt(WithPackage(range), PackageEntryPath, range);
    }

    // --- Сообщение помогает найти проблему ---------------------------------------------------------------------------

    private static void AssertNoInvisibleCharacters(string text) => Assert.All(
        text,
        character => Assert.False(
            char.IsControl(character)
            || char.GetUnicodeCategory(character) == UnicodeCategory.Format
            || (character != ' ' && char.IsWhiteSpace(character)),
            $"В сообщении или пути сырой невидимый символ U+{(int)character:X4}: {text}"));

    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"A\u007fB":"*"}}""",
        """$.packages["A\u007fB"]""",
        """A\u007fB""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"A\tB":"*"}}""",
        """$.packages["A\tB"]""",
        """A\tB""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"A\nB":"*"}}""",
        """$.packages["A\nB"]""",
        """A\nB""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"a\"b":"*"}}""",
        """$.packages["a\"b"]""",
        """a\"b""")]
    [InlineData(
        """{"targetFramework":"net8.\u001b[31m","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.\u001b[31m""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"1.0.0\u0000"}}""",
        PackageEntryPath,
        """1.0.0\u0000""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"*"},"x\u001b[31m":1}""",
        """$["x\u001b[31m"]""",
        """x\u001b[31m""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"*"},"optimization":"minimal\u007f"}""",
        "$.optimization",
        """minimal\u007f""")]
    public void Control_characters_of_the_input_are_shown_escaped_never_raw(string json, string expectedPath, string escapedValue)
    {
        // Невидимый или управляющий терминалом символ — сам причина отказа: в «получено: "AB"» его не увидеть,
        // а ESC в тексте ошибки попадает в терминал сырыми байтами, когда CLI печатает диагностику.
        var error = SingleInputError(json);

        Assert.Equal(expectedPath, error.Path);
        Assert.Contains(escapedValue, error.Message, StringComparison.Ordinal);
        AssertNoInvisibleCharacters(error.Message + error.Path);
    }

    // Невидимые format-символы Unicode (категория Cf) и неразрывные пробелы не являются управляющими по
    // char.IsControl, но именно из-за них «корректно выглядящее» значение отклонено, а U+202E (RLO) ещё и
    // перестраивает весь дальнейший текст в терминале.
    [Theory]
    [InlineData(
        """{"targetFramework":"net8.0\u200B","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.0\u200b""")]
    [InlineData(
        """{"targetFramework":"net8.0\uFEFF","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.0\ufeff""")]
    [InlineData(
        """{"targetFramework":"net8.0\u202E","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.0\u202e""")]
    [InlineData(
        """{"targetFramework":"net8.0\u2066","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.0\u2066""")]
    [InlineData(
        """{"targetFramework":"net8.0\u180E","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.0\u180e""")]
    [InlineData(
        """{"targetFramework":"net8.0\u00A0","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.0\u00a0""")]
    [InlineData(
        """{"targetFramework":"net8.0\u2028","packages":{"PackageA":"*"}}""",
        "$.targetFramework",
        """net8.0\u2028""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"[1.0.0\u00AD]"}}""",
        PackageEntryPath,
        """[1.0.0\u00ad]""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA\u202E":"*"}}""",
        """$.packages["PackageA\u202e"]""",
        """PackageA\u202e""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"*"},"x\u202Ey":1}""",
        """$["x\u202ey"]""",
        """x\u202ey""")]
    [InlineData(
        """{"targetFramework":"net8.0","packages":{"PackageA":"*"},"optimization":"min\u200Bimal"}""",
        "$.optimization",
        """min\u200bimal""")]
    public void Format_and_other_invisible_characters_of_the_input_are_shown_escaped_never_raw(string json, string expectedPath, string escapedValue)
    {
        var error = SingleInputError(json);

        Assert.Equal(expectedPath, error.Path);
        Assert.Contains(escapedValue, error.Message, StringComparison.Ordinal);
        AssertNoInvisibleCharacters(error.Message + error.Path);
    }

    [Fact]
    public void An_ordinary_space_and_text_are_not_escaped_in_messages()
    {
        var error = SingleInputError("""{"targetFramework":"net8.0","packages":{"Package A":"*"}}""");

        Assert.Contains("\"Package A\"", error.Message, StringComparison.Ordinal);
        Assert.Contains("Package A", error.Path, StringComparison.Ordinal);
    }

    // --- Устойчивость: культура и форматирование ---------------------------------------------------------------------

    [Theory]
    [InlineData("ru-RU")]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void Parsing_does_not_depend_on_the_current_culture(string cultureName)
    {
        string[] documents =
        [
            // Запятая в диапазоне и точка в версии не должны читаться через разделители культуры.
            """{"targetFramework":"net8.0","optimization":"minimal","packages":{"A":"[1,5)","B":"1.5","I":"*"},"constraints":{"i":"[1.0.0,)"}}""",
            // «MİNİMAL» с турецкой İ не должно превращаться в «minimal» при culture-зависимом приведении регистра.
            """{"targetFramework":"net8.0","optimization":"MİNİMAL","packages":{"A":"*"}}""",
            // Дубликат «I»/«i» должен находиться и в турецкой культуре.
            """{"targetFramework":"net8.0","packages":{"I":"*","i":"*"}}""",
            """{"targetFramework":"NET8.0","packages":{"A":"1,0.0"}}""",
        ];
        var previous = CultureInfo.CurrentCulture;

        try
        {
            // Эталон — при инвариантной культуре, а не при текущей культуре процесса: иначе на машине, где
            // культура процесса совпадает с проверяемой, строка теории сравнивает культуру саму с собой.
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var expected = documents.Select(Describe).ToArray();

            // Эталон не вырожден: два документа обязаны быть отклонены по своим причинам.
            Assert.StartsWith("ERR UnknownOptimizationMode@$.optimization", expected[1], StringComparison.Ordinal);
            Assert.StartsWith("ERR DuplicatePackageId@$.packages[\"i\"]", expected[2], StringComparison.Ordinal);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

            Assert.Equal(expected, documents.Select(Describe));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("""{"targetFramework":"net8.0","optimization":"latest","packages":{"PackageA":"*","PackageB":"[1.0.0,2.0.0)"},"constraints":{"PackageC":"(,3.0.0)"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"1.*"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*","packagea":"*"}}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"optimization":2}""")]
    [InlineData("""{"targetFramework":"net8.0","packages":{"PackageA":"*"},"constraints":{}}""")]
    public void Formatting_of_the_same_json_does_not_change_the_outcome(string compact)
    {
        // Отступы, переводы строк и CRLF не меняют ни модель, ни набор ошибок с их путями.
        var indented = JsonNode.Parse(compact)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var padded = "\uFEFF\r\n\t " + compact.Replace("\n", "\r\n") + " \r\n";

        Assert.Equal(Describe(compact), Describe(indented));
        Assert.Equal(Describe(compact), Describe(padded));
    }

    // --- Помощники ---------------------------------------------------------------------------------------------------

    private static string WithPackage(string range) => $$$"""{"targetFramework":"net8.0","packages":{"PackageA":"{{{range}}}"}}""";

    private static Requirements ParseSuccessfully(string json)
    {
        var result = RequirementsParser.Parse(json);

        Assert.True(result.IsSuccess, result.ToString());

        return result.Requirements!;
    }

    private static RootRequirement SingleRoot(string json) => Assert.Single(ParseSuccessfully(json).Roots);

    /// <summary>
    /// Разбирает документ, который обязан быть отклонён: единственная ошибка (без каскада следствий) со статусом
    /// <c>InvalidInput</c> и местом в документе.
    /// </summary>
    private static InputError SingleInputError(string json)
    {
        var result = RequirementsParser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Requirements);

        var error = Assert.Single(result.Errors);

        Assert.Equal(SearchStatus.InvalidInput, error.Status);
        Assert.True(!string.IsNullOrWhiteSpace(error.Path) || error.LineNumber is not null, error.ToString());

        return error;
    }

    /// <summary>
    /// Документ отклонён; ошибка указывает путём <paramref name="path"/>, а сообщение называет проблему:
    /// содержит каждое из <paramref name="messageAnchors"/> — имена полей и значения из самого ввода.
    /// </summary>
    private static void RejectedAt(string json, string path, params string[] messageAnchors)
    {
        var error = SingleInputError(json);

        Assert.Equal(path, error.Path);
        foreach (var anchor in messageAnchors)
        {
            Assert.Contains(anchor, error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Краткое описание исхода разбора: модель или список ошибок с путями — без позиций.</summary>
    private static string Describe(string json)
    {
        var result = RequirementsParser.Parse(json);
        if (!result.IsSuccess)
        {
            return "ERR " + string.Join(" | ", result.Errors.Select(e => $"{e.Code}@{e.Path}"));
        }

        var requirements = result.Requirements!;
        var constraints = requirements.Roots
            .Select(root => $"{root.Id.Value}={root.Range}{(root.HasConstraint ? $" (constraint {root.ConstraintRange})" : "")}")
            .Concat(requirements.Constraints.Select(constraint => $"{constraint.Id.Value}~{constraint.Range}"));

        return $"OK {TargetFrameworks.GetCanonicalName(requirements.TargetFramework)} {requirements.Optimization} {requirements.Prerelease}: " +
            string.Join("; ", constraints);
    }
}
