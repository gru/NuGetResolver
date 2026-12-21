using System.Text.RegularExpressions;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Идентификатор пакета по ТЗ §4.1 («JSON-ключи ID пакетов сравниваются без учёта регистра») и §5
/// («стабильная сортировка по ID»): равенство и хеш без учёта регистра, исходный регистр для вывода,
/// детерминированный порядок, нормализованный ключ, согласованный с равенством, и синтаксис ID самого NuGet.
/// </summary>
public sealed class PackageIdTests
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-+";

    // ---- T03: сравнение без учёта регистра ----

    [Fact]
    public void T03_Ids_differing_only_by_case_are_equal_and_share_the_hash()
    {
        var upper = PackageId.Create("PackageC");
        var lower = PackageId.Create("packagec");

        Assert.Equal(upper, lower);
        Assert.Equal(upper.GetHashCode(), lower.GetHashCode());
    }

    [Fact]
    public void T03_Ids_differing_only_by_case_hit_the_same_dictionary_slot()
    {
        var versions = new Dictionary<PackageId, string> { [PackageId.Create("PackageC")] = "2.10.0" };

        Assert.Equal("2.10.0", versions[PackageId.Create("PACKAGEC")]);
        Assert.True(versions.ContainsKey(PackageId.Create("packagec")));
    }

    [Fact]
    public void T03_Ids_differing_only_by_case_compare_as_equal()
    {
        var upper = PackageId.Create("PACKAGEC");
        var lower = PackageId.Create("packagec");

        Assert.Equal(0, upper.CompareTo(lower));
        Assert.True(upper == lower);
        Assert.False(upper != lower);
    }

    [Fact]
    public void Different_ids_are_not_equal()
        => Assert.NotEqual(PackageId.Create("PackageC"), PackageId.Create("PackageD"));

    // Ординальное сравнение без учёта регистра на не-ASCII уже, чем приведение к нижнему регистру:
    // «ß» и «ẞ» — разные ID, и нормализованные ключи у них разные.
    [Fact]
    public void Ids_compare_ordinal_ignore_case()
    {
        var sharpS = PackageId.Create("ß");
        var capitalSharpS = PackageId.Create("ẞ");

        Assert.NotEqual(sharpS, capitalSharpS);
        Assert.NotEqual(sharpS.NormalizedValue, capitalSharpS.NormalizedValue);
    }

    // ---- Порядок ----

    [Theory]
    [InlineData("b", "a", 1)]
    [InlineData("B", "a", 1)]
    [InlineData("a", "B", -1)]
    [InlineData("a", "a", 0)]
    [InlineData("A", "a", 0)]
    [InlineData("PackageB", "PackageB", 0)]
    [InlineData("packagea", "PackageB", -1)]
    [InlineData("10", "9", -1)]
    [InlineData("_", "a", 1)] // ординально без учёта регистра «_» (0x5F) больше «A» (0x41)
    public void Ordering_is_ordinal_ignore_case(string leftText, string rightText, int expectedSign)
    {
        var left = PackageId.Create(leftText);
        var right = PackageId.Create(rightText);

        Assert.Equal(expectedSign, Math.Sign(left.CompareTo(right)));
        Assert.Equal(expectedSign > 0, left > right);
        Assert.Equal(expectedSign < 0, left < right);
        Assert.Equal(expectedSign >= 0, left >= right);
        Assert.Equal(expectedSign <= 0, left <= right);
    }

    [Fact]
    public void Sorting_by_ID_is_case_insensitive_ordinal_and_keeps_the_original_case()
    {
        var ids = new[] { "serilog", "PackageB", "packagea", "ApprovalTests" }
            .Select(PackageId.Create)
            .OrderBy(static id => id, Comparer<PackageId>.Default)
            .Select(static id => id.Value)
            .ToArray();

        Assert.Equal(["ApprovalTests", "packagea", "PackageB", "serilog"], ids);
    }

    // Стабильная сортировка по ID (ТЗ §5): порядок определяется только ID, а не порядком ввода или регистром.
    [Fact]
    public void Sorting_is_independent_of_input_order_and_letter_case()
    {
        string[] forward = ["PackageC", "packagea", "PACKAGEB"];
        string[] backward = ["packageb", "PACKAGEA", "PackageC"];

        var first = SortedNormalized(forward);
        var second = SortedNormalized(backward);

        Assert.Equal(["PACKAGEA", "PACKAGEB", "PACKAGEC"], first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void Null_is_less_than_any_id()
    {
        var id = PackageId.Create("A");

        Assert.True(id.CompareTo(null) > 0);
        Assert.True(id != null);
        Assert.False(id == null);
    }

    // ---- Исходный регистр и нормализованное представление ----

    [Fact]
    public void Create_keeps_the_original_case_for_output()
    {
        var id = PackageId.Create("Serilog.Extensions.Logging");

        Assert.Equal("Serilog.Extensions.Logging", id.Value);
        Assert.Equal("Serilog.Extensions.Logging", id.ToString());
    }

    [Fact]
    public void Create_normalizes_to_upper_case_as_a_convenience_view()
        => Assert.Equal("SERILOG.EXTENSIONS.LOGGING", PackageId.Create("Serilog.Extensions.Logging").NormalizedValue);

    // Нормализованное представление — ключ без учёта регистра, согласованный с равенством: равные ID дают равные
    // ключи, разные — разные. Приведение к нижнему регистру этому условию не удовлетворяет: «K» (U+212A) и «K»
    // в нижнем регистре совпадают, хотя NuGet считает их разными ID, а «µ» и «Μ» равны, хотя в нижнем — различны.
    [Theory]
    [InlineData("PackageK", "packagek", true)]
    [InlineData("Package\u212A", "PackageK", false)]
    [InlineData("Package\u00DF", "Package\u1E9E", false)]
    [InlineData("Package\u00B5", "Package\u039C", true)]
    public void NormalizedValue_agrees_with_equality_on_non_ASCII_letters(string leftText, string rightText, bool equal)
    {
        var left = PackageId.Create(leftText);
        var right = PackageId.Create(rightText);

        Assert.Equal(equal, left.Equals(right));
        Assert.Equal(equal, left.NormalizedValue == right.NormalizedValue);
    }

    // Оракул по всему BMP: для каждого допустимого символа ключ согласован с ординальным сравнением без учёта
    // регистра — тем самым, которым пользуется NuGet (StringComparer.OrdinalIgnoreCase).
    [Fact]
    public void NormalizedValue_agrees_with_ordinal_ignore_case_equality_over_the_BMP()
    {
        // Единственное расхождение — сама платформа, и только в ICU-режиме: StringComparer.OrdinalIgnoreCase
        // не считает «ſ» (U+017F) равным «S»/«s», хотя его простое инвариантное отображение в верхний регистр — «S»
        // (в globalization-invariant режиме они равны). Пары с его участием из проверки «разные ключи» исключены.
        const char LongS = '\u017F';

        var keyOf = new Dictionary<char, string>();
        for (var code = 0; code <= 0xFFFF; code++)
        {
            var c = (char)code;
            if (char.IsSurrogate(c) || !PackageId.IsValid(c.ToString()))
            {
                continue;
            }

            keyOf[c] = PackageId.Create(c.ToString()).NormalizedValue;
        }

        Assert.True(keyOf.Count > 50_000, "Оракул должен перебирать существенную часть BMP.");

        // Равные по OrdinalIgnoreCase символы дают равные ключи.
        foreach (var (c, key) in keyOf)
        {
            foreach (var other in new[] { char.ToLowerInvariant(c), char.ToUpperInvariant(c) })
            {
                if (char.IsSurrogate(other) || other == c || !keyOf.ContainsKey(other))
                {
                    continue;
                }

                if (string.Equals(c.ToString(), other.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    Assert.True(key == keyOf[other], $"«{c}» (U+{(int)c:X4}) и «{other}» (U+{(int)other:X4}) равны без учёта регистра, но ключи разные.");
                }
            }
        }

        // Равные ключи — только у равных без учёта регистра символов.
        foreach (var group in keyOf.GroupBy(static p => p.Value, StringComparer.Ordinal))
        {
            var chars = group.Select(static p => p.Key).ToArray();
            for (var i = 0; i < chars.Length; i++)
            {
                for (var j = i + 1; j < chars.Length; j++)
                {
                    if (chars[i] == LongS || chars[j] == LongS)
                    {
                        continue;
                    }

                    Assert.True(
                        string.Equals(chars[i].ToString(), chars[j].ToString(), StringComparison.OrdinalIgnoreCase),
                        $"«{chars[i]}» (U+{(int)chars[i]:X4}) и «{chars[j]}» (U+{(int)chars[j]:X4}) — разные ID, но ключ общий «{group.Key}».");
                }
            }
        }
    }

    // ---- Допустимость: синтаксис ID NuGet ----

    [Fact]
    public void Empty_id_is_not_allowed()
    {
        Assert.Throws<FormatException>(() => PackageId.Create(string.Empty));
        Assert.Throws<FormatException>(() => PackageId.Create(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" PackageA")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a:b")]
    [InlineData("a\0b")]
    [InlineData("a..b")]
    [InlineData("Package\u200BA")]
    public void Invalid_ids_are_rejected_by_TryCreate_and_IsValid(string? value)
    {
        var created = PackageId.TryCreate(value, out var id);

        Assert.False(PackageId.IsValid(value));
        Assert.False(created);
        Assert.Null(id);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData(" PackageA")]
    [InlineData("PackageA ")]
    [InlineData("Package A")]
    [InlineData("\tPackageA")]
    [InlineData("Package\nA")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a?b")]
    [InlineData("a*b")]
    [InlineData("a\"b")]
    [InlineData("a\0b")]
    [InlineData("a@b")]
    [InlineData("a+b")]
    [InlineData("a#b")]
    [InlineData("Package\u200BA")]
    [InlineData("\u00AD")]
    [InlineData("a\u180Eb")]
    [InlineData("Package\uFEFF")]
    [InlineData("Package\u202E")]
    [InlineData(".PackageA")]
    [InlineData("PackageA.")]
    [InlineData("-PackageA")]
    [InlineData("PackageA-")]
    [InlineData("a..b")]
    [InlineData("a.-b")]
    [InlineData("a-.b")]
    [InlineData("a--b")]
    public void Invalid_ids_are_rejected_by_Create(string value)
        => Assert.Throws<FormatException>(() => PackageId.Create(value));

    // Синтаксис ID — правило самого NuGet (PackageIdValidator в NuGet.Packaging): слова из букв, цифр и «_»,
    // разделённые одиночными «.» или «-». Модель воспроизводит его посимвольно; сверка — с регулярным выражением.
    [Theory]
    [InlineData("PackageA")]
    [InlineData("Serilog.Extensions.Logging")]
    [InlineData("Microsoft.NETFramework.ReferenceAssemblies")]
    [InlineData("runtime.osx.10.10-x64.CoreCompat.System.Uri")]
    [InlineData("System.Text.Encodings.Web")]
    [InlineData("jQuery-vsdoc")]
    [InlineData("_private")]
    [InlineData("1")]
    [InlineData("Package.A-1_b")]
    [InlineData("Ünïcödé.Päckage")]
    public void Real_world_ids_pass_validation(string value)
    {
        var id = PackageId.Create(value);

        Assert.True(PackageId.IsValid(value));
        Assert.Equal(value, id.Value);
    }

    [Fact]
    public void Invalid_id_message_names_the_NuGet_syntax_and_the_value()
    {
        var exception = Assert.Throws<FormatException>(() => PackageId.Create("a..b"));

        Assert.Contains("NuGet", exception.Message, StringComparison.Ordinal);
        Assert.Contains("\"a..b\"", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validity_agrees_with_the_NuGet_id_regex_for_arbitrary_input()
    {
        var nuGetId = new Regex(@"^\w+([.-]\w+)*\z", RegexOptions.CultureInvariant);
        var random = new Random(20261221);
        const string alphabet = "ABCabc019._-+@ #/\\:\"|?*<>\u200B\u00AD\u00DF\u212A\u017F\u00B5\u039C\u0301\u203F\u65E5\U0001D400";

        var texts = new List<string> { "PackageA", "a..b", "a.b-c", ".a", "a.", "-", "a\u0301", "\u203F", "\U0001D400" };
        for (var i = 0; i < 20000; i++)
        {
            texts.Add(RandomText(random, alphabet, random.Next(0, 7)));
        }

        foreach (var text in texts)
        {
            Assert.True(
                nuGetId.IsMatch(text) == PackageId.IsValid(text),
                $"IsValid и регулярное выражение NuGet разошлись на «{Escape(text)}».");
        }
    }

    [Fact]
    public void TryCreate_returns_an_instance_equal_to_Create()
    {
        var created = PackageId.TryCreate("PackageA", out var id);

        Assert.True(created);
        Assert.Equal(PackageId.Create("PackageA"), id);
    }

    // ---- Согласованность равенства, хеша и порядка на произвольных ID ----

    [Fact]
    public void Equals_hash_and_relational_operators_are_consistent_for_arbitrary_ids()
    {
        var random = new Random(20261221);
        var ids = RandomIdsInBothCases(random, 1500);

        for (var i = 0; i < 20000; i++)
        {
            var left = ids[random.Next(ids.Count)];
            var right = i % 4 == 0
                ? PackageId.Create(left.Value.ToUpperInvariant())
                : ids[random.Next(ids.Count)];
            var comparison = left.CompareTo(right);

            Assert.Equal(comparison == 0, left.Equals(right));
            Assert.Equal(comparison == 0, left == right);
            Assert.Equal(comparison != 0, left != right);
            Assert.Equal(comparison > 0, left > right);
            Assert.Equal(comparison < 0, left < right);
            Assert.Equal(comparison >= 0, left >= right);
            Assert.Equal(comparison <= 0, left <= right);
            Assert.Equal(-Math.Sign(comparison), Math.Sign(right.CompareTo(left)));

            if (comparison == 0)
            {
                Assert.Equal(left.GetHashCode(), right.GetHashCode());
            }
        }
    }

    private static string[] SortedNormalized(IEnumerable<string> values)
        => values
            .Select(PackageId.Create)
            .OrderBy(static id => id, Comparer<PackageId>.Default)
            .Select(static id => id.NormalizedValue)
            .ToArray();

    private static string RandomText(Random random, string alphabet, int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[random.Next(alphabet.Length)];
        }

        return new string(chars);
    }

    private static string Escape(string text) =>
        string.Concat(text.Select(c => c < 0x20 || c > 0x7E ? $"\\u{(int)c:x4}" : c.ToString()));

    /// <summary>Случайные допустимые ID вместе с их записью в верхнем и нижнем регистре.</summary>
    private static List<PackageId> RandomIdsInBothCases(Random random, int count)
    {
        var ids = new List<PackageId>();

        for (var i = 0; i < count; i++)
        {
            var length = random.Next(1, 9);
            var chars = new char[length];

            for (var j = 0; j < length; j++)
            {
                chars[j] = Alphabet[random.Next(Alphabet.Length)];
            }

            var text = new string(chars);

            // Сравниваются имена, а не отклонённый ввод: «+», точка и дефис подряд или по краям — недопустимы.
            if (!PackageId.IsValid(text))
            {
                continue;
            }

            ids.Add(PackageId.Create(text));
            ids.Add(PackageId.Create(text.ToUpperInvariant()));
            ids.Add(PackageId.Create(text.ToLowerInvariant()));
        }

        return ids;
    }
}
