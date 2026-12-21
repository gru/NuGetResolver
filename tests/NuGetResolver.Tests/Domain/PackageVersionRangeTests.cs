using NuGet.Versioning;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Диапазоны версий по ТЗ §4.2, §4.1 и §6.3: фильтрация кандидатов по выражениям из таблицы §4.2 (T02),
/// канонический вывод, пересечение диапазонов и политика prerelease (T16).
/// </summary>
public sealed class PackageVersionRangeTests
{
    private static PackageVersionRange Parse(string text) => PackageVersionRange.Parse(text);

    private static PackageVersion Version(string text) => PackageVersion.Parse(text);

    // ---- T02: фильтрация кандидатов по диапазону (таблица ТЗ §4.2) ----

    [Theory]
    [InlineData("*", "0.0.0", true)]
    [InlineData("*", "999.0.0", true)]
    [InlineData("[2.10.0]", "2.10.0", true)]
    [InlineData("[2.10.0]", "2.9.9", false)]
    [InlineData("[2.10.0]", "2.10.1", false)]
    [InlineData("[2.10.0]", "2.10.0-beta", false)]
    [InlineData("[2.10.0,)", "2.10.0", true)]
    [InlineData("[2.10.0,)", "2.10.1", true)]
    [InlineData("[2.10.0,)", "3.0.0", true)]
    [InlineData("[2.10.0,)", "2.9.9", false)]
    [InlineData("(2.0.0,)", "2.0.1", true)]
    [InlineData("(2.0.0,)", "3.0.0", true)]
    [InlineData("(2.0.0,)", "2.0.0", false)]
    [InlineData("(2.0.0,)", "1.9.9", false)]
    [InlineData("(,3.0.0)", "2.9.9", true)]
    [InlineData("(,3.0.0)", "0.0.0", true)]
    [InlineData("(,3.0.0)", "3.0.0", false)]
    [InlineData("(,3.0.0)", "3.0.1", false)]
    [InlineData("(,3.0.0]", "3.0.0", true)]
    [InlineData("(,3.0.0]", "2.9.9", true)]
    [InlineData("(,3.0.0]", "3.0.1", false)]
    [InlineData("[2.0.0,3.0.0)", "2.0.0", true)]
    [InlineData("[2.0.0,3.0.0)", "2.9.9", true)]
    [InlineData("[2.0.0,3.0.0)", "3.0.0", false)]
    [InlineData("[2.0.0,3.0.0)", "1.9.9", false)]
    [InlineData("[2.0.0,3.0.0]", "2.0.0", true)]
    [InlineData("[2.0.0,3.0.0]", "3.0.0", true)]
    [InlineData("[2.0.0,3.0.0]", "3.0.1", false)]
    [InlineData("(2.0.0,3.0.0)", "2.5.0", true)]
    [InlineData("(2.0.0,3.0.0)", "2.0.0", false)]
    [InlineData("(2.0.0,3.0.0)", "3.0.0", false)]
    public void T02_Satisfies_keeps_only_versions_inside_the_range(string rangeText, string versionText, bool expected)
        => Assert.Equal(expected, Parse(rangeText).Satisfies(Version(versionText)));

    // Строковое сравнение считало бы «2.10.0» < «2.9.0» и «2.9.99» > «2.10.0»; NuGet сравнивает числа.
    [Theory]
    [InlineData("[2.9.0,)", "2.10.0", true)]
    [InlineData("(,2.10.0)", "2.10.0", false)]
    [InlineData("(,2.10.0)", "2.9.0", true)]
    [InlineData("[2.9.0,2.10.0)", "2.9.99", true)]
    [InlineData("[1.0.0,1.0.10)", "1.0.9", true)]
    [InlineData("(,1.0.10)", "1.0.10", false)]
    [InlineData("[1.0.0.1,)", "1.0.0.1", true)]
    [InlineData("(,1.0.0.1)", "1.0.0.1", false)]
    public void T02_Versions_compare_numerically_not_as_strings(string rangeText, string versionText, bool expected)
        => Assert.Equal(expected, Parse(rangeText).Satisfies(Version(versionText)));

    [Theory]
    [InlineData("[1.0]", "1.0.0")]
    [InlineData("[1.0.0]", "1.0")]
    [InlineData("[1.0.0.0]", "1.0")]
    [InlineData("[2.10.0]", "2.10.0.0")]
    [InlineData("[2.10.0.0]", "2.10.0")]
    [InlineData("[2.10.0]", "2.10.0+build.7")]
    [InlineData("[1.0.0+abc]", "1.0.0")]
    [InlineData("[1.0.0-Beta]", "1.0.0-beta")]
    public void T02_Normalized_spellings_denote_the_same_version(string rangeText, string versionText)
        => Assert.True(Parse(rangeText).Satisfies(Version(versionText)));

    [Fact]
    public void T02_Star_means_any_version()
        => Assert.Same(PackageVersionRange.All, Parse("*"));

    [Fact]
    public void T02_Canonical_unbounded_form_is_the_same_any_version()
        => Assert.Same(PackageVersionRange.All, Parse("(, )"));

    [Fact]
    public void T02_Any_version_has_no_bounds()
    {
        var any = PackageVersionRange.All;

        Assert.True(any.IsAll);
        Assert.False(any.HasMinimum);
        Assert.False(any.HasMaximum);
    }

    [Fact]
    public void T02_Any_version_is_not_a_floating_range()
        => Assert.False(Parse("*").Value.IsFloating);

    [Theory]
    [InlineData("0.0.0")]
    [InlineData("2.9.0")]
    [InlineData("10.0.0")]
    [InlineData("1.0.0-beta")]
    public void T02_Any_version_accepts_every_version_including_prerelease(string versionText)
        => Assert.True(PackageVersionRange.All.Satisfies(Version(versionText)));

