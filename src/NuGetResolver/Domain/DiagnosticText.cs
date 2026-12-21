using System.Globalization;
using System.Text;

namespace NuGetResolver.Domain;

/// <summary>
/// Вставка текста из внешнего ввода (ID, диапазоны, TFM, ключи JSON) в диагностические сообщения.
/// </summary>
/// <remarks>
/// <para>Причина отказа часто и есть невидимый символ: если сообщение печатает значение «как есть», человек видит
/// корректно выглядящие «AB» или «net8.0» и не понимает, почему ввод отклонён. Хуже того — ESC и другие
/// управляющие символы попадают сырыми байтами в терминал и лог, когда CLI печатает диагностику, а невидимые
/// format-символы (U+200B, U+FEFF, U+202E) меняют вид остального текста.</para>
/// <para>Поэтому такие символы экранируются в стиле JSON: <c>\"</c>, <c>\\</c>, <c>\n</c>, <c>\r</c>, <c>\t</c> и
/// <c>\uXXXX</c> для остальных невидимых — управляющих (включая DEL и C1), format-символов и пробельных, кроме
/// обычного пробела. Прочий текст передаётся без изменений.</para>
/// </remarks>
internal static class DiagnosticText
{
    /// <summary>Значение в кавычках, экранированное для диагностического сообщения; <see langword="null"/> — <c>""</c>.</summary>
    public static string Quote(string? value) => $"\"{Escape(value)}\"";

    /// <summary>
    /// Экранирует кавычку, обратную косую черту и невидимые символы (<see cref="IsInvisible"/>); текст без таких
    /// символов возвращается как есть.
    /// </summary>
    public static string Escape(string? value)
    {
        if (value is null || !NeedsEscaping(value.AsSpan()))
        {
            return value ?? string.Empty;
        }

        var builder = new StringBuilder(value.Length + 8);
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (IsInvisible(character))
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Символ, который нельзя печатать в сообщении «как есть»: управляющий, format-символ (категория Unicode
    /// <c>Cf</c> — U+200B, U+FEFF, U+202E, U+00AD) или пробельный, кроме обычного пробела (NBSP, разделители
    /// строк U+2028/U+2029). Табуляция и переводы строки — тоже, но для них есть короткие записи.
    /// </summary>
    internal static bool IsInvisible(char character) =>
        char.IsControl(character)
        || char.GetUnicodeCategory(character) == UnicodeCategory.Format
        || (character != ' ' && char.IsWhiteSpace(character));

    private static bool NeedsEscaping(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (character is '"' or '\\' || IsInvisible(character))
            {
                return true;
            }
        }

        return false;
    }
}
