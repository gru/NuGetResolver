using NuGetResolver.Domain;

namespace NuGetResolver.Configuration;

/// <summary>
/// Одна ошибка входного файла (ТЗ §12: <see cref="SearchStatus.InvalidInput"/>): машинный код, понятное сообщение
/// и место проблемы в JSON — путь (например, <c>$.packages["PackageA"]</c>), строка и колонка.
/// </summary>
/// <remarks>
/// Строка и колонка отсчитываются с единицы по символам документа; <see langword="null"/>, когда место неизвестно
/// (поле отсутствует — указывается только путь) или ошибка не привязана к позиции (файл не прочитан).
/// </remarks>
public sealed record InputError
{
    /// <summary>Создаёт ошибку ввода.</summary>
    /// <param name="code">Код ошибки.</param>
    /// <param name="message">Текст для человека — по-русски, без секретов.</param>
    /// <param name="path">Путь к проблемному месту в JSON (<c>$</c> — корень) или <see langword="null"/>.</param>
    /// <param name="lineNumber">Номер строки с единицы или <see langword="null"/>.</param>
    /// <param name="linePosition">Колонка с единицы (в символах) или <see langword="null"/>.</param>
    /// <exception cref="ArgumentException">Пустое сообщение или неизвестный код.</exception>
    public InputError(
        InputErrorCode code,
        string message,
        string? path = null,
        int? lineNumber = null,
        int? linePosition = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        if (!Enum.IsDefined(code))
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, "Неизвестный код ошибки ввода.");
        }

        if (lineNumber is { } line && line < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(lineNumber), lineNumber, "Номер строки отсчитывается с единицы.");
        }

        if (linePosition is { } column && column < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(linePosition), linePosition, "Колонка отсчитывается с единицы.");
        }

        Code = code;
        Message = message;
        Path = path;
        LineNumber = lineNumber;
        LinePosition = linePosition;
    }

    /// <summary>Статус, который эта ошибка даёт запуску — всегда <see cref="SearchStatus.InvalidInput"/>.</summary>
    public SearchStatus Status => SearchStatus.InvalidInput;

    /// <summary>Код ошибки — для машины.</summary>
    public InputErrorCode Code { get; }

    /// <summary>Текст ошибки — для человека.</summary>
    public string Message { get; }

    /// <summary>Путь к проблемному месту в JSON или <see langword="null"/>.</summary>
    public string? Path { get; }

    /// <summary>Номер строки с единицы или <see langword="null"/>.</summary>
    public int? LineNumber { get; }

    /// <summary>Колонка с единицы (в символах) или <see langword="null"/>.</summary>
    public int? LinePosition { get; }

    /// <summary>Краткая запись для журнала и CLI: место и сообщение.</summary>
    public override string ToString()
    {
        var place = Path;
        if (LineNumber is { } line)
        {
            var position = LinePosition is { } column ? $"строка {line}, колонка {column}" : $"строка {line}";
            place = place is null ? position : $"{place} ({position})";
        }

        return place is null ? Message : $"{place}: {Message}";
    }
}
