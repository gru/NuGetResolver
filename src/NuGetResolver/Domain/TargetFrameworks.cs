using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using NuGet.Frameworks;

namespace NuGetResolver.Domain;

/// <summary>
/// Целевой TFM запуска (ключ ввода <c>targetFramework</c>, ТЗ §4.1). Тип значения — <see cref="NuGetFramework"/>;
/// здесь строгая фабрика, политика ввода для <c>targetFramework</c> и каноническое имя.
/// </summary>
/// <remarks>
/// <para><see cref="NuGetFramework.Parse(string)"/> в 7.9.1 возвращает Unsupported для одних невалидных строк и бросает
/// исключения (<see cref="ArgumentException"/>, <see cref="IndexOutOfRangeException"/>) для других (например,
/// «<c>.NETCoreApp,Version=vx</c>», «<c>,,</c>»). Оба случая отсекаются здесь явно, чтобы невалидный TFM
/// превращался в понятную ошибку ввода (<c>InvalidInput</c>), а не доходил до поиска и не ронял парсер.</para>
/// <para>Ещё один случай — portable-платформа без профиля или с профилем, которого NuGet.Frameworks не знает:
/// парсер библиотеки помечает её как конкретную поддерживаемую, но каноническое имя для неё либо не строится
/// (бросается <see cref="FrameworkException"/> «Invalid portable frameworks»), либо строится с «unsupported».
/// Такая платформа тоже отсекается здесь — иначе она дошла бы до поиска как «нет совместимой группы», а отчёт
/// упал бы на каноническом имени.</para>
/// <para>И последний — строки, которые NuGet.Frameworks молча читает как другую платформу («<c>net10</c>» — это
/// .NET Framework 1.0, а не .NET 10). Это политика ввода <c>requirements.json</c>, а не семантика NuGet: она
/// действует только для значения, которое написал пользователь (<see cref="ParseInput"/>), и никогда — для TFM из
/// метаданных feed, где строки разбираются так, как их разбирает NuGet.Frameworks (<see cref="Parse"/>).</para>
/// </remarks>
public static class TargetFrameworks
{
    private const string UnsupportedMarker = "unsupported";

    private const string DotNetCoreApp = ".NETCoreApp";
    private const string DotNetStandard = ".NETStandard";
    private const string DotNetFramework = ".NETFramework";

    /// <summary>
    /// Существующие версии .NET Framework, на которые целятся NuGet-пакеты: от 2.0 до 4.8.1 включительно
    /// (4.8.1 — последняя выпущенная версия .NET Framework).
    /// </summary>
    private static readonly Version LowestDotNetFramework = new(2, 0, 0, 0);

    private static readonly Version HighestDotNetFramework = new(4, 8, 1, 0);

    /// <summary>
    /// Парсит TFM строгого вида: без пробельных символов по краям; отклоняются Unsupported, обобщённые
    /// платформы (<c>any</c>, agnostic), платформы с нулевой версией (<c>net</c>) и portable без известного профиля.
    /// </summary>
    /// <exception cref="FormatException">Строка не является конкретным поддерживаемым TFM.</exception>
    public static NuGetFramework Parse(string? text)
    {
        if (!TryParse(text, out var framework))
        {
            throw new FormatException($"{DiagnosticText.Quote(text)} — не является корректным целевым TFM (например, net8.0).");
        }

        return framework;
    }

    /// <summary>
    /// Пробует парсить TFM; <see langword="false"/> для любого значения, которое отклоняет <see cref="Parse"/>.
    /// Никогда не бросает.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out NuGetFramework? framework)
    {
        framework = null;
        if (!PackageVersion.HasNoEdgeWhiteSpace(text))
        {
            return false;
        }

        NuGetFramework parsed;
        try
        {
            parsed = NuGetFramework.Parse(text!);
        }
        catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or FormatException)
        {
            // Часть невалидных строк NuGet.Frameworks не переводит в Unsupported, а бросает.
            return false;
        }

        if (!IsValid(parsed))
        {
            return false;
        }

