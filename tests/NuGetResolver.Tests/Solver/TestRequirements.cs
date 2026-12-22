using NuGetResolver.Domain;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Требования запуска и фиксированные версии для тестов Solver'а: доменная <see cref="Requirements"/> без JSON.
/// </summary>
/// <example>
/// <code>
/// var requirements = TestRequirements.Roots(("A", "*"), ("B", "[3.0.0,4.0.0)"))
///     .Constraints(("C", "[2.10.0,)"))
///     .Build(targetFramework: "net8.0", prerelease: PrereleasePolicy.Allowed);
/// var rootVersions = Fixed.Roots(("A", "1.0.0"), ("B", "3.2.0"));
/// var pins = Fixed.Pins(("C", "2.10.0"));
/// </code>
/// </example>
internal static class TestRequirements
{
    /// <summary>Начинает требования с обязательных пакетов (секция <c>packages</c>): ID и диапазон.</summary>
    public static TestRequirementsBuilder Roots(params (string Id, string Range)[] roots) => new(roots);
}

/// <summary>Строитель требований: roots, constraint-only, стратегия, политика prerelease, целевой TFM.</summary>
internal sealed class TestRequirementsBuilder
{
    private readonly List<(string Id, string Range, string? ConstraintRange)> _roots;
    private readonly List<(string Id, string Range)> _constraints = [];
    private OptimizationStrategy _optimization = OptimizationStrategy.Minimal;

    internal TestRequirementsBuilder((string Id, string Range)[] roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _roots = [.. roots.Select(root => (root.Id, root.Range, (string?)null))];
    }

    /// <summary>Добавляет условные ограничения (секция <c>constraints</c>) для ID, которых нет среди roots.</summary>
    public TestRequirementsBuilder Constraints(params (string Id, string Range)[] constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        _constraints.AddRange(constraints);
        return this;
    }

    /// <summary>Добавляет root второй диапазон — из секции <c>constraints</c> (ID в обеих секциях).</summary>
    public TestRequirementsBuilder WithConstraint(string id, string range)
    {
        var index = _roots.FindIndex(root => string.Equals(root.Id, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            throw new InvalidOperationException($"Root «{id}» не задан: вызовите Roots(…) с этим ID.");
        }

        _roots[index] = (_roots[index].Id, _roots[index].Range, range);
        return this;
    }

    /// <summary>Задаёт стратегию оптимизации (по умолчанию <see cref="OptimizationStrategy.Minimal"/>).</summary>
    public TestRequirementsBuilder Optimization(OptimizationStrategy optimization)
    {
        _optimization = optimization;
        return this;
    }

    /// <summary>
    /// Строит доменные требования. Целевой TFM разбирается политикой ввода (<see cref="TargetFrameworks.ParseInput"/>),
    /// как если бы его написал пользователь; политика prerelease по умолчанию — запрещающая.
    /// </summary>
    public Requirements Build(string targetFramework = "net8.0", PrereleasePolicy prerelease = PrereleasePolicy.Disallowed)
    {
        var roots = _roots.Select(root => new RootRequirement(PackageId.Create(root.Id), PackageVersionRange.Parse(root.Range),
            root.ConstraintRange is null ? null : PackageVersionRange.Parse(root.ConstraintRange)));
        var constraints = _constraints.Select(constraint => new ConditionalConstraint(PackageId.Create(constraint.Id), PackageVersionRange.Parse(constraint.Range)));

        return new Requirements(TargetFrameworks.ParseInput(targetFramework), roots, constraints, _optimization, prerelease);
    }
}

/// <summary>Фиксированные версии: root-версии и pins в виде словарей, которых ждёт Resolver.</summary>
internal static class Fixed
{
    /// <summary>Версии roots: ID → версия.</summary>
    public static IReadOnlyDictionary<PackageId, PackageVersion> Roots(params (string Id, string Version)[] items) => Parse(items);

    /// <summary>Версии pins: ID → версия.</summary>
    public static IReadOnlyDictionary<PackageId, PackageVersion> Pins(params (string Id, string Version)[] items) => Parse(items);

    private static IReadOnlyDictionary<PackageId, PackageVersion> Parse((string Id, string Version)[] items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var result = new Dictionary<PackageId, PackageVersion>();
        foreach (var (id, version) in items)
        {
            if (!result.TryAdd(PackageId.Create(id), PackageVersion.Parse(version)))
            {
                throw new InvalidOperationException($"Версия пакета «{id}» задана более одного раза (ID сравниваются без учёта регистра).");
            }
        }

        return result;
    }
}
