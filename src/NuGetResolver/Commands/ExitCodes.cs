using NuGetResolver.Domain;

namespace NuGetResolver.Commands;

/// <summary>
/// Коды выхода CLI (ТЗ §12: «понятные exit codes»; задача 7): статусам поиска соответствуют коды 0–4, ошибке ввода —
/// 5, сбою сбора данных — 6, неподтверждённому restore — 7, непредвиденной ошибке — 8, отмене по Ctrl-C — 130.
/// </summary>
public static class ExitCodes
{
    /// <summary>
    /// Успех: для <c>resolve</c> — <see cref="SearchStatus.Optimal"/>, для <c>collect</c> — все источники доступны и
    /// сбор дошёл до конца, для <c>--help</c> — справка напечатана.
    /// </summary>
    public const int Success = 0;

    /// <summary><see cref="SearchStatus.Feasible"/>: решение найдено, оптимальность не доказана.</summary>
    public const int Feasible = 1;

    /// <summary><see cref="SearchStatus.Unsatisfiable"/>.</summary>
    public const int Unsatisfiable = 2;

    /// <summary><see cref="SearchStatus.IncompleteMetadata"/>.</summary>
    public const int IncompleteMetadata = 3;

    /// <summary><see cref="SearchStatus.SearchLimitReached"/>.</summary>
    public const int SearchLimitReached = 4;

    /// <summary><see cref="SearchStatus.InvalidInput"/>: неверная команда, опция или файл требований.</summary>
    public const int InvalidInput = 5;

    /// <summary>
    /// <see cref="SearchStatus.CollectionFailed"/>: источник недоступен, сбор остановлен по пределу, кеш непригоден —
    /// а для <c>cache verify</c> ещё и повреждённые файлы в открывшемся кеше.
    /// </summary>
    public const int CollectionFailed = 6;

    /// <summary><see cref="SearchStatus.ValidationFailed"/>: стандартный restore не подтвердил решение (команда <c>validate</c>).</summary>
    public const int ValidationFailed = 7;

    /// <summary>Непредвиденная ошибка, в том числе неудачная запись файла результата.</summary>
    public const int UnexpectedError = 8;

    /// <summary>Отмена по Ctrl-C (соглашение оболочек: 128 + номер сигнала SIGINT).</summary>
    public const int Cancelled = 130;

    /// <summary>Код выхода статуса поиска — по одному на каждый статус.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Неизвестный статус.</exception>
    public static int Of(SearchStatus status) => status switch
    {
        SearchStatus.Optimal => Success,
        SearchStatus.Feasible => Feasible,
        SearchStatus.Unsatisfiable => Unsatisfiable,
        SearchStatus.IncompleteMetadata => IncompleteMetadata,
        SearchStatus.SearchLimitReached => SearchLimitReached,
        SearchStatus.InvalidInput => InvalidInput,
        SearchStatus.CollectionFailed => CollectionFailed,
        SearchStatus.ValidationFailed => ValidationFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Неизвестный статус поиска."),
    };
}
