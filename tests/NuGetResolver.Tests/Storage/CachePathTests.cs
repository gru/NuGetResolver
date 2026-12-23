using System.Text.RegularExpressions;
using NuGetResolver.Domain;
using NuGetResolver.Storage;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Безопасные ключи кеша (<see cref="CachePath"/>, ТЗ §9.2: нормализовать пути, не допускать path traversal
/// и конфликтов регистра; раскладка задачи 4): нижний регистр, percent-encoding всего вне <c>[a-z0-9._-]</c>,
/// итог — безопасный ключ, а полный путь не выходит за пределы корня кеша.
/// </summary>
public sealed class CachePathTests
{
    // Безопасный ключ: символы [a-z0-9._-] и percent-encoding — последовательности «%XX» строчными цифрами. Сам «%»
    // в класс [a-z0-9._-] не входит, поэтому закодированное имя соответствует классу вместе с escape-последовательностями.
    private static readonly Regex SafeKey = new("^(?:[a-z0-9._-]|%[0-9a-f]{2})+$", RegexOptions.CultureInvariant);

    // ---- Ключ источника: правило ключа ----

    [Theory]
    [InlineData("nuget.org", "nuget.org")]
    [InlineData("NuGet.org", "nuget.org")]
    [InlineData("INTERNAL", "internal")]
    [InlineData("Microsoft Visual Studio Offline Packages", "microsoft%20visual%20studio%20offline%20packages")]
    [InlineData("100%", "100%25")]
    [InlineData("%2e%2e", "%252e%252e")]
    [InlineData("a/b", "a%2fb")]
    [InlineData("a\\b", "a%5cb")]
    [InlineData("a:b", "a%3ab")]
    [InlineData(".", "._")]
    [InlineData("..", ".._")]
    [InlineData("../..", "..%2f..")]
    [InlineData("C:\\Windows\\win.ini", "c%3a%5cwindows%5cwin.ini")]
    [InlineData("a\tb", "a%09b")]
    [InlineData("ünïcode", "%c3%bcn%c3%afcode")]
    [InlineData("日本語", "%e6%97%a5%e6%9c%ac%e8%aa%9e")]
    [InlineData("внутренний", "%d0%b2%d0%bd%d1%83%d1%82%d1%80%d0%b5%d0%bd%d0%bd%d0%b8%d0%b9")]
    [InlineData("İd", "%c4%b0d")]
    public void SourceKey_is_lower_case_and_percent_encodes_everything_outside_the_safe_set(string name, string expected)
        => Assert.Equal(expected, CachePath.SourceKey(name));

    // Каждый ключ — только строчные латинские буквы, цифры, точка, подчёркивание, дефис и escape-последовательности
    // percent-encoding; ни одного сырого небезопасного символа, «.» и «..» получают «_».
    [Theory]
    [InlineData("nuget.org")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../..")]
    [InlineData("/etc/passwd")]
    [InlineData("..\\..\\Windows")]
    [InlineData("a/b/c")]
    [InlineData("CON")]
    [InlineData("  spaced  ")]
    [InlineData("\u0000")]
    [InlineData("\u2025\u2024")]
    [InlineData("／")]
    [InlineData("ＮｕＧｅｔ")]
    [InlineData("Doppelgänger 💣")]
    public void SourceKey_always_matches_the_safe_pattern(string name)
    {
        var key = CachePath.SourceKey(name);

        Assert.Matches(SafeKey, key);
        Assert.NotEqual(".", key);
        Assert.NotEqual("..", key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SourceKey_rejects_an_empty_name(string? name)
        => Assert.ThrowsAny<ArgumentException>(() => CachePath.SourceKey(name!));

    // ---- Ключ пакета ----

    [Theory]
    [InlineData("Serilog", "serilog")]
    [InlineData("SERILOG", "serilog")]
    [InlineData("Serilog.Extensions.Logging", "serilog.extensions.logging")]
    [InlineData("Company_Core-2", "company_core-2")]
    public void PackageKey_ignores_the_case_of_the_id(string text, string expected)
        => Assert.Equal(expected, CachePath.PackageKey(PackageId.Create(text)));

    // Ключ согласован с равенством ID: равные без учёта регистра ID дают один каталог, разные — разные.
    [Theory]
    [InlineData("Package\u00B5", "Package\u039C", true)]
    [InlineData("Package\u212A", "PackageK", false)]
    [InlineData("Package\u00DF", "Package\u1E9E", false)]
    public void PackageKey_agrees_with_id_equality_on_non_ASCII_letters(string leftText, string rightText, bool equal)
    {
        var left = CachePath.PackageKey(PackageId.Create(leftText));
        var right = CachePath.PackageKey(PackageId.Create(rightText));

        Assert.Equal(equal, left == right);
    }

    [Fact]
    public void PackageKey_rejects_a_null_id()
        => Assert.Throws<ArgumentNullException>(() => CachePath.PackageKey(null!));

    // ---- Ключ версии ----

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.0.0.0", "1.0.0")]
    [InlineData("01.0.0", "1.0.0")]
    [InlineData("2.10.0-beta.1", "2.10.0-beta.1")]
    [InlineData("1.0.0-Beta.1+build.5", "1.0.0-beta.1")]
    public void VersionKey_is_the_normalized_version_in_lower_case(string text, string expected)
        => Assert.Equal(expected, CachePath.VersionKey(PackageVersion.Parse(text)));

    [Fact]
    public void VersionKey_rejects_a_null_version()
        => Assert.Throws<ArgumentNullException>(() => CachePath.VersionKey(null!));

    // ---- Ключ контекста доступа ----

    [Theory]
    [InlineData("anonymous", "anonymous")]
    [InlineData("user:alice", "user%3aalice")]
    [InlineData("DOMAIN\\alice", "domain%5calice")]
    public void AccessKey_is_built_from_the_context_id(string id, string expected)
        => Assert.Equal(expected, CachePath.AccessKey(AccessContext.Create(id)));

    [Fact]
    public void AccessKey_rejects_a_null_context()
        => Assert.Throws<ArgumentNullException>(() => CachePath.AccessKey(null!));

    // ---- Ни один путь не выходит за пределы корня кеша ----

    public static readonly string[] HostileNames =
    [
        "..",
        "../..",
        "../../../escape",
        "/absolute/path",
        "C:\\absolute\\path",
        "\\\\server\\share\\feed",
        "a/../../b",
        "..\\..\\b",
        "x\u0000y",
        "\u2215\u2024\u2025",
        "\uff0f．\\",
        "\U0001F600",
    ];

    // Источник с враждебным именем: его состояние лежит внутри корня кеша, ровно в sources/, и ничего не появляется снаружи.
    [Theory]
    [MemberData(nameof(HostileSourceNames))]
    public void No_path_leaves_the_cache_root_for_a_source_name(string name)
    {
        using var directory = new CacheTestDirectory();
        var source = new PackageSource(name, "https://feeds.example.com/v3/index.json");

        CacheWriter.Open(directory.CacheRoot).WriteSourceState(source, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);

        var file = Assert.Single(Directory.GetFiles(directory.CacheRoot, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(directory.CacheRoot, "sources"), Path.GetDirectoryName(file));
        Assert.StartsWith(directory.CacheRoot + Path.DirectorySeparatorChar, file, StringComparison.Ordinal);
        Assert.DoesNotContain(
            Directory.GetFileSystemEntries(directory.TestRoot, "*", SearchOption.AllDirectories),
            entry => !entry.StartsWith(directory.CacheRoot, StringComparison.Ordinal));
    }

    public static IEnumerable<object?[]> HostileSourceNames()
    {
        // Имя с NUL модель источника не пропускает (управляющий символ) — оно проверяется ниже через контекст доступа.
        foreach (var name in HostileNames.Where(static name => !name.Contains('\u0000')))
        {
            yield return [name];
        }
    }

    [Fact]
    public void No_path_leaves_the_cache_root_for_an_access_context_id_with_nul()
    {
        using var directory = new CacheTestDirectory();
        var source = CacheTestWrite.NuGetOrg;
        var identity = new SourcedPackageIdentity(source, PackageId.Create("A"), PackageVersion.Parse("1.0.0"));

        CacheWriter.Open(directory.CacheRoot)
            .WriteAvailability(identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Create("x\u0000y")));

        var file = Assert.Single(Directory.GetFiles(directory.CacheRoot, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(directory.CacheRoot, "availability", "x%00y", "nuget.org", "a", "1.0.0.json"), file);
    }

    [Fact]
    public void No_path_leaves_the_cache_root_for_an_id_version_and_source_together()
    {
        using var directory = new CacheTestDirectory();
        var writer = CacheWriter.Open(directory.CacheRoot);
        foreach (var name in HostileNames.Where(static name => !name.Contains('\u0000')))
        {
            var source = new PackageSource(name, "https://feeds.example.com/v3/index.json");
            var identity = new SourcedPackageIdentity(source, PackageId.Create("Package.A"), PackageVersion.Parse("1.0.0-beta.1"));

            writer.WriteSourceState(source, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
            writer.WriteVersionIndex(new PackageVersionIndex(source, identity.Id, [identity.Version], Completeness.Complete, CacheTestWrite.WrittenAt));
            writer.WriteVersionMetadata(new PackageVersionMetadata(identity, DependencyGroupSet.NoDependencies(), PackageAssets.FromFolders([]), listed: ListedStatus.Listed, contentHash: "sha512-QUJD", retrievedAt: CacheTestWrite.WrittenAt));
            writer.WriteAvailability(identity, DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Create("x\u0000y")));
        }

        var files = Directory.GetFiles(directory.CacheRoot, "*", SearchOption.AllDirectories);
        Assert.Equal(4 * HostileNames.Count(static name => !name.Contains('\u0000')), files.Length);
        Assert.All(files, file => Assert.StartsWith(directory.CacheRoot + Path.DirectorySeparatorChar, file, StringComparison.Ordinal));
        Assert.DoesNotContain(
            Directory.GetFileSystemEntries(directory.TestRoot, "*", SearchOption.AllDirectories),
            entry => !entry.StartsWith(directory.CacheRoot, StringComparison.Ordinal));
    }
}
