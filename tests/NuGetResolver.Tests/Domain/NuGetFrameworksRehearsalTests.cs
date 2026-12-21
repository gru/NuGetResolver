using NuGet.Frameworks;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Репетиция NuGet.Frameworks 7.9.1 (SDK 8.0.x, net8.0): факты о <see cref="NuGetFramework.Parse(string)"/>,
/// на которые опирается строгая фабрика TFM, и опорные факты выбора ближайшей группы для задачи 2.
/// </summary>
public sealed class NuGetFrameworksRehearsalTests
{
    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("net8.0 ")]
    [InlineData("net8.")]
    [InlineData("net45full")]
    [InlineData("v8.0")]
    [InlineData("8.0")]
    [InlineData("unsupported")]
    [InlineData("日本語8.0")]
    public void NuGetFramework_Parse_returns_Unsupported_for_invalid_input(string text)
        => Assert.Equal(NuGetFramework.UnsupportedFramework, NuGetFramework.Parse(text));

    [Fact]
    public void NuGetFramework_Parse_throws_ArgumentNullException_for_null()
        => Assert.Throws<ArgumentNullException>(() => NuGetFramework.Parse(null!));

    // «Не бросает на невалидной строке» верно лишь для части ввода; остальное доменная фабрика отсекает сама.
    [Theory]
    [InlineData(".NETFramework,Version= v4.5", typeof(ArgumentException))]
    [InlineData(".NETCoreApp,Version=v", typeof(ArgumentException))]
    [InlineData(".NETCoreApp,Version=vx", typeof(ArgumentException))]
    [InlineData(".NETCoreApp,Version=v-8.0", typeof(ArgumentException))]
    [InlineData(".NETFramework,Version=v4.5.6.7.8", typeof(ArgumentException))]
    [InlineData(".NETCoreApp,Version=v*", typeof(ArgumentException))]
    [InlineData(".NETCoreApp,Version=v99999999999999999999", typeof(ArgumentException))]
    [InlineData(".NETCoreApp,Version=v9.9.9.9.9.9.9.9", typeof(ArgumentException))]
    [InlineData(",", typeof(IndexOutOfRangeException))]
    [InlineData(",,", typeof(IndexOutOfRangeException))]
    public void NuGetFramework_Parse_throws_on_some_invalid_input_instead_of_Unsupported(string text, Type exceptionType)
        => Assert.Throws(exceptionType, () => NuGetFramework.Parse(text));

    [Theory]
    [InlineData("net8")]
    [InlineData("NET8.0")]
    [InlineData("net8.0")]
    [InlineData(".NETCoreApp,Version=v8.0")]
    [InlineData("net8.0.0.0")]
    public void NuGetFramework_Parse_normalizes_aliases_to_the_same_framework(string text)
        => Assert.Equal(NuGetFramework.Parse("net8.0"), NuGetFramework.Parse(text));

    [Theory]
    [InlineData("netstandard2.0", ".NETStandard,Version=v2.0", "netstandard2.0")]
    [InlineData("net472", ".NETFramework,Version=v4.7.2", "net472")]
    public void Short_folder_name_is_the_canonical_spelling(string text, string dotnetName, string folder)
    {
        var framework = NuGetFramework.Parse(text);

        Assert.Equal(dotnetName, framework.ToString());
        Assert.Equal(folder, framework.GetShortFolderName());
    }

    // Поэтому модель проверяет нулевую версию сама: NuGetFramework считает «net» и «netstandard» валидными.
    [Theory]
    [InlineData("net")]
    [InlineData("netcore")]
    [InlineData("netstandard")]
    [InlineData("netframework")]
    public void Zero_version_platforms_are_not_Unsupported(string text)
    {
        var framework = NuGetFramework.Parse(text);

        Assert.False(framework.IsUnsupported);
        Assert.Equal(0, framework.Version.Major);
        Assert.Equal(0, framework.Version.Minor);
    }

    // Поэтому модель проверяет обобщённые платформы сама.
    [Fact]
    public void Any_framework_is_not_Unsupported_and_not_specific()
    {
        var any = NuGetFramework.Parse("any");

        Assert.False(any.IsUnsupported);
        Assert.True(any.IsAny);
        Assert.False(any.IsSpecificFramework);
    }

    // NuGet молча отбрасывает лишние цифры в короткой записи: «net99999» — это net9.9.9.9, а не ошибка.
    [Theory]
    [InlineData("net9999", "net9.9.9.9")]
    [InlineData("net99999", "net9.9.9.9")]
    [InlineData("net999999", "net9.9.9.9")]
    public void NuGetFramework_Parse_silently_truncates_long_digit_runs(string text, string expectedFolder)
        => Assert.Equal(expectedFolder, NuGetFramework.Parse(text).GetShortFolderName());

    // Portable без профиля: парсер библиотеки помечает платформу как конкретную поддерживаемую, а короткое имя
    // для неё бросает FrameworkException (не ArgumentException) — поэтому модель проверяет такие TFM сама.
    [Theory]
    [InlineData(".NETPortable,Version=v4.5")]
    [InlineData(".NETPortable,Version=v4.0")]
    [InlineData(".NETPortable,Version=v4.6")]
    [InlineData(".NETPortable,Version=v4.5,Profile=")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile999")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile0")]
    [InlineData(".NETPortable,Version=v4.5,Profile=+")]
    public void NuGetFramework_GetShortFolderName_throws_for_a_portable_framework_without_a_known_profile(string text)
    {
        var framework = NuGetFramework.Parse(text);

        Assert.False(framework.IsUnsupported);
        Assert.True(framework.IsSpecificFramework);
        Assert.True(framework.IsPCL);
        Assert.Throws<FrameworkException>(() => framework.GetShortFolderName());
    }

    [Theory]
    [InlineData(".NETPortable,Version=v4.5,Profile=a+b")]
    [InlineData(".NETPortable,Version=v4.5,Profile=garbage")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile7+x")]
    public void NuGetFramework_GetShortFolderName_marks_an_unknown_portable_profile_as_unsupported(string text)
        => Assert.Equal("portable45-unsupported", NuGetFramework.Parse(text).GetShortFolderName());

    [Theory]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile7", "portable45-net45+win8")]
    [InlineData(".NETPortable,Version=v4.5,Profile=net45+win8", "portable45-net45+win8")]
    public void NuGetFramework_GetShortFolderName_names_a_known_portable_profile(string text, string expectedFolder)
        => Assert.Equal(expectedFolder, NuGetFramework.Parse(text).GetShortFolderName());

    // Поэтому у поля targetFramework есть отдельная политика ввода (TargetFrameworks.ParseInput): NuGet молча
    // читает «net10» как .NET Framework 1.0, «dotnet» — как .NETPlatform 5.0, «net9999» — как net9.9.9.9, и все
    // эти строки для него — конкретные поддерживаемые платформы.
    [Theory]
    [InlineData("net10", ".NETFramework", "1.0.0.0")]
    [InlineData("net11", ".NETFramework", "1.1.0.0")]
    [InlineData("net12", ".NETFramework", "1.2.0.0")]
    [InlineData("net100", ".NETFramework", "1.0.0.0")]
    [InlineData("net1000", ".NETFramework", "1.0.0.0")]
    [InlineData("net50", ".NETCoreApp", "5.0.0.0")]
    [InlineData("net80", ".NETCoreApp", "8.0.0.0")]
    [InlineData("net99", ".NETCoreApp", "9.9.0.0")]
    [InlineData("net9999", ".NETCoreApp", "9.9.9.9")]
    [InlineData("net99999", ".NETCoreApp", "9.9.9.9")]
    [InlineData("dotnet", ".NETPlatform", "5.0.0.0")]
    [InlineData("dnxcore50", "DNXCore", "5.0.0.0")]
    [InlineData("aspnet50", "ASP.NET", "5.0.0.0")]
    [InlineData("win10", "Windows", "1.0.0.0")]
    public void NuGetFramework_Parse_silently_reads_some_short_names_as_other_platforms(string text, string framework, string version)
    {
        var parsed = NuGetFramework.Parse(text);

        Assert.Equal((framework, version), (parsed.Framework, parsed.Version.ToString()));
        Assert.False(parsed.IsUnsupported);
        Assert.True(parsed.IsSpecificFramework);
    }

    // Две цифры после «net» читаются как .NET Framework (существующий или нет); «net10.0» — уже .NET 10.
    [Theory]
    [InlineData("net10", "net10")]
    [InlineData("net100", "net10")]
    [InlineData("net1000", "net10")]
    [InlineData("net1.0", "net10")]
    [InlineData("net11", "net11")]
    [InlineData("net80", "net8.0")]
    [InlineData("net10.0", "net10.0")]
    public void NuGetFramework_Parse_reads_two_digit_net_versions_as_NETFramework(string text, string expectedFolder)
        => Assert.Equal(expectedFolder, NuGetFramework.Parse(text).GetShortFolderName());

    [Fact]
    public void FrameworkReducer_is_an_instance_type_in_7_9_1()
    {
        // В 7.9.1 нет статического NuGetFrameworkReducer — только экземпляр FrameworkReducer.GetNearest.
        Assert.Null(typeof(NuGetFramework).Assembly.GetType("NuGet.Frameworks.NuGetFrameworkReducer"));
        Assert.NotNull(typeof(FrameworkReducer).GetMethod("GetNearest"));
    }

    [Theory]
    [InlineData("net8.0", "net6.0,net8.0,netstandard2.0,net472", "net8.0")]
    [InlineData("net8.0", "net6.0,net10.0,netstandard2.0", "net6.0")]
    [InlineData("net6.0", "net8.0,netstandard2.0", "netstandard2.0")]
    [InlineData("net10.0", "net8.0,netstandard2.0", "net8.0")]
    [InlineData("net8.0", "netstandard1.0,netstandard2.1", "netstandard2.1")]
    [InlineData("net8.0", "net6.0-windows7.0,netstandard2.0", "netstandard2.0")]
    [InlineData("net8.0", "net8.0,net8.0", "net8.0")]
    public void FrameworkReducer_GetNearest_returns_the_nearest_compatible_group(string targetText, string groupsText, string expected)
    {
        var nearest = new FrameworkReducer().GetNearest(
            NuGetFramework.Parse(targetText),
            groupsText.Split(',').Select(NuGetFramework.Parse));

        Assert.Equal(expected, nearest!.GetShortFolderName());
    }

    [Theory]
    [InlineData("net8.0", "net472,net48")]
    [InlineData("garbage", "net8.0")]
    public void FrameworkReducer_GetNearest_returns_null_when_nothing_is_compatible(string targetText, string groupsText)
    {
        var nearest = new FrameworkReducer().GetNearest(
            NuGetFramework.Parse(targetText),
            groupsText.Split(',').Select(NuGetFramework.Parse));

        Assert.Null(nearest);
    }
}
