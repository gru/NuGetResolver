using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Целевой TFM (ключ <c>targetFramework</c>, ТЗ §4.1): фабрика принимает только конкретную поддерживаемую
/// платформу, невалидный TFM даёт <see cref="FormatException"/> (статус InvalidInput), а <c>TryParse</c>
/// не бросает ни на каком вводе.
/// </summary>
public sealed class TargetFrameworksTests
{
    [Theory]
    [InlineData("net8.0")]
    [InlineData("net6.0")]
    [InlineData("net10.0")]
    [InlineData("netstandard2.0")]
    [InlineData("netstandard2.1")]
    [InlineData("net472")]
    [InlineData("net461")]
    [InlineData("net8.0-windows10.0.19041")]
    [InlineData(".NETCoreApp,Version=v8.0")]
    [InlineData(".NETFramework,Version=v4.7.2")]
    public void Parse_accepts_a_concrete_supported_framework(string text)
        => Assert.True(TargetFrameworks.IsValid(TargetFrameworks.Parse(text)));

    [Theory]
    [InlineData("net8.0", "net8.0")]
    [InlineData("net472", "net472")]
    [InlineData("netstandard2.0", "netstandard2.0")]
    [InlineData(".NETCoreApp,Version=v8.0", "net8.0")]
    [InlineData("NET8.0", "net8.0")]
    [InlineData("net8", "net8.0")]
    [InlineData("net8.0.0", "net8.0")]
    [InlineData("net8.0-windows10.0.19041.0", "net8.0-windows10.0.19041")]
    public void GetCanonicalName_returns_the_short_folder_name(string text, string expected)
        => Assert.Equal(expected, TargetFrameworks.GetCanonicalName(TargetFrameworks.Parse(text)));