        framework = parsed;
        return true;
    }

    /// <summary>
    /// Разбирает TFM из метаданных feed — dependency groups и assets (ТЗ §9.2, §10.3) — так, как их читает сам
    /// NuGet, без политики ввода. Никогда не бросает.
    /// </summary>
    /// <remarks>
    /// <para>Отсутствующее имя (<see langword="null"/> или пустая строка) — catch-all группа «без targetFramework»,
    /// то есть <see cref="NuGetFramework.AnyFramework"/>: реальные nuspec содержат <c>&lt;group&gt;</c> без атрибута,
    /// и NuGet применяет такую группу к любой платформе. Имя, которое NuGet.Frameworks не распознаёт или на котором
    /// бросает, даёт <see cref="NuGetFramework.UnsupportedFramework"/>; исходное имя группа сохраняет отдельно
    /// (<c>FrameworkName</c>), чтобы неизвестные платформы оставались различимы.</para>
    /// <para>Отличается от <see cref="Parse"/>: тот — строгая фабрика <b>целевого</b> TFM запуска и отклоняет
    /// обобщённые платформы; здесь же any, agnostic и неизвестные платформы — легальные состояния метаданных feed.
    /// Это единственное правило разбора TFM из метаданных для Storage, Collector и тестовой инфраструктуры.</para>
    /// </remarks>
    public static NuGetFramework ParseFromFeed(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return NuGetFramework.AnyFramework;
        }

        try
        {
            return NuGetFramework.Parse(name);
        }
        catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or FormatException)
        {
            // Часть невалидных строк NuGet.Frameworks не переводит в Unsupported, а бросает — как и в TryParse.
            return NuGetFramework.UnsupportedFramework;
        }
    }

    /// <summary>
    /// Разбирает значение поля ввода <c>targetFramework</c>: конкретная поддерживаемая платформа (<see cref="Parse"/>)
    /// плюс политика ввода, отсекающая строки, которые NuGet.Frameworks молча читает не так, как ожидает пользователь:
    /// <list type="bullet">
    /// <item>семейство результата — только .NET (<c>.NETCoreApp</c>), .NET Standard или .NET Framework:
    /// «<c>dotnet</c>», «<c>dnxcore50</c>», «<c>aspnet50</c>», «<c>win10</c>» (Windows 1.0) отвергаются;</item>
    /// <item>.NET Framework — только версии от 2.0 до 4.x: «<c>net10</c>», «<c>net11</c>», «<c>net12</c>» читаются как
    /// .NET Framework 1.x и, скорее всего, означают опечатку в «<c>net10.0</c>»;</item>
    /// <item>.NET — только major.minor: «<c>net9999</c>» читается как net9.9.9.9;</item>
    /// <item>цифры записи «<c>net</c>» + цифры и точки не должны теряться и перечитываться: «<c>net472</c>» — это
    /// 4.7.2, «<c>net8</c>» — 8.0, а для .NET запись с несколькими цифрами без точки («<c>net80</c>») неоднозначна —
    /// у .NET Framework те же цифры читаются как major.minor («<c>net45</c>» — 4.5).</item>
    /// </list>
    /// Сообщение об ошибке говорит, во что NuGet прочитал строку.
    /// </summary>
    /// <exception cref="FormatException">Строка не является корректным целевым TFM либо читается NuGet иначе, чем написана.</exception>
    public static NuGetFramework ParseInput(string? text)
    {
        if (!TryParseInput(text, out var framework, out var reason))
        {
            throw new FormatException(reason);
        }

        return framework;
    }

    /// <summary>
    /// Пробует разобрать значение поля ввода <c>targetFramework</c>; <see langword="false"/> для любого значения,
    /// которое отклоняет <see cref="ParseInput"/>. Никогда не бросает.
    /// </summary>
    public static bool TryParseInput([NotNullWhen(true)] string? text, [NotNullWhen(true)] out NuGetFramework? framework)
        => TryParseInput(text, out framework, out _);

    private static bool TryParseInput([NotNullWhen(true)] string? text, [NotNullWhen(true)] out NuGetFramework? framework, [NotNullWhen(false)] out string? reason)
    {
        framework = null;
        if (!TryParse(text, out var parsed))
        {
            reason = $"{DiagnosticText.Quote(text)} — не является корректным целевым TFM (например, net8.0).";
            return false;
        }

        reason = DescribeInputProblem(text!, parsed);
        if (reason is not null)
        {
            return false;
        }

        framework = parsed;
        return true;
    }

    /// <summary>Правила политики ввода; <see langword="null"/>, если строка им удовлетворяет.</summary>
    private static string? DescribeInputProblem(string text, NuGetFramework framework)
    {
        var quoted = DiagnosticText.Quote(text);
        var version = framework.Version;
        var majorMinor = $"{version.Major}.{version.Minor}";

        if (framework.Framework is not (DotNetCoreApp or DotNetStandard or DotNetFramework))
        {
            return $"{quoted} — NuGet читает это как «{framework.DotNetFrameworkName}»; поддерживаются только " +
                $".NET (например, net8.0), .NET Standard (netstandard2.0) и .NET Framework от 2.0 (net472).";
        }

        if (framework.Framework == DotNetFramework && (version < LowestDotNetFramework || version > HighestDotNetFramework))
        {
            // «net10» → .NET Framework 1.0: почти наверняка имелся в виду современный .NET, записанный без точки;
            // «net49» → несуществующая 4.9.
            return $"{quoted} — NuGet читает это как .NET Framework {DescribeVersion(version)}; поддерживаются " +
                $"существующие версии .NET Framework от 2.0 до 4.8.1 (например, net472). Для современного .NET укажите версию через точку, например net10.0.";
        }

        if (framework.Framework == DotNetCoreApp && (version.Build != 0 || version.Revision > 0))
        {
            return $"{quoted} — NuGet читает это как .NET {version}; TFM .NET задаётся парой major.minor (например, net{majorMinor}).";
        }

        var components = InputNumberComponents(text);
        if (components is null)
        {
            return null;
        }

        var actual = new[] { version.Major, version.Minor, version.Build, Math.Max(version.Revision, 0) };
        var isPrefix = components.Length <= actual.Length && components.SequenceEqual(actual.Take(components.Length));
        if (!isPrefix)
        {
            return $"{quoted} — NuGet читает это как {GetCanonicalName(framework)}: цифры записи не совпадают с версией результата.";
        }

        if (framework.Framework == DotNetCoreApp && components.Length > 1 && !HasDotAfterNet(text))
        {
            return $"{quoted} — NuGet читает это как net{majorMinor}; запись «net» с несколькими цифрами без точки " +
                $"неоднозначна (у .NET Framework те же цифры читаются как major.minor: net45 — это 4.5). " +
                $"Укажите версию через точку: net{majorMinor}.";
        }

        return null;
    }

    /// <summary>
    /// Компоненты числа в записи «<c>net</c>» + цифры и точки (до первого иного символа, например «-windows»):
    /// по числам через точку, а без точки — по одной цифре; <see langword="null"/>, если запись иная.
    /// </summary>
    private static int[]? InputNumberComponents(string text)
    {
        const int PrefixLength = 3;
        if (text.Length <= PrefixLength || !text.StartsWith("net", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var end = PrefixLength;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.'))
        {
            end++;
        }

        var number = text[PrefixLength..end];
        if (number.Length == 0 || !char.IsAsciiDigit(number[0]) || !char.IsAsciiDigit(number[^1]))
        {
            return null;
        }

        if (number.IndexOf('.') < 0)
        {
            return [.. number.Select(static c => c - '0')];
        }

        var parts = number.Split('.');
        var components = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out components[i]))
            {
                return null;
            }
        }

        return components;
    }

    private static bool HasDotAfterNet(string text)
    {
        var end = "net".Length;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        return end < text.Length && text[end] == '.';
    }

    /// <summary>Версия без хвостовых нулей: «1.0», «4.9», «4.8.1».</summary>
    private static string DescribeVersion(Version version)
    {
        var text = $"{version.Major}.{version.Minor}";
        if (version.Build > 0 || version.Revision > 0)
        {
            text += $".{version.Build}";
        }

        return version.Revision > 0 ? $"{text}.{version.Revision}" : text;
    }

    /// <summary>
    /// Признак допустимого целевого TFM: конкретная поддерживаемая платформа с ненулевой версией, для которой
    /// NuGet.Frameworks строит каноническое короткое имя. Гарантия для вызывающего кода: тому, что прошло эту
    /// проверку, <see cref="GetCanonicalName"/> не бросает. Политики ввода (<see cref="ParseInput"/>) здесь нет:
    /// она проверяется по исходному тексту.
    /// </summary>
    public static bool IsValid([NotNullWhen(true)] NuGetFramework? framework) =>
        framework is not null
        && !framework.IsUnsupported
        && framework.IsSpecificFramework
        && (framework.Version.Major > 0 || framework.Version.Minor > 0)
        && HasCanonicalName(framework);

    /// <summary>
    /// Каноническое короткое имя TFM: net8.0, netstandard2.0, net472 — для диагностики и отчёта.
    /// </summary>
    /// <exception cref="FrameworkException">
    /// Платформа не прошла <see cref="IsValid"/>: например, portable без профиля, для которого NuGet.Frameworks
    /// не строит короткое имя.
    /// </exception>
    public static string GetCanonicalName(NuGetFramework framework)
    {
        ArgumentNullException.ThrowIfNull(framework);
        return framework.GetShortFolderName();
    }

    /// <summary>
    /// Строит ли NuGet.Frameworks осмысленное короткое имя: не бросает и не содержит маркер «unsupported»
    /// (так библиотека помечает portable-профиль из неизвестных ей платформ).
    /// </summary>
    private static bool HasCanonicalName(NuGetFramework framework)
    {
        try
        {
            return !framework.GetShortFolderName().Contains(UnsupportedMarker, StringComparison.Ordinal);
        }
        catch (FrameworkException)
        {
            return false;
        }
    }
}
