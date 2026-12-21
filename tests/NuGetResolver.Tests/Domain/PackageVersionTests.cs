using NuGet.Versioning;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Версии пакетов по ТЗ §4.2: сравнение по правилам NuGet (T02), нормализация, канонический вывод
/// и отклонение недопустимого ввода.
/// </summary>
public sealed class PackageVersionTests
{
    private static readonly string[] SampleVersions =
    [
        "0.0.0", "1.0.0-alpha", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.10", "1.0.0-rc", "1.0.0-rc.1", "1.0.0",
        "1.0.1", "1.0.10", "1.9.0", "1.10.0", "2.9.0", "2.10.0-beta", "2.10.0", "2.10.0.0", "2.10.0.1", "2.10.1", "3.0.0-beta",
    ];

    private static PackageVersion Parse(string text) => PackageVersion.Parse(text);

    // ---- Сравнение по правилам NuGet ----

    // Строковое сравнение считало бы «2.10.0» < «2.9.0» и «1.0.10» < «1.0.9»; NuGet сравнивает числа.
    [Theory]
    [InlineData("2.10.0", "2.9.0")]
    [InlineData("1.10.0", "1.9.0")]
    [InlineData("1.0.10", "1.0.9")]
    [InlineData("10.0.0", "9.0.0")]
    [InlineData("1.0.0.1", "1.0.0")]
    public void T02_Versions_compare_numerically_not_as_strings(string greaterText, string lesserText)
    {
        var greater = Parse(greaterText);
        var lesser = Parse(lesserText);

        Assert.True(greater > lesser);
        Assert.True(lesser < greater);
        Assert.Equal(1, Math.Sign(greater.CompareTo(lesser)));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0-beta")]
    [InlineData("1.0.1", "1.0.0")]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2")]
    [InlineData("1.0.0-beta.1", "1.0.0-beta")]
    [InlineData("1.0.0-rc", "1.0.0-beta")]
    [InlineData("1.0.0-rc.1", "1.0.0-rc")]
    [InlineData("2.10.0", "2.10.0-beta")]
    public void Prerelease_and_stable_versions_follow_SemVer_order(string greaterText, string lesserText)
    {
        var greater = Parse(greaterText);
        var lesser = Parse(lesserText);

        Assert.True(greater > lesser);
        Assert.Equal(1, Math.Sign(greater.CompareTo(lesser)));
        Assert.Equal(-1, Math.Sign(lesser.CompareTo(greater)));
    }

    [Fact]
    public void T02_Stable_release_sits_between_its_prerelease_and_the_next_patch()
    {
        var beta = Parse("1.0.0-beta");
        var stable = Parse("1.0.0");
        var patch = Parse("1.0.1");

        Assert.True(beta < stable);
        Assert.True(stable < patch);
    }

    [Theory]
    [InlineData("1.0.0+abc", "1.0.0")]
    [InlineData("1.0.0+abc", "1.0.0+def")]
    [InlineData("1.0.0.0+abc", "1.0.0")]
    [InlineData("1.0.0-beta+build.1", "1.0.0-beta")]
    public void Build_metadata_does_not_affect_equality_or_comparison(string leftText, string rightText)
    {
        var left = Parse(leftText);
        var right = Parse(rightText);

        Assert.Equal(left, right);
        Assert.Equal(0, left.CompareTo(right));
    }

    [Fact]
    public void Build_metadata_does_not_change_ordering()
        => Assert.True(Parse("1.0.1+aaa") > Parse("1.0.0+zzz"));

    [Fact]
    public void Different_release_labels_make_different_versions()
        => Assert.NotEqual(Parse("1.0.0-beta"), Parse("1.0.0-beta.1"));

    [Fact]
    public void A_larger_stable_version_is_greater_than_a_lesser_prerelease()
        => Assert.True(Parse("1.0.1-beta") > Parse("1.0.0"));

    // ---- Нормализация и равенство ----

    [Theory]
    [InlineData("1.0", "1.0.0")]
    [InlineData("01.0.0", "1.0.0")]
    [InlineData("2.10.0", "2.10.0.0")]
    [InlineData("1.0.0", "1.0.0+abc")]
    [InlineData("1.0.0-Beta", "1.0.0-beta")]
    [InlineData("1.0.0.0-beta", "1.0.0-beta")]
    public void T02_Normalized_spellings_are_the_same_version(string leftText, string rightText)
    {
        var left = Parse(leftText);
        var right = Parse(rightText);

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
        Assert.True(left == right);
        Assert.False(left != right);
    }

    // ---- Канонический вывод ----

    [Theory]
    [InlineData("1", "1.0.0")]
    [InlineData("1.0", "1.0.0")]
    [InlineData("1.0.0.0", "1.0.0")]
    [InlineData("01.0.0", "1.0.0")]
    [InlineData("1.0.0+abc", "1.0.0")]
    [InlineData("1.0.0-beta+build.1", "1.0.0-beta")]
    [InlineData("1.0.0.5", "1.0.0.5")]
    [InlineData("1.0.0-Beta.1", "1.0.0-beta.1")]
    [InlineData("1.0.0-Beta.1-RC", "1.0.0-beta.1-rc")]
    [InlineData("1.0.0.0-beta", "1.0.0-beta")]
    public void Canonical_output_is_the_normalized_version_with_lowercase_labels(string text, string expected)
    {
        var version = Parse(text);

        Assert.Equal(expected, version.ToString());
        Assert.Equal(expected, version.ToNormalizedString());
    }

    [Fact]
    public void ToFullString_keeps_build_metadata_and_label_case()
        => Assert.Equal("1.0.0-Beta+build.1", Parse("1.0.0-Beta+build.1").ToFullString());

    [Fact]
    public void ToFullString_of_a_canonical_version_equals_its_canonical_string()
        => Assert.Equal(Parse("1.2.3-beta").ToNormalizedString(), Parse("1.2.3-beta").ToFullString());

    [Fact]
    public void Equal_versions_print_the_same_canonical_string_regardless_of_label_case()
        => Assert.Equal(Parse("1.0.0-Beta.1").ToString(), Parse("1.0.0-beta.1").ToString());

    [Theory]
    [InlineData("1")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0+abc")]
    [InlineData("1.0.0-Beta.1+build")]
    [InlineData("1.0.0.5")]
    public void Canonical_output_round_trips_to_an_equal_version(string text)
    {
        var version = Parse(text);

        Assert.Equal(version, Parse(version.ToString()));
    }

    // ---- Prerelease ----

    [Theory]
    [InlineData("1.0.0", false)]
    [InlineData("1.0.0+abc", false)]
    [InlineData("1.0.0.0", false)]
    [InlineData("1.0.0-beta", true)]
    [InlineData("1.0.0-0", true)]
    [InlineData("1.0.0.0-beta", true)]
    [InlineData("1.0.0-beta+build", true)]
    public void IsPrerelease_is_set_by_release_labels(string text, bool expected)
        => Assert.Equal(expected, Parse(text).IsPrerelease);

    // ---- Порядок ----

    [Fact]
    public void Sorting_orders_versions_ascending_by_NuGet_rules()
    {
        var sorted = SampleVersions
            .Reverse()
            .Select(Parse)
            .OrderBy(static v => v, Comparer<PackageVersion>.Default)
            .Select(static v => v.ToString())
            .ToArray();

        Assert.Equal(
            ["0.0.0", "1.0.0-alpha", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.10", "1.0.0-rc", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.0.10", "1.9.0", "1.10.0", "2.9.0", "2.10.0-beta", "2.10.0", "2.10.0", "2.10.0.1", "2.10.1", "3.0.0-beta"],
            sorted);
    }

    [Fact]
    public void Comparison_is_a_consistent_total_order()
    {
        var versions = SampleVersions.Select(Parse).ToArray();

        foreach (var left in versions)
        {
            foreach (var right in versions)
            {
                var comparison = left.CompareTo(right);

                Assert.Equal(-Math.Sign(comparison), Math.Sign(right.CompareTo(left)));
                Assert.Equal(comparison == 0, left == right);
                Assert.Equal(comparison > 0, left > right);
                Assert.Equal(comparison < 0, left < right);
                Assert.Equal(comparison >= 0, left >= right);
                Assert.Equal(comparison <= 0, left <= right);
            }
        }
    }

    [Fact]
    public void Null_sorts_below_any_version()
    {
        var version = Parse("1.0.0");

        Assert.True(version > null);
        Assert.True(version != null);
        Assert.False(version == null);
        Assert.True(version.CompareTo(null) > 0);
    }

    // ---- Отклонение мусора ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" 1.0.0")]
    [InlineData("1.0.0 ")]
    [InlineData("\t1.0.0")]
    [InlineData("1.0.0\n")]
    [InlineData("garbage")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0.0.0")]
    [InlineData("1.0.0.0.0-beta")]
    [InlineData("1.0.0-beta.01")]
    [InlineData("1.0.0-b.01")]
    [InlineData("999999999999999999999.0.0")]
    [InlineData("[1.0.0]")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0+")]
    [InlineData("1.0.0-a+b+c")]
    [InlineData("1.0.0-β")]
    [InlineData("1,0,0")]
    [InlineData("1..0")]
    public void Invalid_versions_are_rejected_by_Parse(string? text)
        => Assert.Throws<FormatException>(() => PackageVersion.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0.0.0")]
    [InlineData("1.0.0-beta.01")]
    [InlineData("[1.0.0]")]
    public void Invalid_versions_are_rejected_by_TryParse(string? text)
    {
        var parsed = PackageVersion.TryParse(text, out var version);

        Assert.False(parsed);
        Assert.Null(version);
    }

    [Theory]
    [InlineData(" 1.0.0")]
    [InlineData("1.0.0 ")]
    [InlineData("\t1.0.0")]
    public void Edge_whitespace_is_rejected_even_though_NuGet_trims_it(string text)
    {
        Assert.True(NuGetVersion.TryParse(text, out _));
        Assert.False(PackageVersion.TryParse(text, out _));
    }

    // ---- Обёртка над NuGetVersion ----

    [Fact]
    public void FromNuGetVersion_wraps_the_same_version()
    {
        var version = PackageVersion.FromNuGetVersion(new NuGetVersion("1.2.3-beta"));

        Assert.Equal(Parse("1.2.3-beta"), version);
        Assert.Equal(new NuGetVersion("1.2.3-beta"), version.Value);
    }

    [Fact]
    public void FromNuGetVersion_rejects_null()
        => Assert.Throws<ArgumentNullException>(() => PackageVersion.FromNuGetVersion(null!));

    [Fact]
    public void TryParse_never_throws_and_agrees_with_Parse_for_arbitrary_input()
    {
        var random = new Random(20261221);
        string[] tokens = ["1", "0", ".", "-", "+", "beta", " ", "a", "01", "1.0", "v", "9", ",", "["];

        for (var i = 0; i < 20000; i++)
        {
            var text = RandomText(random, tokens, random.Next(0, 6));
            var parsed = PackageVersion.TryParse(text, out var version);
            FormatException? rejectedByParse = null;
            PackageVersion? parsedByParse = null;

            try
            {
                parsedByParse = PackageVersion.Parse(text);
            }
            catch (FormatException exception)
            {
                rejectedByParse = exception;
            }

            Assert.True(parsed != (rejectedByParse is not null), $"TryParse и Parse разошлись на «{text}».");
            Assert.Equal(parsedByParse, parsed ? version : null);
        }
    }

    private static string RandomText(Random random, string[] tokens, int length)
        => string.Concat(Enumerable.Range(0, length).Select(_ => tokens[random.Next(tokens.Length)]));
}