    [Fact]
    public void T02_Any_version_prints_as_the_unbounded_NuGet_form()
        => Assert.Equal("(, )", Parse("*").ToString());

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    public void T02_Bare_version_is_an_inclusive_minimum_not_an_exact_version(string text)
    {
        var range = Parse(text);

        Assert.False(range.IsExact);
        Assert.Equal(Version("1.0.0"), range.MinVersion);
        Assert.True(range.IsMinInclusive);
        Assert.False(range.HasMaximum);
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("2.10.0")]
    public void T02_Bare_version_is_the_same_as_AtLeast(string versionText)
        => Assert.Equal(PackageVersionRange.AtLeast(Version(versionText)), Parse(versionText));

    // ---- Канонический вывод ----

    [Theory]
    [InlineData("1.0.0", "[1.0.0, )")]
    [InlineData("1.0", "[1.0.0, )")]
    [InlineData("1.0.0.0", "[1.0.0, )")]
    [InlineData("01.0.0", "[1.0.0, )")]
    [InlineData("1.0.0+abc", "[1.0.0, )")]
    [InlineData("1.0.0-beta", "[1.0.0-beta, )")]
    [InlineData("1.0.0-RC.1", "[1.0.0-rc.1, )")]
    [InlineData("[2.10.0]", "[2.10.0, 2.10.0]")]
    [InlineData("[2.10.0,)", "[2.10.0, )")]
    [InlineData("[2.10.0, )", "[2.10.0, )")]
    [InlineData("[2.10.0.0,)", "[2.10.0, )")]
    [InlineData("(2.0.0,)", "(2.0.0, )")]
    [InlineData("(,3.0.0)", "(, 3.0.0)")]
    [InlineData("(,3.0.0]", "(, 3.0.0]")]
    [InlineData("[2.0.0,3.0.0)", "[2.0.0, 3.0.0)")]
    [InlineData("[2.0.0,3.0.0]", "[2.0.0, 3.0.0]")]
    [InlineData("(1.0.0,2.0.0]", "(1.0.0, 2.0.0]")]
    [InlineData("(,1.0.0-BETA)", "(, 1.0.0-beta)")]
    [InlineData("[1.0.0-Beta,2.0.0]", "[1.0.0-beta, 2.0.0]")]
    [InlineData("[1.0,2)", "[1.0.0, 2.0.0)")]
    [InlineData("[01.0.0,02.0.0]", "[1.0.0, 2.0.0]")]
    [InlineData("[1.0.0.5,)", "[1.0.0.5, )")]
    [InlineData("[1.0.0+abc]", "[1.0.0, 1.0.0]")]
    [InlineData("*", "(, )")]
    [InlineData("(, )", "(, )")]
    public void T02_Canonical_output_normalizes_versions_and_lowercases_release_labels(string text, string expected)
        => Assert.Equal(expected, Parse(text).ToString());

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.0.0-RC.1")]
    [InlineData("[2.10.0]")]
    [InlineData("[2.10.0, )")]
    [InlineData("(2.0.0, )")]
    [InlineData("(, 3.0.0)")]
    [InlineData("[2.0.0, 3.0.0)")]
    [InlineData("*")]
    public void T02_Canonical_output_round_trips_to_an_equal_range(string text)
    {
        var range = Parse(text);

        Assert.Equal(range, Parse(range.ToString()));
    }

    [Theory]
    [InlineData("[1.0.0-RC.1,)", "[1.0.0-rc.1,)")]
    [InlineData("(,1.0.0-BETA)", "(,1.0.0-beta)")]
    [InlineData("[1.0.0+abc,)", "1.0.0")]
    [InlineData("01.0.0", "1.0")]
    [InlineData("[1.0,2)", "[1.0.0, 2.0.0)")]
    [InlineData("*", "(, )")]
    public void Equal_ranges_print_the_same_canonical_string(string leftText, string rightText)
        => Assert.Equal(Parse(leftText).ToString(), Parse(rightText).ToString());

    [Theory]
    [InlineData("*")]
    [InlineData("[2.10.0, )")]
    [InlineData("(2.0.0, )")]
    [InlineData("(, 3.0.0)")]
    public void Canonical_output_of_stable_bounds_coincides_with_NuGet_range_output(string text)
        => Assert.Equal(Parse(text).Value.ToString(), Parse(text).ToString());

    // ---- Точные диапазоны и границы ----

    [Fact]
    public void Exact_expression_sets_both_bounds_to_the_same_version()
    {
        var exact = Parse("[2.10.0]");

        Assert.True(exact.IsExact);
        Assert.Equal(Version("2.10.0.0"), exact.ExactVersion);
    }

    [Theory]
    [InlineData("2.10.0")]
    [InlineData("1.0.0-beta")]
    public void Exact_of_a_version_is_the_bracketed_exact_expression(string versionText)
        => Assert.Equal(Parse($"[{versionText}]"), PackageVersionRange.Exact(Version(versionText)));

    [Theory]
    [InlineData("[2.10.0, 2.10.1]")]
    [InlineData("[1.0.0, 1.0.1]")]
    [InlineData("[1.0.0, )")]
    [InlineData("*")]
    public void A_range_that_admits_more_than_one_version_is_not_exact(string text)
    {
        var range = Parse(text);

        Assert.False(range.IsExact);
        Assert.Null(range.ExactVersion);
    }

    [Theory]
    [InlineData("[2.0.0,3.0.0]", true, true)]
    [InlineData("[2.0.0,3.0.0)", true, false)]
    [InlineData("(2.0.0,3.0.0]", false, true)]
    [InlineData("(2.0.0,3.0.0)", false, false)]
    [InlineData("[2.10.0]", true, true)]
    [InlineData("1.0.0", true, false)]
    public void Bracket_kind_sets_bound_inclusivity(string text, bool minInclusive, bool maxInclusive)
    {
        var range = Parse(text);

        Assert.Equal(minInclusive, range.IsMinInclusive);
        Assert.Equal(maxInclusive, range.IsMaxInclusive);
    }

    [Theory]
    [InlineData("*", false, false)]
    [InlineData("(, 3.0.0)", false, true)]
    [InlineData("[2.10.0, )", true, false)]
    [InlineData("[2.0.0, 3.0.0)", true, true)]
    public void An_unbounded_side_reports_no_bound(string text, bool hasMinimum, bool hasMaximum)
    {
        var range = Parse(text);

        Assert.Equal(hasMinimum, range.HasMinimum);
        Assert.Equal(hasMaximum, range.HasMaximum);
    }

