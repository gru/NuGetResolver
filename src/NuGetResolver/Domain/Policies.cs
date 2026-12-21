namespace NuGetResolver.Domain;

/// <summary>
/// Политика prerelease-версий (ключ ввода <c>allowPrerelease</c>, по умолчанию <see langword="false"/>,
/// то есть <see cref="Disallowed"/>).
/// </summary>
/// <remarks>
/// Принадлежность диапазону (<see cref="PackageVersionRange.Satisfies(PackageVersion)"/>) prerelease не исключает —
/// это отдельная политика. При <see cref="Allowed"/> prerelease становятся кандидатами для root-диапазонов
/// (<see cref="PackageVersionRange.SatisfiesAsRoot"/> — достаточно одной политики) и для диапазонов зависимостей
/// с prerelease-границей (<see cref="PackageVersionRange.SatisfiesAsDependency"/> — так же, как решает restore).
/// Явно запрошенная версия, нарушающая политику, диагностируется, а не пропускается молча.
/// </remarks>
public enum PrereleasePolicy
{
    /// <summary>Prerelease-версии никогда не выбираются (по умолчанию).</summary>
    Disallowed = 0,

    /// <summary>
    /// Prerelease-версии выбираются: для root — по одной политике, для зависимостей — только в диапазонах
    /// с prerelease-границей, по правилу NuGet.
    /// </summary>
    Allowed = 1,
}

/// <summary>
/// Операции политики prerelease.
/// </summary>
public static class PrereleasePolicyExtensions
{
    /// <summary>
    /// Допускает ли политика prerelease-версию саму по себе (без учёта диапазона): при
    /// <see cref="PrereleasePolicy.Disallowed"/> prerelease-версии недопустимы. Для проверки кандидата
    /// используйте <see cref="PackageVersionRange.SatisfiesAsRoot"/> или
    /// <see cref="PackageVersionRange.SatisfiesAsDependency"/>.
    /// </summary>
    public static bool Allows(this PrereleasePolicy policy, PackageVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return policy == PrereleasePolicy.Allowed || !version.IsPrerelease;
    }

    /// <summary>
    /// Значение ключа ввода <c>allowPrerelease</c>.
    /// </summary>
    public static bool AllowPrerelease(this PrereleasePolicy policy) => policy == PrereleasePolicy.Allowed;
}

/// <summary>
/// Стратегия оптимизации (ключ ввода <c>optimization</c>, ТЗ §7): <see cref="Minimal"/> — минимум дополнительных
/// pins, затем свежесть roots; <see cref="Latest"/> — свежесть roots, затем минимум pins.
/// </summary>
public enum OptimizationStrategy
{
    /// <summary>Меньше pins → свежее roots → ниже версии pins (по умолчанию).</summary>
    Minimal = 0,

    /// <summary>Свежее roots → меньше pins → ниже версии pins.</summary>
    Latest = 1,
}
