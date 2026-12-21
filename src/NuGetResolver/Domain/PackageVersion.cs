using System.Diagnostics.CodeAnalysis;
using NuGet.Versioning;

namespace NuGetResolver.Domain;

/// <summary>
/// Версия пакета — обёртка над <see cref="NuGetVersion"/> (ТЗ §4.2, §10.1).
/// </summary>
/// <remarks>
/// <para>Сравнение и равенство полностью делегируются <see cref="NuGetVersion"/>: правила NuGet
/// (2.10.0 &gt; 2.9.0, 1.0.0-beta &lt; 1.0.0, 2.10.0 = 2.10.0.0, build-metadata не участвует).
/// Строчных сравнений версий в модели нет.</para>
/// <para>Канонический вывод — нормализованная строка без build-metadata и с release-метками в нижнем регистре
/// (<see cref="ToNormalizedString"/>): равные версии печатаются одинаково. <see cref="ToFullString"/> сохраняет
/// build-metadata и исходный регистр меток.</para>
/// </remarks>
public sealed class PackageVersion : IEquatable<PackageVersion>, IComparable<PackageVersion>
{
    private PackageVersion(NuGetVersion value)
    {
        Value = value;
    }

    /// <summary>
    /// Исходная NuGet-версия. Для семантики сравнения используйте методы этого типа, а не строки.
    /// </summary>
    public NuGetVersion Value { get; }

    /// <summary>
    /// Признак prerelease-версии (есть release-метки).
    /// </summary>
    public bool IsPrerelease => Value.IsPrerelease;

    /// <summary>
    /// Парсит версию по правилам NuGet. Строгий ввод: недопустимы пустая строка и пробельные символы по краям
    /// (NuGet прощает краевые пробелы — модель строже, чтобы не принимать ввод с опечатками молча).
    /// </summary>
    /// <exception cref="FormatException">Строка не является версией.</exception>
    public static PackageVersion Parse(string? text)
    {
        if (!TryParse(text, out var version))
        {
            throw new FormatException($"{DiagnosticText.Quote(text)} — не является корректной версией пакета.");
        }

        return version;
    }

    /// <summary>
    /// Пробует парсить версию; <see langword="false"/> для любого недопустимого значения.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out PackageVersion? version)
    {
        version = null;
        if (!HasNoEdgeWhiteSpace(text) || !NuGetVersion.TryParse(text, out var parsed))
        {
            return false;
        }

        version = new PackageVersion(parsed);
        return true;
    }

    /// <summary>
    /// Оборачивает уже созданную <see cref="NuGetVersion"/> (например, полученную из API NuGet).
    /// </summary>
    public static PackageVersion FromNuGetVersion(NuGetVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new PackageVersion(version);
    }

    /// <summary>
    /// Каноническая строка версии: нормализованная форма NuGet без build-metadata и с release-метками
    /// в нижнем регистре — 1.0.0, 1.0.0.5, 1.0.0-beta.1. Равные версии всегда дают одинаковую строку
    /// (NuGet сравнивает метки без учёта регистра). Именно она попадает в props и отчёт.
    /// </summary>
    public string ToNormalizedString()
    {
        var normalized = Value.ToNormalizedString();

        // После первого дефиса в нормализованной строке идут только release-метки (build-metadata здесь нет).
        var labelStart = normalized.IndexOf('-');
        return labelStart < 0 ? normalized : normalized[..labelStart] + normalized[labelStart..].ToLowerInvariant();
    }

    /// <summary>
    /// Полная строка версии с build-metadata и исходным регистром release-меток: 1.0.0-Beta.1+build.5.
    /// Для машинного сравнения версий строки не используются.
    /// </summary>
    public string ToFullString() => Value.ToFullString();

    /// <inheritdoc />
    public bool Equals(PackageVersion? other) => other is not null && Value.Equals(other.Value);

    /// <inheritdoc />
    public int CompareTo(PackageVersion? other) => other is null ? 1 : Value.CompareTo(other.Value);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is PackageVersion other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Value.GetHashCode();

    /// <inheritdoc />
    public override string ToString() => ToNormalizedString();

    public static bool operator ==(PackageVersion? left, PackageVersion? right) => left?.Equals(right) ?? right is null;

    public static bool operator !=(PackageVersion? left, PackageVersion? right) => !(left == right);

    public static bool operator <(PackageVersion? left, PackageVersion? right) => CompareOperands(left, right) < 0;

    public static bool operator >(PackageVersion? left, PackageVersion? right) => CompareOperands(left, right) > 0;

    public static bool operator <=(PackageVersion? left, PackageVersion? right) => CompareOperands(left, right) <= 0;

    public static bool operator >=(PackageVersion? left, PackageVersion? right) => CompareOperands(left, right) >= 0;

    /// <summary>
    /// Общий для строковых фабрик модели критерий строгого ввода: непустая строка без пробельных символов по краям.
    /// </summary>
    internal static bool HasNoEdgeWhiteSpace([NotNullWhen(true)] string? text) =>
        !string.IsNullOrEmpty(text) && !char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(text[^1]);

    private static int CompareOperands(PackageVersion? left, PackageVersion? right)
    {
        if (left is null)
        {
            return right is null ? 0 : -1;
        }

        return left.CompareTo(right);
    }
}