    [Theory]
    [InlineData("net8")]
    [InlineData("NET8.0")]
    [InlineData(".NETCoreApp,Version=v8.0")]
    [InlineData("net8.0.0.0")]
    public void Aliases_normalize_to_the_same_framework(string text)
        => Assert.Equal(TargetFrameworks.Parse("net8.0"), TargetFrameworks.Parse(text));

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("net8.0 ")]
    [InlineData(" net8.0")]
    [InlineData("net45full")]
    [InlineData("v8.0")]
    [InlineData("8.0")]
    [InlineData("net8.0;net9.0")]
    [InlineData("unsupported")]
    [InlineData("日本語8.0")]
    public void Parse_rejects_edge_whitespace_and_strings_that_NuGet_marks_unsupported(string? text)
        => Assert.Throws<FormatException>(() => TargetFrameworks.Parse(text));

    // Часть невалидных строк NuGet.Frameworks не переводит в Unsupported, а бросает (см. rehearsal-тесты) —
    // модель отсекает их сама, не давая исключению библиотеки дойти до вызывающего кода.
    [Theory]
    [InlineData(".NETCoreApp,Version= v4.5")]
    [InlineData(".NETCoreApp,Version=v")]
    [InlineData(".NETCoreApp,Version=vx")]
    [InlineData(".NETCoreApp,Version=v-8.0")]
    [InlineData(".NETFramework,Version=v4.5.6.7.8")]
    [InlineData(".NETCoreApp,Version=v*")]
    [InlineData(",")]
    [InlineData(",,")]
    [InlineData(".NETCoreApp,Version=v99999999999999999999")]
    [InlineData(".NETCoreApp,Version=v9.9.9.9.9.9.9.9")]
    public void Parse_rejects_strings_on_which_NuGet_itself_throws(string text)
        => Assert.Throws<FormatException>(() => TargetFrameworks.Parse(text));

    // NuGet считает эти платформы поддерживаемыми; модель требует конкретную платформу с ненулевой версией.
    [Theory]
    [InlineData("any")]
    [InlineData("agnostic")]
    [InlineData("net")]
    [InlineData("netcore")]
    [InlineData("netstandard")]
    [InlineData("netframework")]
    [InlineData(".NETFramework,Version=v0.0")]
    [InlineData("net0.0")]
    public void Parse_rejects_non_specific_platforms_and_zero_versions(string text)
        => Assert.Throws<FormatException>(() => TargetFrameworks.Parse(text));

    // Portable без профиля или с профилем, которого NuGet.Frameworks не знает: парсер библиотеки помечает
    // платформу как конкретную поддерживаемую, но каноническое имя для неё не строит или строит с «unsupported»
    // (см. rehearsal-тесты). Без этой проверки такой TFM дошёл бы до поиска как «нет совместимой группы», а
    // отчёт упал бы на каноническом имени.
    [Theory]
    [InlineData(".NETPortable,Version=v4.5")]
    [InlineData(".NETPortable,Version=v4.0")]
    [InlineData(".NETPortable,Version=v4.6")]
    [InlineData(".NETPortable,Version=v4.5,Profile=")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile999")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile0")]
    [InlineData(".NETPortable,Version=v4.5,Profile=+")]
    [InlineData(".NETPortable,Version=v4.5,Profile=a+b")]
    [InlineData(".NETPortable,Version=v4.5,Profile=garbage")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile7+x")]
    public void Parse_rejects_portable_frameworks_without_a_known_profile(string text)
    {
        // Факт NuGet.Frameworks: сама библиотека считает платформу конкретной и поддерживаемой — отсекает модель.
        var parsed = NuGetFramework.Parse(text);

        Assert.False(parsed.IsUnsupported);
        Assert.True(parsed.IsSpecificFramework);
        Assert.False(TargetFrameworks.IsValid(parsed));
        Assert.Throws<FormatException>(() => TargetFrameworks.Parse(text));
    }

    [Theory]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile7", "portable45-net45+win8")]
    [InlineData("portable45-net45+win8", "portable45-net45+win8")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile259", "portable45-net45+win8+wp8+wpa81")]
    public void Parse_accepts_portable_frameworks_with_a_known_profile(string text, string canonical)
        => Assert.Equal(canonical, TargetFrameworks.GetCanonicalName(TargetFrameworks.Parse(text)));

    // ---- Политика ввода targetFramework: строки, которые NuGet молча читает как другую платформу ----
    //
    // Это политика requirements.json, а не семантика NuGet: применяется только к тому TFM, который написал
    // пользователь. К TFM из метаданных feed применяется Parse без этой политики.

    [Theory]
    [InlineData("net6.0", "net6.0")]
    [InlineData("net8.0", "net8.0")]
    [InlineData("net10.0", "net10.0")]
    [InlineData("net5.0", "net5.0")]
    [InlineData("net9.0", "net9.0")]
    [InlineData("netcoreapp3.1", "netcoreapp3.1")]
    [InlineData("netcoreapp2.1", "netcoreapp2.1")]
    [InlineData("net472", "net472")]
    [InlineData("net48", "net48")]
    [InlineData("net481", "net481")]
    [InlineData("netstandard2.0", "netstandard2.0")]
    [InlineData("netstandard2.1", "netstandard2.1")]
    [InlineData(".NETCoreApp,Version=v8.0", "net8.0")]
    [InlineData(".NETFramework,Version=v4.7.2", "net472")]
    [InlineData("NET8.0", "net8.0")]
    [InlineData("net8", "net8.0")]
    [InlineData("net7", "net7.0")]
    [InlineData("net8.0.0", "net8.0")]
    [InlineData("net8.0.0.0", "net8.0")]
    [InlineData("net8.0-windows10.0.19041", "net8.0-windows10.0.19041")]
    [InlineData("net20", "net20")]
    [InlineData("net35", "net35")]
    [InlineData("net40", "net40")]
    [InlineData("net45", "net45")]
    [InlineData("net451", "net451")]
    [InlineData("net461", "net461")]
    [InlineData("Net472", "net472")]
    [InlineData("netframework4.7.2", "net472")]
    public void ParseInput_accepts_modern_frameworks_the_way_NuGet_reads_them(string text, string canonical)
    {
        var framework = TargetFrameworks.ParseInput(text);

        Assert.Equal(canonical, TargetFrameworks.GetCanonicalName(framework));
        Assert.Equal(framework, TargetFrameworks.Parse(text));
    }

    // «net10» NuGet читает как .NET Framework 1.0, «dotnet» — как .NETPlatform 5.0, «net9999» — как net9.9.9.9:
    // вместо InvalidInput такой TFM ушёл бы в разрешение и упал бы в конце малопонятной диагностикой. Сообщение
    // ошибки говорит, во что NuGet прочитал строку, а для .NET Framework 1.x — как записать современный .NET.
    [Theory]
    [InlineData("net10", ".NET Framework 1.0", "net10.0")]
    [InlineData("net11", ".NET Framework 1.1", "net10.0")]
    [InlineData("net12", ".NET Framework 1.2", "net10.0")]
    [InlineData("net1.0", ".NET Framework 1.0", "net10.0")]
    [InlineData("net100", ".NET Framework 1.0", "net10.0")]
    [InlineData("net110", ".NET Framework 1.1", "net10.0")]
    [InlineData("net120", ".NET Framework 1.2", "net10.0")]
    [InlineData("net1000", ".NET Framework 1.0", "net10.0")]
    // Выше 4.8.1 версий .NET Framework не существует: сообщение обещает диапазон «до 4.8.1» — проверка его держит.
    [InlineData("net49", ".NET Framework 4.9", "до 4.8.1")]
    [InlineData("net490", ".NET Framework 4.9", "до 4.8.1")]
    [InlineData("net4.9", ".NET Framework 4.9", "до 4.8.1")]
    [InlineData("net482", ".NET Framework 4.8.2", "до 4.8.1")]
    [InlineData(".NETFramework,Version=v4.8.2", ".NET Framework 4.8.2", "до 4.8.1")]
    [InlineData("net50", "net5.0", "net5.0")]
    [InlineData("net80", "net8.0", "net8.0")]
    [InlineData("net99", "net9.9", "net9.9")]
    [InlineData("net9999", ".NET 9.9.9.9", "net9.9")]
    [InlineData("net99999", ".NET 9.9.9.9", "net9.9")]
    [InlineData("net999999", ".NET 9.9.9.9", "net9.9")]
    [InlineData("dotnet", ".NETPlatform,Version=v5.0", "net8.0")]
    [InlineData("dnxcore50", "DNXCore,Version=v5.0", "net8.0")]
    [InlineData("aspnet50", "ASP.NET,Version=v5.0", "net8.0")]
    [InlineData("win10", "Windows,Version=v1.0", "net8.0")]
    public void ParseInput_rejects_strings_that_NuGet_silently_reads_as_another_platform(string text, string howNuGetReadsIt, string expectedHint)
    {
        // Факт NuGet.Frameworks: сама библиотека считает платформу конкретной и поддерживаемой, и Parse её принимает.
        Assert.True(TargetFrameworks.TryParse(text, out _), $"Ожидалось, что NuGet.Frameworks принимает «{text}».");
        var exception = Assert.Throws<FormatException>(() => TargetFrameworks.ParseInput(text));

        Assert.Contains($"\"{text}\"", exception.Message, StringComparison.Ordinal);
        Assert.Contains(howNuGetReadsIt, exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedHint, exception.Message, StringComparison.Ordinal);
        Assert.False(TargetFrameworks.TryParseInput(text, out var rejected));
        Assert.Null(rejected);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("net8.0 ")]
    [InlineData("net")]
    [InlineData(".NETPortable,Version=v4.5")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile7")]
    public void ParseInput_rejects_what_Parse_rejects_and_the_portable_family(string text)
    {
        // Portable даже с известным профилем — не то семейство, на которое целится modern .NET-проект CPM.
        if (TargetFrameworks.TryParse(text, out var framework))
        {
            Assert.Equal(".NETPortable", framework!.Framework);
        }

        Assert.Throws<FormatException>(() => TargetFrameworks.ParseInput(text));
    }

    // Семейство результата — только .NET, .NET Standard или .NET Framework: UWP, Xamarin, Tizen, Windows/
    // Windows Phone, Silverlight — конкретные поддерживаемые платформы по NuGet.Frameworks (их принимает Parse),
    // но не целевые платформы для этого инструмента.
    [Theory]
    [InlineData("uap10.0", "UAP,Version=v10.0")]
    [InlineData("xamarinios10", "Xamarin.iOS,Version=v1.0")]
    [InlineData("tizen40", "Tizen,Version=v4.0")]
    [InlineData("win8", "Windows,Version=v8.0")]
    [InlineData("wp8", "WindowsPhone,Version=v8.0")]
    [InlineData("sl5", "Silverlight,Version=v5.0")]
    [InlineData(".NETPortable,Version=v4.5,Profile=Profile7", ".NETPortable,Version=v4.5,Profile=Profile7")]
    public void ParseInput_rejects_other_platform_families(string text, string howNuGetReadsIt)
    {
        Assert.True(TargetFrameworks.TryParse(text, out _));
        var exception = Assert.Throws<FormatException>(() => TargetFrameworks.ParseInput(text));

        Assert.Contains(howNuGetReadsIt, exception.Message, StringComparison.Ordinal);
        Assert.Contains("поддерживаются только", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_keeps_NuGet_semantics_without_the_input_policy()
    {
        // Политика — только для ввода: Parse (для TFM из метаданных feed) читает «net10» так, как NuGet.
        var framework = TargetFrameworks.Parse("net10");

        Assert.Equal((".NETFramework,Version=v1.0", "net10"), (framework.DotNetFrameworkName, framework.GetShortFolderName()));
        Assert.Throws<FormatException>(() => TargetFrameworks.ParseInput("net10"));
    }

    // ---- TFM из метаданных feed (dependency groups, assets): catch-all и неизвестные платформы — легальны ----

    // Реальный catch-all: <group> без targetFramework. NuGet.Frameworks парсит пустую строку в Unsupported,
    // а NuGet применяет такую группу к любой платформе — то есть как Any.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ParseFromFeed_empty_or_null_is_AnyFramework(string? name)
    {
        var framework = TargetFrameworks.ParseFromFeed(name);

        Assert.Equal(NuGetFramework.AnyFramework, framework);
        Assert.True(framework.IsAny);
        Assert.False(framework.IsUnsupported);
    }

    [Theory]
    [InlineData("any")]
    [InlineData("Any")]
    [InlineData("ANY")]
    public void ParseFromFeed_any_is_AnyFramework(string name)
        => Assert.Equal(NuGetFramework.AnyFramework, TargetFrameworks.ParseFromFeed(name));

    [Theory]
    [InlineData("net8.0", "net8.0", ".NETCoreApp")]
    [InlineData(".NETCoreApp,Version=v8.0", "net8.0", ".NETCoreApp")]
    [InlineData("netstandard2.0", "netstandard2.0", ".NETStandard")]
    [InlineData(".NETStandard,Version=v2.0", "netstandard2.0", ".NETStandard")]
    [InlineData("net472", "net472", ".NETFramework")]
    [InlineData("agnostic", "agnostic", "Agnostic")]
    [InlineData("net8.0-windows7.0", "net8.0-windows7.0", ".NETCoreApp")]
    public void ParseFromFeed_accepts_short_and_full_names_like_NuGet(string name, string shortFolder, string frameworkName)
    {
        var framework = TargetFrameworks.ParseFromFeed(name);

        Assert.Equal((shortFolder, frameworkName), (framework.GetShortFolderName(), framework.Framework));
        Assert.Equal(NuGetFramework.Parse(name), framework);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("someunknownplatform")]
    [InlineData("net8.0 ")]
    [InlineData("unsupported")]
    // Часть невалидных строк NuGet.Frameworks не переводит в Unsupported, а бросает — здесь они тоже Unsupported.
    [InlineData(".NETCoreApp,Version= v4.5")]
    [InlineData(".NETCoreApp,Version=v")]
    [InlineData(".NETCoreApp,Version=vx")]
    [InlineData(",")]
    [InlineData(",,")]
    [InlineData(".NETCoreApp,Version=v99999999999999999999")]
    public void ParseFromFeed_unknown_or_unparseable_is_Unsupported_without_throwing(string name)
    {
        var framework = TargetFrameworks.ParseFromFeed(name);

        Assert.Equal(NuGetFramework.UnsupportedFramework, framework);
        Assert.True(framework.IsUnsupported);
    }

    [Theory]
    [InlineData("any")]
    [InlineData("agnostic")]
    public void ParseFromFeed_admits_what_Parse_rejects(string name)
    {
        Assert.Throws<FormatException>(() => TargetFrameworks.Parse(name));

        var framework = TargetFrameworks.ParseFromFeed(name);

        Assert.False(TargetFrameworks.IsValid(framework));
        Assert.False(framework.IsUnsupported);
    }

    // Свойство: на любом вводе метод не бросает и даёт либо то, что даёт сам NuGet.Frameworks, либо Unsupported
    // для строк, на которых тот бросает.
    [Fact]
    public void ParseFromFeed_never_throws_and_agrees_with_NuGetFramework_Parse()
    {
        var random = new Random(20261222);

        for (var i = 0; i < 50000; i++)
        {
            var text = RandomText(random, random.Next(0, 14));
            var parsed = TargetFrameworks.ParseFromFeed(text);
            NuGetFramework? byNuGet = null;
            var nuGetThrows = false;

            try
            {
                byNuGet = NuGetFramework.Parse(text);
            }
            catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or FormatException)
            {
                nuGetThrows = true;
            }

            if (nuGetThrows)
            {
                Assert.True(parsed.IsUnsupported, $"Ожидался Unsupported для «{Escape(text)}».");
            }
            else if (text.Length == 0)
            {
                // Единственное расхождение с NuGetFramework.Parse: пустая строка для NuGet — catch-all, а не Unsupported.
                Assert.Equal(NuGetFramework.AnyFramework, parsed);
            }
            else
            {
                Assert.Equal(byNuGet, parsed);
            }

            // Всё, что прошёл Parse как целевой TFM, разбирается так же.
            if (TargetFrameworks.TryParse(text, out var target))
            {
                Assert.Equal(target, parsed);
            }
        }
    }

    // Свойство, на которое опираются поиск и отчёт: всё, что прошло IsValid, имеет каноническое имя, и его
    // получение не бросает. Перебираются в том числе portable-строки, на которых NuGet.Frameworks бросает.
    [Fact]
    public void GetCanonicalName_never_throws_for_a_framework_that_passed_IsValid()
    {
        string[] texts =
        [
            "net8.0", "net472", "netstandard2.0", ".NETCoreApp,Version=v8.0", ".NETPortable,Version=v4.5,Profile=Profile7",
            ".NETPortable,Version=v4.5", ".NETPortable,Version=v4.0", ".NETPortable,Version=v4.6",
            ".NETPortable,Version=v4.5,Profile=", ".NETPortable,Version=v4.5,Profile=Profile999",
            ".NETPortable,Version=v4.5,Profile=Profile0", ".NETPortable,Version=v4.5,Profile=+",
            ".NETPortable,Version=v4.5,Profile=a+b", ".NETPortable,Version=v4.5,Profile=garbage",
            ".NETPortable,Version=v4.5,Profile=Profile7+x", ".NETPortable,Version=v4.5,Profile=net45+win8+wp8",
            "portable-net45+win8", "portable45-net45+win8+wp8+wpa81", "any", "garbage",
        ];

        foreach (var text in texts)
        {
            var accepted = TargetFrameworks.TryParse(text, out var framework);

            Assert.True(accepted == TargetFrameworks.IsValid(NuGetFramework.Parse(text)), $"TryParse и IsValid разошлись на «{text}».");
            if (accepted)
            {
                Assert.Equal(framework!.GetShortFolderName(), TargetFrameworks.GetCanonicalName(framework));
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("net8.0 ")]
    [InlineData(",")]
    [InlineData("any")]
    [InlineData("net")]
    public void TryParse_returns_no_framework_for_invalid_input(string? text)
    {
        var parsed = TargetFrameworks.TryParse(text, out var framework);

        Assert.False(parsed);
        Assert.Null(framework);
    }

    [Fact]
    public void IsValid_rejects_null()
        => Assert.False(TargetFrameworks.IsValid(null));

    [Fact]
    public void GetCanonicalName_rejects_null()
        => Assert.Throws<ArgumentNullException>(() => TargetFrameworks.GetCanonicalName(null!));

    // Свойство, на которое опирается парсер ввода: TryParse не роняет процесс ни на каком вводе,
    // возвращает только конкретные поддерживаемые платформы, не расходится с Parse, а для всего принятого
    // каноническое имя строится без исключений.
    [Fact]
    public void TryParse_never_throws_and_agrees_with_Parse_for_arbitrary_input()
    {
        var random = new Random(20261221);

        for (var i = 0; i < 100000; i++)
        {
            var text = RandomText(random, random.Next(0, 14));
            var parsed = TargetFrameworks.TryParse(text, out var framework);
            FormatException? rejectedByParse = null;
            NuGetFramework? parsedByParse = null;

            try
            {
                parsedByParse = TargetFrameworks.Parse(text);
            }
            catch (FormatException exception)
            {
                rejectedByParse = exception;
            }

            Assert.True(parsed != (rejectedByParse is not null), $"TryParse и Parse разошлись на «{Escape(text)}».");

            if (parsed)
            {
                Assert.True(TargetFrameworks.IsValid(framework), $"TryParse вернул неподходящую платформу для «{Escape(text)}».");
                Assert.Equal(parsedByParse, framework);
                Assert.Equal(framework!.GetShortFolderName(), TargetFrameworks.GetCanonicalName(framework));
            }

            // Политика ввода только сужает множество принятых TFM и согласована с Parse на принятом.
            if (TargetFrameworks.TryParseInput(text, out var inputFramework))
            {
                Assert.True(parsed, $"ParseInput принял «{Escape(text)}», а Parse отклонил.");
                Assert.Equal(parsedByParse, inputFramework);
            }
        }
    }

    private static string RandomText(Random random, int length)
    {
        var chars = new char[length];

        for (var i = 0; i < length; i++)
        {
            // Смесь печатного ASCII, управляющих, пробельных и не-ASCII символов.
            var pick = random.Next(10);
            chars[i] = pick < 6
                ? (char)random.Next(32, 127)
                : pick < 8
                    ? (char)random.Next(0, 32)
                    : (char)random.Next(0x100, 0x500);
        }

        return new string(chars);
    }

    private static string Escape(string text)
        => text.Replace("\0", "\\0", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);
}
