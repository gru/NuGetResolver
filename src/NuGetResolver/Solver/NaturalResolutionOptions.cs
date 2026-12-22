namespace NuGetResolver.Solver;

/// <summary>
/// Настройки естественного разрешения: детерминированные предохранители обеих фаз (ТЗ §12 — ограничения числа
/// состояний поиска настраиваемы). Не время: часов в Solver'е нет, поэтому результат не зависит от нагрузки.
/// </summary>
public sealed record NaturalResolutionOptions
{
    /// <summary>
    /// Создаёт настройки.
    /// </summary>
    /// <param name="maxIterations">Предел применений шага синхронной итерации; по умолчанию 1000.</param>
    /// <param name="maxFixedPointProbes">Предел локальных проверок точного поиска неподвижной точки; по умолчанию 100000.</param>
    /// <exception cref="ArgumentOutOfRangeException">Лимит меньше единицы.</exception>
    public NaturalResolutionOptions(int maxIterations = 1000, int maxFixedPointProbes = 100000)
    {
        if (maxIterations < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxIterations), maxIterations, "Предел итераций должен быть не меньше 1.");
        }

        if (maxFixedPointProbes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFixedPointProbes), maxFixedPointProbes, "Предел проб должен быть не меньше 1.");
        }

        MaxIterations = maxIterations;
        MaxFixedPointProbes = maxFixedPointProbes;
    }

    /// <summary>Предел применений шага синхронной итерации (фаза 1).</summary>
    public int MaxIterations { get; }

    /// <summary>Предел локальных проверок точного поиска неподвижной точки (фаза 2).</summary>
    public int MaxFixedPointProbes { get; }
}
