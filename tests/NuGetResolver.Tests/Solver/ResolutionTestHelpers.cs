using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Помощники тестов Solver'а: resolver для сценария, разрешение одной строкой, компактные ожидания для графа и
/// активных ограничений. Ожидания записываются в терминах ТЗ — «ID версия», «ID диапазон — источник», — а не
/// внутреннего устройства результата.
/// </summary>
internal static class ResolutionTestHelpers
{
    /// <summary>Целевой TFM сценариев по умолчанию.</summary>
    public static readonly NuGetFramework Net8 = NuGetFramework.Parse("net8.0");

    /// <summary>Resolver для TFM net8.0 и запрещающей политики prerelease, если не задано иное.</summary>
    public static NaturalResolver Resolver(
        InMemorySnapshot snapshot,
        PrereleasePolicy policy = PrereleasePolicy.Disallowed,
        NaturalResolutionOptions? options = null,
        string targetFramework = "net8.0") =>
        new(snapshot, NuGetFramework.Parse(targetFramework), policy, options);

    /// <summary>Естественное разрешение для TFM net8.0 без pins (или с pins) — как в типичном сценарии.</summary>
    public static ResolutionResult Resolve(
        InMemorySnapshot snapshot,
        Requirements requirements,
        IReadOnlyDictionary<PackageId, PackageVersion> roots,
        IReadOnlyDictionary<PackageId, PackageVersion>? pins = null,
        PrereleasePolicy policy = PrereleasePolicy.Disallowed,
        NaturalResolutionOptions? options = null) =>
        Resolver(snapshot, policy, options).Resolve(requirements, roots, pins);

    /// <summary>
    /// Версии пакетов графа «ID версия» в порядке графа (по ID). Без графа — исключение: утверждение о графе
    /// имеет смысл только после исхода «граф найден».
    /// </summary>
    public static (string Id, string Version)[] Assignments(ResolutionResult result) =>
        result.Graph is null
            ? throw new InvalidOperationException($"У результата нет графа (исход {result.Outcome.GetType().Name}): утверждение о графе бессмысленно.")
            : [.. result.Graph.Packages.Select(static package => (package.Id.Value, package.Version.ToString()))];

    /// <summary>ID пакетов графа в исходном регистре, в порядке графа (по ID).</summary>
    public static string[] Ids(ResolutionResult result) =>
        result.Graph is null
            ? throw new InvalidOperationException($"У результата нет графа (исход {result.Outcome.GetType().Name}): утверждение о графе бессмысленно.")
            : [.. result.Graph.Packages.Select(static package => package.Id.Value)];

    /// <summary>Циклы полученного графа: ID членов по порядку следования рёбер (принятый цикл компоненты, петли и вложенные отклоняемые циклы).</summary>
    public static string[][] Cycles(ResolutionResult result) =>
        [.. result.DependencyCycles.Select(cycle => cycle.Select(static id => id.Value).ToArray())];

    /// <summary>Число узлов графа с данным ID (равенство без учёта регистра).</summary>
    public static int NodeCount(ResolutionResult result, string id) =>
        result.Graph?.Packages.Count(package => package.Id.Equals(Id(id))) ?? 0;

    /// <summary>
    /// Рёбра, действующие на ID: «целевой ID, диапазон, родитель, версия родителя, feed» — источник каждого
    /// диапазона зависимостей, как в примере диагностики ТЗ §12.
    /// </summary>
    public static (string Target, string Range, string Parent, string ParentVersion, string Feed)[] Edges(ResolutionResult result, string id) =>
        [.. result.ActiveConstraints
            .Where(constraint => constraint.TargetId.Equals(Id(id)))
            .OfType<ActiveConstraint.Dependency>()
            .Select(static constraint => constraint.Constraint)
            .Select(static constraint => FromEdge(constraint))];

    /// <summary>Пользовательские диапазоны на ID: «диапазон, секция файла требований».</summary>
    public static (string Range, RequirementsSection Section)[] UserRanges(ResolutionResult result, string id) =>
        [.. result.ActiveConstraints
            .Where(constraint => constraint.TargetId.Equals(Id(id)))
            .OfType<ActiveConstraint.User>()
            .Select(static constraint => (constraint.Range.ToString(), ((ConstraintSource.FromRequirements)constraint.Constraint.Source).Section))];

    /// <summary>Фиксации на ID: «версия, вид» (root или pin).</summary>
    public static (string Version, FixedVersionKind Kind)[] Fixations(ResolutionResult result, string id) =>
        [.. result.ActiveConstraints
            .Where(constraint => constraint.TargetId.Equals(Id(id)))
            .OfType<ActiveConstraint.Fixation>()
            .Select(static constraint => (constraint.Version.ToString(), constraint.Kind))];

    private static (string Target, string Range, string Parent, string ParentVersion, string Feed) FromEdge(VersionConstraint constraint)
    {
        var parent = ((ConstraintSource.FromDependency)constraint.Source).Parent;
        return (constraint.TargetId.Value, constraint.Range.ToString(), parent.Id.Value, parent.Version.ToString(), parent.Source.Name);
    }

    public static PackageId Id(string id) => PackageId.Create(id);

    public static PackageVersion Version(string version) => PackageVersion.Parse(version);

    public static PackageVersionRange Range(string range) => PackageVersionRange.Parse(range);
}
