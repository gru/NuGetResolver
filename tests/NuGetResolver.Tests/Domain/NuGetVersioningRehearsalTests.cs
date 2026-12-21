using System.Reflection;
using NuGet.Versioning;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Репетиция NuGet.Versioning 7.9.1 (SDK 8.0.x, net8.0): факты, на которые опирается доменная модель.
/// Каждый тест закрепляет одно утверждение; если библиотека сменится и поведение изменится, упадёт именно он.
/// </summary>
public sealed class NuGetVersioningRehearsalTests
{
    // ---- Bare version ----

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    public void VersionRange_Parse_bare_version_gives_an_inclusive_minimum_without_maximum(string text)
    {
        var range = VersionRange.Parse(text);

        Assert.True(range.HasLowerBound);
        Assert.True(range.IsMinInclusive);
        Assert.Equal(new NuGetVersion("1.0.0"), range.MinVersion);
        Assert.False(range.HasUpperBound);
        Assert.Equal("[1.0.0, )", range.ToString());
    }

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("[v1.0.0]")]
    public void VersionRange_Parse_rejects_v_prefix_with_ArgumentException(string text)
        => Assert.Throws<ArgumentException>(() => VersionRange.Parse(text));

    // ---- «Любая версия» и floating ranges ----

    [Fact]
    public void VersionRange_Parse_star_is_a_floating_range()
    {
        var star = VersionRange.Parse("*");

        Assert.True(star.IsFloating);
        Assert.Equal("[*, )", star.ToString());
    }

    // Поэтому «любая версия» в модели — VersionRange.All, а не результат разбора «*».
    [Fact]
    public void VersionRange_All_is_unbounded_and_not_floating()
    {
        Assert.False(VersionRange.All.IsFloating);
        Assert.Equal("(, )", VersionRange.All.ToString());
        Assert.False(VersionRange.All.HasLowerBound);
        Assert.False(VersionRange.All.HasUpperBound);
    }

    [Theory]
    [InlineData("1.0.0-*")]
    [InlineData("1.*")]
    [InlineData("*-*")]
    [InlineData("1.0.*")]
    [InlineData("[*, )")]
    public void VersionRange_Parse_accepts_floating_ranges_with_IsFloating_true(string text)
        => Assert.True(VersionRange.Parse(text).IsFloating);

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("[1.0.0")]
    public void VersionRange_TryParse_returns_false_for_invalid_input(string text)
        => Assert.False(VersionRange.TryParse(text, out _));

    [Fact]
    public void VersionRange_TryParse_returns_false_for_null()
        => Assert.False(VersionRange.TryParse(null!, out _));

    // ---- Краевые пробелы ----

    [Theory]
    [InlineData(" 1.0.0 ")]
    [InlineData("\t1.0.0")]
    public void VersionRange_Parse_trims_edge_whitespace(string text)
        => Assert.Equal("[1.0.0, )", VersionRange.Parse(text).ToString());

    // ---- Prerelease ----

    [Theory]
    [InlineData("[1.0.0,2.0.0)", "1.5.0-beta")]
    [InlineData("[1.0.0-beta,2.0.0)", "1.0.0-rc")]
    [InlineData("[1.0.0,2.0.0)", "2.0.0-beta")]
    [InlineData("(,3.0.0)", "3.0.0-beta")]
    public void VersionRange_Satisfies_does_not_exclude_prerelease(string rangeText, string versionText)
        => Assert.True(VersionRange.Parse(rangeText).Satisfies(new NuGetVersion(versionText)));

    [Theory]
    [InlineData("[1.0.0]", "1.0.0-beta")]
    [InlineData("[1.0.0-beta,)", "1.0.0-alpha")]
    public void VersionRange_Satisfies_compares_prerelease_by_SemVer_order(string rangeText, string versionText)
        => Assert.False(VersionRange.Parse(rangeText).Satisfies(new NuGetVersion(versionText)));

    // Модель опирается на внутренний флаг NuGet: диапазон «запрашивает» prerelease, только если одна из границ prerelease.
    [Fact]
    public void VersionRangeBase_HasPrereleaseBounds_is_internal_and_agrees_with_the_model_flag()
    {
        var nuGetFlag = typeof(VersionRangeBase).GetProperty("HasPrereleaseBounds", BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(nuGetFlag);
        Assert.False(nuGetFlag!.GetMethod!.IsPublic);

        string[] texts =
        [
            "*", "(, )", "[1.0.0,)", "(,1.0.0)", "[1.0.0,2.0.0)", "[1.0.0+abc,)", "[1.0.0]", "[1.0.0,1.0.0]",
            "[1.0.0-beta,)", "(,1.0.0-beta)", "[1.0.0-beta,2.0.0)", "[1.0.0,2.0.0-beta)", "[1.0.0-beta,1.0.0-rc]",
            "[1.0.0-b,)", "(1.0.0-beta,)", "1.0.0-beta", "[1.0.0-Beta]",
        ];

        foreach (var text in texts)
        {
            Assert.Equal((bool)nuGetFlag.GetValue(VersionRange.Parse(text))!, PackageVersionRange.Parse(text).HasPrereleaseBounds);
        }
    }

    // ---- Сравнение версий ----

    [Fact]
    public void Exact_range_satisfies_the_same_version_written_with_four_components()
    {
        Assert.True(VersionRange.Parse("[2.10.0]").Satisfies(new NuGetVersion("2.10.0.0")));
        Assert.Equal(new NuGetVersion("2.10.0"), new NuGetVersion("2.10.0.0"));
    }

    [Theory]
    [InlineData("2.10.0", "2.9.0")]
    [InlineData("1.0.0", "1.0.0-beta")]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2")]
    public void Versions_compare_numerically_not_as_strings(string greater, string lesser)
        => Assert.True(new NuGetVersion(greater).CompareTo(new NuGetVersion(lesser)) > 0);

    [Fact]
    public void Range_bounds_compare_numerically_not_as_strings()
        => Assert.True(VersionRange.Parse("[2.9.1,)").Satisfies(new NuGetVersion("2.10.0")));

    [Theory]
    [InlineData("1.0.0", "1.0.0+abc")]
    [InlineData("1.0.0-Beta", "1.0.0-beta")]
    public void NuGetVersion_equality_ignores_build_metadata_and_label_case(string left, string right)
        => Assert.Equal(new NuGetVersion(left), new NuGetVersion(right));

    [Fact]
    public void NuGetVersion_equality_distinguishes_release_labels()
        => Assert.NotEqual(new NuGetVersion("1.0.0-beta+abc"), new NuGetVersion("1.0.0-beta.1+abc"));

    // ---- Канонический вывод ----

    [Theory]
    [InlineData("[2.10.0,)", "[2.10.0, )")]
    [InlineData("[2.10.0]", "[2.10.0, 2.10.0]")]
    [InlineData("(,3.0.0)", "(, 3.0.0)")]
    [InlineData("[2.0.0,3.0.0)", "[2.0.0, 3.0.0)")]
    [InlineData("(2.0.0,)", "(2.0.0, )")]
    [InlineData("(, )", "(, )")]
    public void VersionRange_canonical_output_has_space_after_comma(string text, string expected)
        => Assert.Equal(expected, VersionRange.Parse(text).ToString());

    // Поэтому модель строит каноническую строку диапазона сама — с метками в нижнем регистре.
    [Fact]
    public void VersionRange_ToString_keeps_the_case_of_release_labels_in_bounds()
        => Assert.Equal("[1.0.0-RC.1, )", VersionRange.Parse("[1.0.0-RC.1,)").ToString());

    [Fact]
    public void NuGetVersion_ToNormalizedString_keeps_the_case_of_release_labels()
        => Assert.Equal("1.0.0-Beta.1", new NuGetVersion("1.0.0-Beta.1+build").ToNormalizedString());

    [Fact]
    public void NuGetVersion_ToString_drops_build_metadata_and_ToFullString_keeps_it()
    {
        var version = new NuGetVersion("1.0.0+abc");

        Assert.Equal("1.0.0", version.ToString());
        Assert.Equal("1.0.0+abc", version.ToFullString());
        Assert.Equal("1.0.0", version.ToNormalizedString());
    }

    [Fact]
    public void NuGetVersion_ToString_is_legacy_while_ToNormalizedString_normalizes()
    {
        Assert.Equal("1.0", new NuGetVersion("1.0").ToString());
        Assert.Equal("1.0.0", new NuGetVersion("1.0").ToNormalizedString());
        Assert.Equal("1.0.0.0", new NuGetVersion("1.0.0.0").ToString());
    }

    // ---- Парсинг версий ----

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("1.0.0-beta.01")]
    public void NuGetVersion_Parse_rejects_invalid_strings_with_ArgumentException(string text)
        => Assert.Throws<ArgumentException>(() => NuGetVersion.Parse(text));

    [Theory]
    [InlineData(" 1.0.0")]
    [InlineData("1.0.0 ")]
    public void NuGetVersion_Parse_trims_edge_whitespace(string text)
        => Assert.Equal("1.0.0", NuGetVersion.Parse(text).ToNormalizedString());

    // ---- Пустые и вырожденные диапазоны ----

    // NuGet принимает диапазон с совпадающими исключёнными границами, в котором нет ни одной версии.
    [Fact]
    public void VersionRange_Parse_accepts_an_empty_range()
    {
        var range = VersionRange.Parse("(1.0.0,1.0.0)");

        Assert.Equal(range.MinVersion, range.MaxVersion);
        Assert.False(range.Satisfies(new NuGetVersion("1.0.0")));
        Assert.False(range.Satisfies(new NuGetVersion("1.0.0-beta")));
        Assert.False(range.Satisfies(new NuGetVersion("1.0.0.1")));
    }

    [Theory]
    [InlineData("[1.0.0,1.0.0)")]
    [InlineData("(1.0.0,1.0.0]")]
    [InlineData("[1.0.0,1.0.0+abc)")]
    public void VersionRange_Parse_rejects_some_degenerate_ranges(string text)
    {
        Assert.Throws<ArgumentException>(() => VersionRange.Parse(text));
        Assert.False(VersionRange.TryParse(text, out _));
    }

    [Fact]
    public void VersionRange_None_rejects_every_version()
    {
        Assert.Equal("(0.0.0, 0.0.0)", VersionRange.None.ToString());
        Assert.False(VersionRange.None.Satisfies(new NuGetVersion("0.0.0")));
        Assert.False(VersionRange.None.Satisfies(new NuGetVersion("1.0.0")));
    }

    // ---- Пересечение ----

    // Утверждение «у VersionRange нет публичного пересечения» неверно для 7.9.1: CommonSubSet публичен,
    // а проверки ширины (HasValidRange) в публичном API нет — поэтому пустоту пересечения модель определяет сама.
    [Fact]
    public void VersionRange_exposes_public_CommonSubSet_and_keeps_HasValidRange_non_public()
    {
        var publicStaticNames = typeof(VersionRange)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(static m => m.Name)
            .ToArray();

        Assert.Contains("CommonSubSet", publicStaticNames);
        Assert.DoesNotContain("HasValidRange", publicStaticNames);
        Assert.NotNull(typeof(VersionRange).GetMethod("HasValidRange", BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Theory]
    [InlineData("[1.0.0,2.0.0)", "(1.0.0,3.0.0]", "(1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,2.0.0)", "[1.0.0.0,2.0.0)", "[1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,2.0.0]", "[2.0.0,3.0.0)", "[2.0.0, 2.0.0]")]
    [InlineData("[1.0.0,2.0.0)", "[2.0.0,3.0.0)", "(0.0.0, 0.0.0)")]
    [InlineData("[1.0.0]", "(1.0.0,)", "(0.0.0, 0.0.0)")]
    [InlineData("[1.0.0]", "[1.0.0]", "[1.0.0, 1.0.0]")]
    [InlineData("[2.10.0]", "[2.10.0.0]", "[2.10.0, 2.10.0]")]
    [InlineData("[1.0.0-beta,2.0.0)", "[1.0.0-rc,)", "[1.0.0-rc, 2.0.0)")]
    [InlineData("[1.0.0-beta,1.0.0)", "[1.0.0-beta.2,)", "[1.0.0-beta.2, 1.0.0)")]
    [InlineData("[1.0.0,)", "(,2.0.0)", "[1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,)", "(1.0.0,)", "(1.0.0, )")]
    [InlineData("(, )", "[1.0.0]", "[1.0.0, 1.0.0]")]
    [InlineData("(, )", "(, )", "(, )")]
    public void VersionRange_CommonSubSet_returns_greatest_common_range_or_None(string leftText, string rightText, string expected)
    {
        var result = VersionRange.CommonSubSet([VersionRange.Parse(leftText), VersionRange.Parse(rightText)]);

        Assert.Equal(expected, result!.ToString());
    }

    // Прежде чем пользоваться CommonSubSet как оракулом: он сам даёт ровно общие версии.
    [Fact]
    public void VersionRange_CommonSubSet_satisfies_exactly_the_versions_common_to_both_ranges_over_a_grid()
    {
        var versions = RangeGrid.SampleVersions().Select(static v => v.Value).ToArray();
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.Bounds).Select(static r => r.Value).ToArray();

        foreach (var left in ranges)
        {
            foreach (var right in ranges)
            {
                var common = VersionRange.CommonSubSet([left, right]);
                var expected = versions.Where(v => left.Satisfies(v) && right.Satisfies(v)).ToArray();
                var actual = VersionRange.None.Equals(common) ? Array.Empty<NuGetVersion>() : versions.Where(common.Satisfies).ToArray();

                Assert.True(
                    expected.SequenceEqual(actual),
                    $"[{left}] ∩ [{right}] = {common}: ожидалось {{{Text(expected)}}}, получено {{{Text(actual)}}}");
            }
        }
    }

    private static string Text(IEnumerable<NuGetVersion> versions) =>
        string.Join(", ", versions.Select(static v => v.ToNormalizedString()));

    [Fact]
    public void VersionRange_CommonSubSet_returns_None_for_disjoint_ranges()
        => Assert.Equal(
            VersionRange.None,
            VersionRange.CommonSubSet([VersionRange.Parse("[1.0.0]"), VersionRange.Parse("(1.0.0,)")]));

    [Fact]
    public void VersionRange_CommonSubSet_returns_None_for_an_empty_sequence()
        => Assert.Equal(VersionRange.None, VersionRange.CommonSubSet([]));

    [Fact]
    public void VersionRange_CommonSubSet_throws_on_null_items()
        => Assert.Throws<NullReferenceException>(
            () => VersionRange.CommonSubSet([null!, VersionRange.Parse("[1.0.0,)")]));

    // NuGet не гарантирует полезный хеш для диапазонов: у «1.0.0» и «[1.0.0, )» он нулевой,
    // поэтому доменная модель считает хеш диапазона сама.
    [Fact]
    public void VersionRange_GetHashCode_gives_zero_for_equal_ranges_with_minimum_1_0_0()
    {
        Assert.Equal(0, VersionRange.Parse("1.0.0").GetHashCode());
        Assert.Equal(0, VersionRange.Parse("[1.0.0, )").GetHashCode());
    }
}
