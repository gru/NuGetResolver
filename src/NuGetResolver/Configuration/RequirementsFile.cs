using NuGetResolver.Domain;

namespace NuGetResolver.Configuration;

/// <summary>
/// Тонкая файловая обёртка над <see cref="RequirementsParser"/>: читает файл как байты и передаёт их парсеру.
/// Всё, что относится к формату (включая кодировку и BOM), решает парсер; здесь только чтение файла.
/// </summary>
public static class RequirementsFile
{
    /// <summary>
    /// Читает файл <c>requirements.json</c> и разбирает его. Ошибка чтения (файл не найден, нет доступа,
    /// ошибка ввода-вывода) — тот же результат с <see cref="InputErrorCode.FileReadError"/> и статусом
    /// <see cref="Domain.SearchStatus.InvalidInput"/> (ТЗ §12: ошибка входного файла).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> пуст или содержит только пробелы.</exception>
    public static RequirementsParseResult Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return RequirementsParseResult.Failed(
            [
                new InputError(
                    InputErrorCode.FileReadError,
                    // Путь и текст исключения — внешний ввод: невидимые символы экранируются, как в остальных сообщениях.
                    $"Не удалось прочитать файл требований {DiagnosticText.Quote(path)}: {Describe(exception)}."),
            ]);
        }

        return RequirementsParser.Parse(bytes);
    }

    private static string Describe(Exception exception) => exception switch
    {
        FileNotFoundException => "файл не найден",
        DirectoryNotFoundException => "каталог не найден",
        UnauthorizedAccessException => "нет доступа",
        PathTooLongException => "путь слишком длинный",
        ArgumentException or NotSupportedException => "недопустимый путь",
        _ => $"ошибка ввода-вывода ({DiagnosticText.Escape(exception.Message)})",
    };
}