    [Theory]
    [InlineData("(2.0.0,3.0.0]", "2.0.0", "3.0.0")]
    [InlineData("[2.10.0,)", "2.10.0", null)]
    [InlineData("(,3.0.0)", null, "3.0.0")]
    [InlineData("[1.0.0-beta,2.0.0-beta]", "1.0.0-beta", "2.0.0-beta")]
    [InlineData("1.0", "1.0.0", null)]
    public void Bounds_are_read_back_as_normalized_versions(string text, string? minimum, string? maximum)
    {
        var range = Parse(text);

        Assert.Equal(minimum, range.MinVersion?.ToString());
        Assert.Equal(maximum, range.MaxVersion?.ToString());
    }

    // ---- Отклонение недопустимого ввода ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" 1.0.0")]
    [InlineData("1.0.0 ")]
    [InlineData(" * ")]
    [InlineData("[1.0.0 ")]
    [InlineData("1.0.0\n")]
    [InlineData("v1.0.0")]
    [InlineData("[v1.0.0]")]
    [InlineData("garbage")]
    [InlineData("[1.0.0")]
    [InlineData("1.0.0.0.0")]
    [InlineData("[]")]
    [InlineData("(,)")]
    [InlineData("[,]")]
    [InlineData("(1.0.0,1.0.0)")]
    [InlineData("[1.0.0,1.0.0)")]
    [InlineData("(1.0.0,1.0.0]")]
    [InlineData("[1.0.0,1.0.0+abc)")]
    [InlineData("[2.0.0,1.0.0)")]
    [InlineData("(2.0.0,1.0.0]")]
    [InlineData("(1.0.0,1.0.0-beta)")]
    [InlineData("[1.0.0-beta.10,1.0.0-beta.2)")]
    [InlineData("1,0,0")]
    [InlineData("[1.0.0;2.0.0]")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0+")]
    [InlineData("**")]
    [InlineData("[1.*]")]
    public void Invalid_range_expressions_are_rejected_by_Parse(string? text)
        => Assert.Throws<FormatException>(() => PackageVersionRange.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" 1.0.0")]
    [InlineData("v1.0.0")]
    [InlineData("garbage")]
    [InlineData("[1.0.0")]
    [InlineData("1.0.0.0.0")]
    [InlineData("(1.0.0,1.0.0)")]
    [InlineData("[1.0.0,1.0.0)")]
    [InlineData("[2.0.0,1.0.0)")]
    public void Invalid_range_expressions_are_rejected_by_TryParse(string? text)
    {
        var parsed = PackageVersionRange.TryParse(text, out var range);

        Assert.False(parsed);
        Assert.Null(range);
    }

    [Theory]
    [InlineData("1.0.0-*")]
    [InlineData("1.*")]
    [InlineData("*-*")]
    [InlineData("1.0.*")]
    [InlineData("1.*-*")]
    [InlineData("1.0.0.*")]
    [InlineData("[*, )")]
    [InlineData("[1.0.0-*,)")]
    [InlineData("[1.*,2.0)")]
    public void Floating_ranges_besides_star_are_rejected(string text)
        => Assert.False(PackageVersionRange.TryParse(text, out _));

