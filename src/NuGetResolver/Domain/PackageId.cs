using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace NuGetResolver.Domain;

/// <summary>
/// Идентификатор пакета NuGet (ТЗ §4.1, §10.1).
/// </summary>
/// <remarks>
/// <para>Сравнение, хеш и упорядочение — ординально без учёта регистра (<see cref="StringComparer.OrdinalIgnoreCase"/>),
/// как того требует ТЗ §4.1 («JSON-ключи ID пакетов сравниваются без учёта регистра») и как принято в NuGet;
/// исходный регистр сохраняется в <see cref="Value"/> для вывода в props, отчёт и диагностику.</para>
/// <para>Допустимый ID соответствует синтаксису ID самого NuGet (правило <c>PackageIdValidator</c> из NuGet.Packaging,
/// <c>^\w+([.-]\w+)*$</c>): слова из букв, цифр и «_», разделённые одиночными «.» или «-». Это правило идентификатора,
/// а не файловой системы: ID вне его не существует ни в одном feed (pack его отклоняет), а два написания,
/// различающиеся невидимыми символами, не проходят как разные ID. Ключи путей кеша с защитой от конфликтов регистра
/// строит Storage.</para>
/// </remarks>
public sealed class PackageId : IEquatable<PackageId>, IComparable<PackageId>
{
    private PackageId(string value, string normalized)
    {
        Value = value;
        NormalizedValue = normalized;
    }

    /// <summary>
    /// Идентификатор в исходном регистре — только для вывода.
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// Ключ идентификатора без учёта регистра: тот же текст, каждый символ приведён к верхнему регистру простым
    /// (один к одному) инвариантным отображением. Согласован с <see cref="Equals(PackageId)"/> и
    /// <see cref="GetHashCode"/>: равные ID всегда дают равный ключ, разные — разный (для ASCII — всегда; на
    /// не-ASCII единственное известное расхождение — «ſ» (U+017F), см. тесты). Для словарей в памяти и отчётов.
    /// Не является ключом путей кеша — их строит Storage.
    /// </summary>
    public string NormalizedValue { get; }

    /// <summary>
    /// Создаёт идентификатор. Недопустимое значение — <see cref="FormatException"/>.
    /// </summary>
    public static PackageId Create(string? value)
    {
        if (!IsValid(value))
        {
            throw new FormatException(
                $"Идентификатор пакета должен соответствовать синтаксису NuGet — буквы, цифры и «_», разделённые " +
                $"одиночными «.» или «-» (например, Serilog.Extensions.Logging), получено: {DiagnosticText.Quote(value)}.");
        }

        return new PackageId(value!, Normalize(value!));
    }

    /// <summary>
    /// Пробует создать идентификатор; <see langword="false"/> для любого недопустимого значения.
    /// </summary>
    public static bool TryCreate([NotNullWhen(true)] string? value, [NotNullWhen(true)] out PackageId? id)
    {
        id = null;
        if (!IsValid(value))
        {
            return false;
        }

        id = new PackageId(value!, Normalize(value!));
        return true;
    }

    /// <summary>
    /// Признак допустимого идентификатора по синтаксису NuGet (<c>^\w+([.-]\w+)*$</c>): непустой; состоит из слов
    /// (<c>\w</c> — буквы, цифры, знак подчёркивания, соединительные и комбинирующие знаки), разделённых одиночными
    /// «.» или «-»; не начинается и не заканчивается разделителем, разделители не идут подряд.
    /// </summary>
    public static bool IsValid([NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        // Идёт ли слово: разделитель допустим только внутри, между двумя словами.
        var inWord = false;
        foreach (var c in value)
        {
            if (c is '.' or '-')
            {
                if (!inWord)
                {
                    return false;
                }

                inWord = false;
            }
            else if (IsWordCharacter(c))
            {
                inWord = true;
            }
            else
            {
                return false;
            }
        }

        return inWord;
    }

    /// <summary>Символ класса <c>\w</c> регулярных выражений .NET: <c>[\p{L}\p{Mn}\p{Nd}\p{Pc}]</c>.</summary>
    private static bool IsWordCharacter(char c) =>
        char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.ConnectorPunctuation;

    /// <summary>Простое (один к одному) приведение к верхнему регистру: <c>ß</c> остаётся <c>ß</c>, а не <c>SS</c>.</summary>
    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            builder.Append(Rune.ToUpperInvariant(rune).ToString());
        }

        return builder.ToString();
    }

    /// <inheritdoc />
    public bool Equals(PackageId? other) =>
        other is not null && string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    /// <remarks>Порядок — ординальный без учёта регистра; даёт стабильную сортировку по ID.</remarks>
    public int CompareTo(PackageId? other) =>
        other is null ? 1 : StringComparer.OrdinalIgnoreCase.Compare(Value, other.Value);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is PackageId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Value);

    /// <inheritdoc />
    public override string ToString() => Value;

    public static bool operator ==(PackageId? left, PackageId? right) => left?.Equals(right) ?? right is null;

    public static bool operator !=(PackageId? left, PackageId? right) => !(left == right);

    public static bool operator <(PackageId? left, PackageId? right) => CompareOperands(left, right) < 0;

    public static bool operator >(PackageId? left, PackageId? right) => CompareOperands(left, right) > 0;

    public static bool operator <=(PackageId? left, PackageId? right) => CompareOperands(left, right) <= 0;

    public static bool operator >=(PackageId? left, PackageId? right) => CompareOperands(left, right) >= 0;

    private static int CompareOperands(PackageId? left, PackageId? right)
    {
        if (left is null)
        {
            return right is null ? 0 : -1;
        }

        return left.CompareTo(right);
    }
}
