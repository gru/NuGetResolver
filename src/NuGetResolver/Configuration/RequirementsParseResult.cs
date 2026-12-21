using NuGetResolver.Domain;

namespace NuGetResolver.Configuration;

/// <summary>
/// Результат разбора <c>requirements.json</c>: либо доменные <see cref="Requirements"/>, либо непустой список
/// <see cref="InputError"/> со статусом <see cref="SearchStatus.InvalidInput"/>. Одновременно — только одно.
/// </summary>
/// <remarks>
/// Ошибки ввода — не исключения: CLI печатает <see cref="Errors"/> и возвращает статус, не теряя остальные
/// найденные проблемы. При ошибке требования не строятся (<see cref="Requirements"/> — <see langword="null"/>),
/// чтобы частично разобранный ввод не дошёл до поиска.
/// </remarks>
public sealed class RequirementsParseResult
{
    private RequirementsParseResult(Requirements? requirements, IReadOnlyList<InputError> errors)
    {
        Requirements = requirements;
        Errors = errors;
        IsSuccess = requirements is not null;
    }

    internal static RequirementsParseResult Succeeded(Requirements requirements) =>
        new(requirements ?? throw new ArgumentNullException(nameof(requirements)), []);

    internal static RequirementsParseResult Failed(IReadOnlyList<InputError> errors) =>
        errors is null || errors.Count == 0
            ? throw new ArgumentException("Неудачный результат должен содержать хотя бы одну ошибку.", nameof(errors))
            : new(null, errors);

    /// <summary>Ввод корректен и требования построены.</summary>
    public bool IsSuccess { get; }

    /// <summary>Доменные требования или <see langword="null"/> при ошибке.</summary>
    public Requirements? Requirements { get; }

    /// <summary>Ошибки ввода в порядке следования в документе; пусто при успехе.</summary>
    public IReadOnlyList<InputError> Errors { get; }

    /// <summary>Первая ошибка (для краткого вывода) или <see langword="null"/> при успехе.</summary>
    public InputError? FirstError => Errors.Count > 0 ? Errors[0] : null;

    /// <summary>Краткая запись для журнала.</summary>
    public override string ToString() =>
        IsSuccess
            ? "OK"
            : string.Join(Environment.NewLine, Errors.Select(static e => e.ToString()));
}