    [Theory]
    [InlineData("1.0.0-*")]
    [InlineData("1.*")]
    public void Floating_range_rejection_says_that_only_star_is_supported(string text)
    {
        var exception = Assert.Throws<FormatException>(() => PackageVersionRange.Parse(text));

        Assert.Contains("floating", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Empty_range_rejection_says_the_range_is_empty()
    {
        var exception = Assert.Throws<FormatException>(() => PackageVersionRange.Parse("(1.0.0,1.0.0)"));

        Assert.Contains("пустой диапазон", exception.Message, StringComparison.Ordinal);
    }

    // ---- Фабрика из границ ----

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Create_rejects_equal_bounds_unless_both_are_inclusive(bool minInclusive, bool maxInclusive)
    {
        var one = Version("1.0.0");

        Assert.Throws<ArgumentException>(
            () => PackageVersionRange.Create(one, minInclusive, one, maxInclusive));
    }

    [Fact]
    public void Create_rejects_a_minimum_above_the_maximum()
        => Assert.Throws<ArgumentException>(
            () => PackageVersionRange.Create(Version("2.0.0"), minInclusive: true, Version("1.0.0"), maxInclusive: true));

    [Fact]
    public void Create_without_bounds_is_the_shared_any_version()
        => Assert.Same(PackageVersionRange.All, PackageVersionRange.Create(null, minInclusive: true, max: null, maxInclusive: false));

    [Theory]
    [InlineData("1.0.0", true, "2.0.0", true, "[1.0.0, 2.0.0]")]
    [InlineData("1.0.0", true, "2.0.0", false, "[1.0.0, 2.0.0)")]
    [InlineData("1.0.0", false, "2.0.0", true, "(1.0.0, 2.0.0]")]
    [InlineData("1.0.0", false, null, false, "(1.0.0, )")]
    [InlineData(null, false, "2.0.0", false, "(, 2.0.0)")]
    [InlineData("1.0.0", true, "1.0.0.0", true, "[1.0.0, 1.0.0]")]
    [InlineData("1.0.0-beta", true, "1.0.0", false, "[1.0.0-beta, 1.0.0)")]
    public void Create_builds_the_same_range_as_the_bracketed_expression(
        string? minimum,
        bool minInclusive,
        string? maximum,
        bool maxInclusive,
        string expectedText)
    {
        var created = PackageVersionRange.Create(
            minimum is null ? null : Version(minimum),
            minInclusive,
            maximum is null ? null : Version(maximum),
            maxInclusive);

        Assert.Equal(Parse(expectedText), created);
    }

    [Fact]
    public void Exact_and_AtLeast_reject_a_null_version()
    {
        Assert.Throws<ArgumentNullException>(() => PackageVersionRange.Exact(null!));
        Assert.Throws<ArgumentNullException>(() => PackageVersionRange.AtLeast(null!));
    }

    // ---- Равенство ----

    [Theory]
    [InlineData("1.0.0", "[1.0.0, )")]
    [InlineData("1.0", "[1.0.0,)")]
    [InlineData("[2.10.0]", "[2.10.0.0, 2.10.0]")]
    [InlineData("(, )", "*")]
    [InlineData("[1.0.0-Beta,)", "[1.0.0-beta,)")]
    [InlineData("[1.0.0+abc,)", "[1.0.0,)")]
    public void Equal_ranges_are_equal_by_bounds_not_by_text(string leftText, string rightText)
    {
        var left = Parse(leftText);
        var right = Parse(rightText);

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
        Assert.True(left == right);
        Assert.False(left != right);
    }

    [Theory]
    [InlineData("[1.0.0,)", "[1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,)", "(1.0.0, )")]
    [InlineData("[1.0.0]", "[1.0.0.1]")]
    [InlineData("*", "[1.0.0, )")]
    [InlineData("[1.0.0-beta,)", "[1.0.0, )")]
    public void Ranges_with_different_bounds_are_not_equal(string leftText, string rightText)
        => Assert.NotEqual(Parse(leftText), Parse(rightText));

    // ---- Пересечение ----

    [Theory]
    [InlineData("[1.0.0,2.0.0)", "(1.0.0,3.0.0]", "(1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,2.0.0)", "[1.0.0.0,2.0.0)", "[1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,2.0.0]", "[2.0.0,3.0.0)", "[2.0.0, 2.0.0]")]
    [InlineData("[1.0.0,2.0.0)", "[2.0.0,3.0.0)", null)]
    [InlineData("[1.0.0]", "(1.0.0,)", null)]
    [InlineData("[1.0.0]", "[1.0.0]", "[1.0.0, 1.0.0]")]
    [InlineData("[1.0.0]", "[1.0.1]", null)]
    [InlineData("[2.10.0]", "[2.10.0.0]", "[2.10.0, 2.10.0]")]
    [InlineData("[1.0.0-beta,2.0.0)", "[1.0.0-rc,)", "[1.0.0-rc, 2.0.0)")]
    [InlineData("[1.0.0-beta,1.0.0)", "[1.0.0-beta.2,)", "[1.0.0-beta.2, 1.0.0)")]
    [InlineData("[1.0.0,)", "(,2.0.0)", "[1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,)", "(1.0.0,)", "(1.0.0, )")]
    [InlineData("(, )", "[1.0.0]", "[1.0.0, 1.0.0]")]
    [InlineData("*", "*", "(, )")]
    [InlineData("*", "(,1.0.0)", "(, 1.0.0)")]
    [InlineData("(,1.0.0)", "(2.0.0,)", null)]
    [InlineData("[1.0.0-Beta,)", "[1.0.0-beta,)", "[1.0.0-beta, )")]
    public void IntersectWith_returns_the_greatest_common_range_as_NuGet_CommonSubSet(
        string leftText,
        string rightText,
        string? expectedText)
    {
        var left = Parse(leftText);
        var right = Parse(rightText);
        var intersection = left.IntersectWith(right);

        AssertSameRange(expectedText is null ? null : Parse(expectedText), intersection);
        AssertSameAsNuGet(intersection, VersionRange.CommonSubSet([left.Value, right.Value]));
    }

    [Theory]
    [InlineData("[1.0.0,3.0.0)", "(1.5.0,)", "2.0.0", true)]
    [InlineData("[1.0.0,3.0.0)", "(1.5.0,)", "1.5.0", false)]
    [InlineData("[1.0.0,3.0.0)", "(1.5.0,)", "3.0.0", false)]
    [InlineData("[1.0.0,2.0.0]", "[2.0.0,3.0.0)", "2.0.0", true)]
    [InlineData("[1.0.0,2.0.0]", "[2.0.0,3.0.0)", "1.9.9", false)]
    [InlineData("[1.0.0,)", "(1.0.0,)", "1.0.0", false)]
    [InlineData("[1.0.0,)", "(1.0.0,)", "1.0.1", true)]
    public void IntersectWith_admits_only_versions_that_satisfy_both_ranges(
        string leftText,
        string rightText,
        string versionText,
        bool expected)
    {
        var intersection = Parse(leftText).IntersectWith(Parse(rightText));

        Assert.NotNull(intersection);
        Assert.Equal(expected, intersection!.Satisfies(Version(versionText)));
    }

    [Theory]
    [InlineData("[1.0.0,)", "(1.0.0,)", "(1.0.0, )")]
    [InlineData("[1.0.0,2.0.0]", "[1.0.0,2.0.0)", "[1.0.0, 2.0.0)")]
    [InlineData("(1.0.0,2.0.0)", "[1.0.0,2.0.0]", "(1.0.0, 2.0.0)")]
    [InlineData("(1.0.0,2.0.0]", "[1.0.0,2.0.0)", "(1.0.0, 2.0.0)")]
    [InlineData("[1.0.0,2.0.0]", "[1.0.0,2.0.0]", "[1.0.0, 2.0.0]")]
    [InlineData("[1.0.0,2.0.0)", "(1.0.0,2.0.0)", "(1.0.0, 2.0.0)")]
    public void IntersectWith_bound_is_inclusive_only_when_both_bounds_are(string leftText, string rightText, string expectedText)
        => Assert.Equal(expectedText, Parse(leftText).IntersectWith(Parse(rightText))!.ToString());

    [Theory]
    [InlineData("[1.0.0,)", "(,2.0.0)", "[1.0.0, 2.0.0)")]
    [InlineData("*", "(,1.0.0)", "(, 1.0.0)")]
    [InlineData("*", "[1.0.0,)", "[1.0.0, )")]
    [InlineData("(, )", "[1.0.0]", "[1.0.0, 1.0.0]")]
    [InlineData("*", "*", "(, )")]
    public void IntersectWith_takes_the_bound_of_the_side_that_has_one(string leftText, string rightText, string expectedText)
        => Assert.Equal(expectedText, Parse(leftText).IntersectWith(Parse(rightText))!.ToString());

    [Theory]
    [InlineData("[1.0.0]")]
    [InlineData("[1.0.0,)")]
    [InlineData("*")]
    [InlineData("(,3.0.0)")]
    public void IntersectWith_any_version_leaves_the_other_range_unchanged(string text)
    {
        var range = Parse(text);

        Assert.Equal(range, range.IntersectWith(PackageVersionRange.All));
        Assert.Equal(range, PackageVersionRange.All.IntersectWith(range));
    }

    [Fact]
    public void IntersectWith_any_version_is_any_version()
        => Assert.Same(PackageVersionRange.All, PackageVersionRange.All.IntersectWith(PackageVersionRange.All));

    [Fact]
    public void IntersectWith_is_commutative_over_a_grid()
    {
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.Bounds);

        foreach (var left in ranges)
        {
            foreach (var right in ranges)
            {
                Assert.Equal(left.IntersectWith(right), right.IntersectWith(left));
            }
        }
    }

    // Множество-оракул: пересечение удовлетворяет ровно тем версиям, которые удовлетворяют обоим диапазонам.
    [Fact]
    public void IntersectWith_satisfies_exactly_the_versions_common_to_both_ranges_over_a_grid()
    {
        var versions = RangeGrid.SampleVersions();
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.Bounds);

        foreach (var left in ranges)
        {
            foreach (var right in ranges)
            {
                var intersection = left.IntersectWith(right);
                var expected = versions.Where(v => left.Satisfies(v) && right.Satisfies(v)).ToArray();
                var actual = intersection is null ? Array.Empty<PackageVersion>() : versions.Where(intersection.Satisfies).ToArray();

                Assert.True(
                    expected.SequenceEqual(actual),
                    $"[{left}] ∩ [{right}] = {(intersection is null ? "∅" : intersection.ToString())}: " +
                    $"ожидалось {{{RangeGrid.Text(expected)}}}, получено {{{RangeGrid.Text(actual)}}}");
            }
        }
    }

