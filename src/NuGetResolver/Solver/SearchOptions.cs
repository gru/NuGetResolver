namespace NuGetResolver.Solver;

/// <summary>
/// Настройки поиска задачи 3 (ТЗ §10.2, §12: ограничения времени и числа состояний поиска настраиваемы):
/// детерминированные пределы и вводимые часы. Поиск — чистая функция от требований, snapshot и этих настроек:
/// собственных часов у Solver'а нет, поэтому результат не зависит от нагрузки.
/// </summary>
public sealed record SearchOptions
{
    /// <summary>Предел состояний по умолчанию на один вызов поиска.</summary>
    public const int DefaultMaxStates = 20_000;

    /// <summary>
    /// Создаёт настройки.
    /// </summary>
    /// <param name="maxStates">Предел состояний, оценённых естественным разрешением, на вызов; по умолчанию 20 000.</param>
    /// <param name="timeLimit">Предел времени поиска или <see langword="null"/> — без лимита.</param>
    /// <param name="elapsed">Часы: время от старта поиска; вызываются на каждом посещении состояния. Обязаны быть заданы вместе с <paramref name="timeLimit"/>.</param>
    /// <param name="naturalResolution">Пределы естественного разрешения каждого состояния; по умолчанию <see cref="NaturalResolutionOptions"/> без аргументов.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxStates"/> меньше 1 или <paramref name="timeLimit"/> не положителен.</exception>
    /// <exception cref="ArgumentException">Задан <paramref name="timeLimit"/>, а <paramref name="elapsed"/> — нет.</exception>
    public SearchOptions(int maxStates = DefaultMaxStates, TimeSpan? timeLimit = null, Func<TimeSpan>? elapsed = null, NaturalResolutionOptions? naturalResolution = null)
    {
        if (maxStates < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStates), maxStates, "Предел состояний должен быть не меньше 1.");
        }

        if (timeLimit is { } limit && limit <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeLimit), timeLimit, "Предел времени должен быть положительным.");
        }

        if (timeLimit is not null && elapsed is null)
        {
            throw new ArgumentException("При заданном пределе времени нужны часы: задайте elapsed.", nameof(elapsed));
        }

        MaxStates = maxStates;
        TimeLimit = timeLimit;
        Elapsed = elapsed;
        NaturalResolution = naturalResolution ?? new NaturalResolutionOptions();
    }

    /// <summary>Предел состояний, оценённых естественным разрешением, на вызов.</summary>
    public int MaxStates { get; }

    /// <summary>Предел времени поиска или <see langword="null"/> — без лимита времени.</summary>
    public TimeSpan? TimeLimit { get; }

    /// <summary>Часы: время от старта поиска; вызываются на каждом посещении состояния. В тестах — управляемые.</summary>
    public Func<TimeSpan>? Elapsed { get; }

    /// <summary>Пределы естественного разрешения каждого состояния.</summary>
    public NaturalResolutionOptions NaturalResolution { get; }
}

/// <summary>
/// Почему остановился поиск (ТЗ §12). При нескольких причинах называется старшая: <see cref="StateLimit"/>,
/// затем <see cref="TimeLimit"/>, затем <see cref="NaturalResolutionLimit"/>; <see cref="Exhausted"/> — младшая.
/// </summary>
public enum SearchStopReason
{
    /// <summary>Пространство поиска исчерпано (с учётом отсечений по нижней оценке): всё, что не отсечено, исследовано.</summary>
    Exhausted = 0,

    /// <summary>Предел <see cref="SearchOptions.MaxStates"/>: следующее состояние оценивать было бы нельзя.</summary>
    StateLimit = 1,

    /// <summary>Предел <see cref="SearchOptions.TimeLimit"/>: часы поиска достигли лимита.</summary>
    TimeLimit = 2,

    /// <summary>Естественное разрешение хотя бы одного состояния (или проверки удаления pin) остановилось по пределу <see cref="NaturalResolutionOptions"/>.</summary>
    NaturalResolutionLimit = 3,
}

/// <summary>Старшинство причин остановки: <see cref="SearchStopReason.StateLimit"/> &gt; <see cref="SearchStopReason.TimeLimit"/> &gt; <see cref="SearchStopReason.NaturalResolutionLimit"/> &gt; <see cref="SearchStopReason.Exhausted"/>.</summary>
internal static class SearchStopReasons
{
    /// <summary>Старшая из двух причин.</summary>
    public static SearchStopReason Combine(SearchStopReason left, SearchStopReason right) => Rank(left) >= Rank(right) ? left : right;

    private static int Rank(SearchStopReason reason) => reason switch
    {
        SearchStopReason.StateLimit => 3,
        SearchStopReason.TimeLimit => 2,
        SearchStopReason.NaturalResolutionLimit => 1,
        _ => 0,
    };
}

/// <summary>
/// Целочисленная статистика поиска: только то, что не зависит от нагрузки. Эффективные пределы времени и пределы
/// естественного разрешения результат не несёт — их читают из <see cref="SearchOptions"/>.
/// </summary>
/// <param name="StatesEvaluated">Число состояний, оценённых естественным разрешением; не больше <paramref name="MaxStates"/>. Проверки удаления pins не считаются.</param>
/// <param name="ValidFound">Число найденных допустимых состояний (кандидатов в лучшее решение).</param>
/// <param name="MaxStates">Действовавший предел состояний.</param>
public sealed record SearchStatistics(int StatesEvaluated, int ValidFound, int MaxStates);