    [Fact]
    public void IntersectWith_agrees_with_NuGet_CommonSubSet_over_a_grid()
    {
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.Bounds);

        foreach (var left in ranges)
        {
            foreach (var right in ranges)
            {
                AssertSameAsNuGet(left.IntersectWith(right), VersionRange.CommonSubSet([left.Value, right.Value]));
            }
        }
    }

    [Fact]
    public void IntersectWith_an_exact_range_is_either_that_exact_range_or_empty()
    {
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.Bounds);

        foreach (var versionText in RangeGrid.SampleVersionTexts)
        {
            var version = Version(versionText);
            var exact = PackageVersionRange.Exact(version);

            foreach (var range in ranges)
            {
                var intersection = exact.IntersectWith(range);

                if (range.Satisfies(version))
                {
                    Assert.Equal(exact, intersection);
                }
                else
                {
                    Assert.Null(intersection);
                }
            }
        }
    }

    [Fact]
    public void IntersectAll_folds_many_ranges()
        => Assert.Equal(
            Parse("[2.5.0, 3.0.0]"),
            PackageVersionRange.IntersectAll(
            [
                Parse("[1.0.0,5.0.0)"),
                Parse("(2.0.0,4.0.0)"),
                Parse("[2.5.0,3.0.0]"),
                PackageVersionRange.All,
            ]));

    [Fact]
    public void IntersectAll_of_no_ranges_is_any_version()
        => Assert.Same(PackageVersionRange.All, PackageVersionRange.IntersectAll([]));

    [Fact]
    public void IntersectAll_of_a_single_range_is_that_range()
        => Assert.Equal(Parse("[1.0.0,)"), PackageVersionRange.IntersectAll([Parse("[1.0.0,)")]));

    [Fact]
    public void IntersectAll_stops_at_an_empty_intersection()
        => Assert.Null(
            PackageVersionRange.IntersectAll([Parse("[1.0.0,)"), PackageVersionRange.All, Parse("(,1.0.0)")]));

    [Fact]
    public void IntersectAll_of_two_ranges_is_their_pairwise_intersection_over_a_grid()
    {
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.Bounds);

        foreach (var left in ranges)
        {
            foreach (var right in ranges)
            {
                Assert.Equal(left.IntersectWith(right), PackageVersionRange.IntersectAll([left, right]));
            }
        }
    }

    [Fact]
    public void IntersectAll_is_associative_over_a_grid()
    {
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.SmallBounds);

        foreach (var first in ranges)
        {
            foreach (var second in ranges)
            {
                foreach (var third in ranges)
                {
                    var leftFold = first.IntersectWith(second)?.IntersectWith(third);
                    var secondThird = second.IntersectWith(third);
                    var rightFold = secondThird is null ? null : first.IntersectWith(secondThird);

                    Assert.Equal(leftFold, PackageVersionRange.IntersectAll([first, second, third]));
                    Assert.Equal(leftFold, rightFold);
                }
            }
        }
    }

    [Fact]
    public void IntersectAll_agrees_with_NuGet_CommonSubSet_over_triples_from_a_grid()
    {
        var ranges = RangeGrid.NonEmptyRanges(RangeGrid.SmallBounds);

        foreach (var first in ranges)
        {
            foreach (var second in ranges)
            {
                foreach (var third in ranges)
                {
                    AssertSameAsNuGet(
                        PackageVersionRange.IntersectAll([first, second, third]),
                        VersionRange.CommonSubSet([first.Value, second.Value, third.Value]));
                }
            }
        }
    }

    // Пересечение — пересечение множеств допустимых версий: если prerelease запрашивал только один диапазон,
    // в пересечении prerelease-границ уже нет.
    [Fact]
    public void Intersection_drops_a_prerelease_request_made_by_one_side_only()
    {
        var intersection = Parse("[1.0.0-beta,)").IntersectWith(Parse("[1.0.0,)"));

        Assert.NotNull(intersection);
        Assert.Equal("[1.0.0, )", intersection!.ToString());
    }

    // Пересечение без prerelease-границ — по-разному для зависимости и для root: зависимость с таким диапазоном
    // prerelease не рассматривает (правило NuGet), root-диапазону достаточно разрешающей политики.
    [Fact]
    public void Intersection_without_prerelease_bounds_admits_prerelease_only_as_a_root_range()
    {
        var intersection = Parse("[1.0.0-beta,)").IntersectWith(Parse("[1.0.0,)"));

        Assert.NotNull(intersection);
        Assert.False(intersection!.SatisfiesAsDependency(Version("1.5.0-beta"), PrereleasePolicy.Allowed));
        Assert.True(intersection.SatisfiesAsRoot(Version("1.5.0-beta"), PrereleasePolicy.Allowed));
        Assert.False(intersection.SatisfiesAsRoot(Version("1.5.0-beta"), PrereleasePolicy.Disallowed));
    }

    [Fact]
    public void Intersection_rejects_null_arguments()
    {
        var range = Parse("[1.0.0,)");

        Assert.Throws<ArgumentNullException>(() => range.Satisfies(null!));
        Assert.Throws<ArgumentNullException>(() => range.SatisfiesAsRoot(null!, PrereleasePolicy.Allowed));
        Assert.Throws<ArgumentNullException>(() => range.SatisfiesAsDependency(null!, PrereleasePolicy.Allowed));
        Assert.Throws<ArgumentNullException>(() => range.IntersectWith(null!));
        Assert.Throws<ArgumentNullException>(() => PackageVersionRange.IntersectAll(null!));
        Assert.Throws<ArgumentNullException>(() => PackageVersionRange.IntersectAll([null!]));
    }

    // ---- T16: prerelease в проверке принадлежности и политика prerelease ----
    //
    // Две роли диапазона — два правила (решение при выполнении задачи 1, по букве ТЗ §4.2, §7, §10.2 п.2):
    //  • root-диапазон (секции packages/constraints): диапазон, TFM и политика — независимые фильтры; при
    //    allowPrerelease: true prerelease допускается любым диапазоном, включая «*». В CPM центральная версия root
    //    точная, и restore принимает prerelease на этом месте.
    //  • диапазон зависимости (от выбранной версии родителя): как решает NuGet — prerelease рассматривается только
    //    при prerelease-границе диапазона; «[1.0.0,)» + только 1.5.0-beta даёт в restore NU1103.

    [Theory]
    [InlineData("[1.0.0,2.0.0)", "1.5.0-beta")]
    [InlineData("[1.0.0-beta,2.0.0)", "1.0.0-rc")]
    [InlineData("*", "1.0.0-beta")]
    [InlineData("(,3.0.0)", "3.0.0-beta")]
    [InlineData("[5.0.0-beta]", "5.0.0-beta")]
    public void T16_Satisfies_follows_NuGet_and_does_not_exclude_prerelease(string rangeText, string versionText)
        => Assert.True(Parse(rangeText).Satisfies(Version(versionText)));

    // Исключение prerelease — политика, а не свойство Satisfies.
    [Theory]
    [InlineData("[1.0.0-beta,2.0.0)", "1.0.0-rc")]
    [InlineData("[1.0.0-beta,)", "1.5.0-beta")]
    [InlineData("[5.0.0-beta]", "5.0.0-beta")]
    [InlineData("[1.0.0,2.0.0-beta)", "1.5.0-beta")]
    [InlineData("*", "1.0.0-beta")]
    [InlineData("[1.0.0,2.0.0)", "1.5.0-beta")]
    [InlineData("(,3.0.0)", "3.0.0-beta")]
    public void T16_Disallowed_policy_never_admits_a_prerelease_version_for_a_root(string rangeText, string versionText)
        => Assert.False(Parse(rangeText).SatisfiesAsRoot(Version(versionText), PrereleasePolicy.Disallowed));

    [Theory]
    [InlineData("[1.0.0-beta,2.0.0)", "1.0.0-rc")]
    [InlineData("[1.0.0-beta,)", "1.5.0-beta")]
    [InlineData("[5.0.0-beta]", "5.0.0-beta")]
    [InlineData("[1.0.0,2.0.0-beta)", "1.5.0-beta")]
    [InlineData("*", "1.0.0-beta")]
    [InlineData("[1.0.0,2.0.0)", "1.5.0-beta")]
    [InlineData("(,3.0.0)", "3.0.0-beta")]
    public void T16_Disallowed_policy_never_admits_a_prerelease_version_for_a_dependency(string rangeText, string versionText)
        => Assert.False(Parse(rangeText).SatisfiesAsDependency(Version(versionText), PrereleasePolicy.Disallowed));

    [Theory]
    [InlineData("[2.10.0,)", "2.10.0")]
    [InlineData("(,3.0.0)", "2.9.0")]
    [InlineData("[1.0.0-beta,2.0.0)", "1.5.0")]
    [InlineData("*", "1.0.0")]
    public void T16_Disallowed_policy_keeps_stable_versions(string rangeText, string versionText)
    {
        Assert.True(Parse(rangeText).SatisfiesAsRoot(Version(versionText), PrereleasePolicy.Disallowed));
        Assert.True(Parse(rangeText).SatisfiesAsDependency(Version(versionText), PrereleasePolicy.Disallowed));
    }

    // Root: при allowPrerelease: true действует только политика — prerelease допускается и диапазоном без
    // prerelease-границ («*» — «любая версия, допустимая остальными правилами», ТЗ §4.2).
    [Theory]
    [InlineData("[1.0.0-beta,2.0.0)", "1.0.0-rc", true)]
    [InlineData("[1.0.0-beta,)", "1.5.0-beta", true)]
    [InlineData("[5.0.0-beta]", "5.0.0-beta", true)]
    [InlineData("[1.0.0,2.0.0-beta)", "1.5.0-beta", true)]
    [InlineData("(,1.0.0-beta)", "1.0.0-alpha", true)]
    [InlineData("[1.0.0,2.0.0)", "1.5.0-beta", true)]
    [InlineData("*", "1.0.0-beta", true)]
    [InlineData("[1.0.0,)", "2.0.0-beta", true)]
    [InlineData("(,3.0.0)", "3.0.0-beta", true)]
    [InlineData("[1.0.0]", "1.0.0-beta", false)]
    [InlineData("[2.0.0,)", "1.5.0-beta", false)]
    public void T16_Allowed_policy_admits_prerelease_for_a_root_range_without_requiring_prerelease_bounds(
        string rangeText,
        string versionText,
        bool expected)
        => Assert.Equal(expected, Parse(rangeText).SatisfiesAsRoot(Version(versionText), PrereleasePolicy.Allowed));

    // Зависимость: как NuGet — prerelease рассматривается, только если диапазон сам запрашивает prerelease.
    [Theory]
    [InlineData("[1.0.0-beta,2.0.0)", "1.0.0-rc", true)]
    [InlineData("[1.0.0-beta,)", "1.5.0-beta", true)]
    [InlineData("[5.0.0-beta]", "5.0.0-beta", true)]
    [InlineData("[1.0.0,2.0.0-beta)", "1.5.0-beta", true)]
    [InlineData("(,1.0.0-beta)", "1.0.0-alpha", true)]
    [InlineData("[1.0.0,2.0.0)", "1.5.0-beta", false)]
    [InlineData("*", "1.0.0-beta", false)]
    [InlineData("[1.0.0,)", "2.0.0-beta", false)]
    [InlineData("(,3.0.0)", "3.0.0-beta", false)]
    [InlineData("[1.0.0]", "1.0.0-beta", false)]
    public void T16_Allowed_policy_admits_prerelease_for_a_dependency_only_when_its_range_requests_it(
        string rangeText,
        string versionText,
        bool expected)
        => Assert.Equal(expected, Parse(rangeText).SatisfiesAsDependency(Version(versionText), PrereleasePolicy.Allowed));

    [Theory]
    [InlineData("[2.10.0,)", "2.10.0")]
    [InlineData("(,3.0.0)", "2.9.0")]
    [InlineData("[1.0.0-beta,2.0.0)", "1.5.0")]
    [InlineData("*", "1.0.0")]
    public void T16_Allowed_policy_keeps_stable_versions(string rangeText, string versionText)
    {
        Assert.True(Parse(rangeText).SatisfiesAsRoot(Version(versionText), PrereleasePolicy.Allowed));
        Assert.True(Parse(rangeText).SatisfiesAsDependency(Version(versionText), PrereleasePolicy.Allowed));
    }

    [Theory]
    [InlineData("[1.0.0-beta,)", "1.0.0-alpha")]
    [InlineData("[5.0.0-beta]", "5.0.0-beta.2")]
    [InlineData("[1.0.0,2.0.0-beta)", "2.0.0-beta")]
    [InlineData("[1.0.0]", "1.0.0-beta")]
    public void T16_Allowed_policy_does_not_admit_versions_outside_the_range(string rangeText, string versionText)
    {
        Assert.False(Parse(rangeText).SatisfiesAsRoot(Version(versionText), PrereleasePolicy.Allowed));
        Assert.False(Parse(rangeText).SatisfiesAsDependency(Version(versionText), PrereleasePolicy.Allowed));
    }

    [Theory]
    [InlineData("*", false)]
    [InlineData("(, )", false)]
    [InlineData("[1.0.0,)", false)]
    [InlineData("(,1.0.0)", false)]
    [InlineData("[1.0.0,2.0.0)", false)]
    [InlineData("[1.0.0+abc,)", false)]
    [InlineData("[1.0.0]", false)]
    [InlineData("[1.0.0-beta,)", true)]
    [InlineData("(,1.0.0-beta)", true)]
    [InlineData("[1.0.0-beta,2.0.0)", true)]
    [InlineData("[1.0.0,2.0.0-beta)", true)]
    [InlineData("[1.0.0-beta,1.0.0-rc]", true)]
    [InlineData("[1.0.0-b,)", true)]
    [InlineData("(1.0.0-beta,)", true)]
    [InlineData("1.0.0-beta", true)]
    public void HasPrereleaseBounds_is_set_by_a_prerelease_bound(string text, bool expected)
        => Assert.Equal(expected, Parse(text).HasPrereleaseBounds);

    [Theory]
    [InlineData(PrereleasePolicy.Disallowed, "1.0.0", true)]
    [InlineData(PrereleasePolicy.Disallowed, "1.0.0-beta", false)]
    [InlineData(PrereleasePolicy.Allowed, "1.0.0", true)]
    [InlineData(PrereleasePolicy.Allowed, "1.0.0-beta", true)]
    public void Policy_extension_allows_a_version_by_itself_according_to_the_policy(
        PrereleasePolicy policy,
        string versionText,
        bool expected)
        => Assert.Equal(expected, policy.Allows(Version(versionText)));

    [Theory]
    [InlineData(PrereleasePolicy.Disallowed, false)]
    [InlineData(PrereleasePolicy.Allowed, true)]
    public void AllowPrerelease_flag_follows_the_policy(PrereleasePolicy policy, bool expected)
        => Assert.Equal(expected, policy.AllowPrerelease());

    [Fact]
    public void Prerelease_policy_defaults_to_disallowed()
        => Assert.Equal(PrereleasePolicy.Disallowed, default(PrereleasePolicy));

    [Fact]
    public void Optimization_strategy_defaults_to_minimal()
        => Assert.Equal(OptimizationStrategy.Minimal, default(OptimizationStrategy));

    // ---- Стабильные версии внутри диапазона ----

    // Диапазон без стабильных версий целиком состоит из prerelease: при запрещающей политике в нём не из чего выбирать.
    [Theory]
    [InlineData("*", true)]
    [InlineData("[1.0.0,)", true)]
    [InlineData("(,3.0.0)", true)]
    [InlineData("[1.0.0,2.0.0)", true)]
    [InlineData("[1.0.0]", true)]
    [InlineData("[1.0.0-beta,)", true)]
    [InlineData("5.0.0-beta", true)]
    [InlineData("[2.0.0-beta,3.0.0)", true)]
    [InlineData("[1.0.0,2.0.0-beta)", true)]
    [InlineData("[1.0.0,2.0.0-beta]", true)]
    [InlineData("(1.0.0-beta,)", true)]
    [InlineData("[5.0.0-beta,5.0.0]", true)]
    [InlineData("(,1.0.0-beta)", true)]
    [InlineData("(,0.0.0]", true)]
    [InlineData("[5.0.0-beta]", false)]
    [InlineData("[5.0.0-beta,5.0.0)", false)]
    [InlineData("[5.0.0-beta,5.0.0-rc)", false)]
    [InlineData("[5.0.0-beta,5.0.0-beta.1)", false)]
    [InlineData("[5.0.0-beta,5.0.0-rc]", false)]
    [InlineData("[1.0.0-beta,1.0.0)", false)]
    [InlineData("[1.0.0-beta,1.0.0-rc]", false)]
    [InlineData("[1.0.0-beta.1,1.0.0-beta.2)", false)]
    [InlineData("[1.0.0-beta.2,1.0.0-rc)", false)]
    [InlineData("[1.0.0.1-beta,1.0.0.1)", false)]
    [InlineData("(1.0.0,1.0.0.1)", false)]
    [InlineData("(1.0.0.1,1.0.0.2)", false)]
    [InlineData("(,0.0.0)", false)]
    [InlineData("(,0.0.0-beta)", false)]
    [InlineData("(2147483647.2147483647.2147483647,)", true)]
    [InlineData("[2147483647.2147483647.2147483647.2147483647,)", true)]
    [InlineData("(2147483647.2147483647.2147483647.2147483647,)", false)]
    [InlineData("(2147483647.2147483647.2147483647.2147483647-beta,)", true)]
    public void AdmitsAnyStableVersion_is_false_only_for_ranges_of_prerelease_versions_only(string text, bool expected)
        => Assert.Equal(expected, Parse(text).AdmitsAnyStableVersion);

    // Оракул — перечисление: для диапазонов сетки существование стабильной версии проверяется по конечному набору
    // стабильных «проб», покрывающему каждый промежуток между границами сетки (включая 4-й компонент).
    [Fact]
    public void AdmitsAnyStableVersion_agrees_with_enumerated_stable_versions_over_a_grid()
    {
        PackageVersion[] probes =
        [
            .. new[] { "0.0.0", "0.0.0.1", "0.5.0", "0.5.0.1", "0.5.1", "0.9.9", "1.0.0", "1.0.0.1", "1.0.1", "1.5.0",
                "2.0.0", "2.0.0.1", "2.0.1", "2.5.0", "3.0.0", "3.0.0.1", "3.0.1", "4.0.0" }.Select(Version),
        ];

        Assert.All(probes, static probe => Assert.False(probe.IsPrerelease));

        foreach (var range in RangeGrid.NonEmptyRanges(RangeGrid.Bounds))
        {
            Assert.Equal(
                probes.Any(range.Satisfies),
                range.AdmitsAnyStableVersion);
        }
    }

    // ---- Устойчивость к произвольному вводу ----

    [Fact]
    public void TryParse_never_throws_and_agrees_with_Parse_for_arbitrary_input()
    {
        var random = new Random(20261221);
        string[] tokens = ["[", "]", "(", ")", ",", " ", "1", "0", ".", "-", "+", "*", "beta", "v", "1.0.0", "2.0.0"];

        for (var i = 0; i < 20000; i++)
        {
            var text = RandomText(random, tokens, random.Next(0, 6));
            var parsed = PackageVersionRange.TryParse(text, out var range);
            FormatException? rejectedByParse = null;
            PackageVersionRange? parsedByParse = null;

            try
            {
                parsedByParse = PackageVersionRange.Parse(text);
            }
            catch (FormatException exception)
            {
                rejectedByParse = exception;
            }

            Assert.True(parsed != (rejectedByParse is not null), $"TryParse и Parse разошлись на «{text}».");
            Assert.Equal(parsedByParse, parsed ? range : null);
        }
    }

    [Fact]
    public void Canonical_output_round_trips_for_arbitrary_accepted_input()
    {
        var random = new Random(20261221);
        string[] tokens = ["[", "]", "(", ")", ",", " ", "1", "0", ".", "-", "+", "*", "beta", "v", "1.0.0", "2.0.0"];

        for (var i = 0; i < 20000; i++)
        {
            var text = RandomText(random, tokens, random.Next(0, 6));

            if (!PackageVersionRange.TryParse(text, out var range))
            {
                continue;
            }

            Assert.Equal(range, Parse(range.ToString()));
        }
    }

    private static string RandomText(Random random, string[] tokens, int length)
        => string.Concat(Enumerable.Range(0, length).Select(_ => tokens[random.Next(tokens.Length)]));

    private static void AssertSameRange(PackageVersionRange? expected, PackageVersionRange? actual)
    {
        if (expected is null)
        {
            Assert.Null(actual);
            return;
        }

        Assert.Equal(expected, actual);
    }

    private static void AssertSameAsNuGet(PackageVersionRange? intersection, VersionRange nuGet)
    {
        if (intersection is null)
        {
            Assert.Equal(VersionRange.None, nuGet);
            return;
        }

        Assert.NotEqual(VersionRange.None, nuGet);
        Assert.Equal(intersection.HasMinimum, nuGet.HasLowerBound);
        Assert.Equal(intersection.HasMaximum, nuGet.HasUpperBound);
        Assert.Equal(intersection.MinVersion?.Value, nuGet.HasLowerBound ? nuGet.MinVersion : null);
        Assert.Equal(intersection.MaxVersion?.Value, nuGet.HasUpperBound ? nuGet.MaxVersion : null);
        Assert.Equal(intersection.IsMinInclusive, nuGet.IsMinInclusive);
        Assert.Equal(intersection.IsMaxInclusive, nuGet.IsMaxInclusive);
    }
}
