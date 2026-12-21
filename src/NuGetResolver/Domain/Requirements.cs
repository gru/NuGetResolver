using System.Diagnostics.CodeAnalysis;
using NuGet.Frameworks;

namespace NuGetResolver.Domain;

/// <summary>
/// Обязательный пакет (root, ТЗ §3): ID + диапазон из секции <c>packages</c> и, если тот же ID есть в секции
/// <c>constraints</c>, второй диапазон с происхождением из этой секции.
/// </summary>
/// <remarks>
/// Один ID в обеих секциях — один root с двумя диапазонами. Их пересечение и проверку пустоты выполняет Solver
/// (пустое пересечение для root — ошибка разрешения, а не ошибка ввода), модель только хранит оба диапазона.
/// </remarks>
public sealed record RootRequirement
{
    /// <summary>Создаёт root.</summary>
    public RootRequirement(PackageId id, PackageVersionRange range, PackageVersionRange? constraintRange = null)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Range = range ?? throw new ArgumentNullException(nameof(range));
        ConstraintRange = constraintRange;
    }

    /// <summary>ID пакета.</summary>
    public PackageId Id { get; }

    /// <summary>Диапазон из секции <c>packages</c>.</summary>
    public PackageVersionRange Range { get; }

    /// <summary>Диапазон из секции <c>constraints</c> или <see langword="null"/>, если ID там отсутствует.</summary>
    public PackageVersionRange? ConstraintRange { get; }

    /// <summary>Есть ли для этого root условное ограничение из секции <c>constraints</c>.</summary>
    public bool HasConstraint => ConstraintRange is not null;

    /// <summary>Тот же root с условным ограничением из секции <c>constraints</c>.</summary>
    public RootRequirement WithConstraint(PackageVersionRange constraintRange) =>
        new(Id, Range, constraintRange ?? throw new ArgumentNullException(nameof(constraintRange)));
}

/// <summary>
/// Constraint-only (ТЗ §3, §6.3): условное ограничение из секции <c>constraints</c> для ID, которого нет в
/// секции <c>packages</c>. Не делает пакет корневым: действует только при его достижимости в графе.
/// </summary>
public sealed record ConditionalConstraint
{
    /// <summary>Создаёт условное ограничение.</summary>
    public ConditionalConstraint(PackageId id, PackageVersionRange range)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Range = range ?? throw new ArgumentNullException(nameof(range));
    }

    /// <summary>ID пакета.</summary>
    public PackageId Id { get; }

    /// <summary>Условный диапазон из секции <c>constraints</c>.</summary>
    public PackageVersionRange Range { get; }
}

/// <summary>
/// Требования запуска (ТЗ §4.1): целевой TFM, стратегия, политика prerelease, roots и условные ограничения.
/// </summary>
/// <remarks>
/// <para>Модель не знает о JSON: парсер <c>requirements.json</c> (и будущий DSL) приводит ввод к ней, поэтому
/// все инварианты проверяются здесь: непустой набор roots, уникальные ID после нормализации регистра,
/// отсутствие constraint-only для ID, который уже является root.</para>
/// <para>Списки упорядочены по ID (стабильный порядок) — он же используется при выводе каталога.</para>
/// </remarks>
public sealed class Requirements
{
    private readonly Dictionary<PackageId, RootRequirement> _rootsById;
    private readonly Dictionary<PackageId, ConditionalConstraint> _constraintsById;

    /// <summary>
    /// Создаёт требования.
    /// </summary>
    /// <param name="targetFramework">Целевой TFM — конкретная поддерживаемая платформа.</param>
    /// <param name="roots">Roots; хотя бы один.</param>
    /// <param name="constraints">Constraint-only ограничения; по умолчанию пусто.</param>
    /// <param name="optimization">Стратегия; по умолчанию <see cref="OptimizationStrategy.Minimal"/>.</param>
    /// <param name="prerelease">Политика prerelease; по умолчанию <see cref="PrereleasePolicy.Disallowed"/>.</param>
    /// <exception cref="ArgumentException">Нарушен любой инвариант модели.</exception>
    public Requirements(
        NuGetFramework targetFramework,
        IEnumerable<RootRequirement> roots,
        IEnumerable<ConditionalConstraint>? constraints = null,
        OptimizationStrategy optimization = OptimizationStrategy.Minimal,
        PrereleasePolicy prerelease = PrereleasePolicy.Disallowed)
    {
        ArgumentNullException.ThrowIfNull(roots);

        if (!TargetFrameworks.IsValid(targetFramework))
        {
            throw new ArgumentException(
                $"Целевой TFM должен быть конкретной поддерживаемой платформой (например, net8.0), получено: \"{targetFramework}\".",
                nameof(targetFramework));
        }

        if (!Enum.IsDefined(optimization))
        {
            throw new ArgumentOutOfRangeException(nameof(optimization), optimization, "Неизвестная стратегия оптимизации.");
        }

        if (!Enum.IsDefined(prerelease))
        {
            throw new ArgumentOutOfRangeException(nameof(prerelease), prerelease, "Неизвестная политика prerelease.");
        }

        var rootList = Materialize(roots, nameof(roots));
        if (rootList.Count == 0)
        {
            throw new ArgumentException("Требования должны содержать хотя бы один root.", nameof(roots));
        }

        var constraintList = Materialize(constraints ?? [], nameof(constraints));

        _rootsById = new Dictionary<PackageId, RootRequirement>();
        foreach (var root in rootList)
        {
            if (!_rootsById.TryAdd(root.Id, root))
            {
                throw new ArgumentException(
                    $"Дубликат ID после нормализации регистра: \"{root.Id}\".", nameof(roots));
            }
        }

        _constraintsById = new Dictionary<PackageId, ConditionalConstraint>();
        foreach (var constraint in constraintList)
        {
            if (!_constraintsById.TryAdd(constraint.Id, constraint))
            {
                throw new ArgumentException(
                    $"Дубликат ID после нормализации регистра: \"{constraint.Id}\".", nameof(constraints));
            }

            if (_rootsById.ContainsKey(constraint.Id))
            {
                throw new ArgumentException(
                    $"ID \"{constraint.Id}\" есть и в packages, и в constraints: это один root с двумя диапазонами " +
                    "(RootRequirement.ConstraintRange), а не constraint-only.", nameof(constraints));
            }
        }

        TargetFramework = targetFramework;
        Optimization = optimization;
        Prerelease = prerelease;
        Roots = [.. _rootsById.Values.OrderBy(static r => r.Id)];
        Constraints = [.. _constraintsById.Values.OrderBy(static c => c.Id)];
    }

    /// <summary>Целевой TFM запуска.</summary>
    public NuGetFramework TargetFramework { get; }

    /// <summary>Стратегия оптимизации.</summary>
    public OptimizationStrategy Optimization { get; }

    /// <summary>Политика prerelease.</summary>
    public PrereleasePolicy Prerelease { get; }

    /// <summary>Roots, упорядоченные по ID.</summary>
    public IReadOnlyList<RootRequirement> Roots { get; }

    /// <summary>Constraint-only ограничения, упорядоченные по ID.</summary>
    public IReadOnlyList<ConditionalConstraint> Constraints { get; }

    /// <summary>Является ли ID root.</summary>
    public bool IsRoot(PackageId id) => _rootsById.ContainsKey(id);

    /// <summary>Root с данным ID или <see langword="null"/>.</summary>
    public bool TryGetRoot(PackageId id, [NotNullWhen(true)] out RootRequirement? root) =>
        _rootsById.TryGetValue(id, out root);

    /// <summary>
    /// Условный диапазон из секции <c>constraints</c> для любого ID — root или constraint-only.
    /// </summary>
    public bool TryGetConstraint(PackageId id, [NotNullWhen(true)] out PackageVersionRange? range)
    {
        range = null;
        if (_rootsById.TryGetValue(id, out var root))
        {
            range = root.ConstraintRange;
            return range is not null;
        }

        if (_constraintsById.TryGetValue(id, out var constraint))
        {
            range = constraint.Range;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Все ограничения пользователя на ID с источниками: диапазон root (секция <c>packages</c>), затем условный
    /// диапазон (секция <c>constraints</c>). Для ID без требований — пустой список.
    /// </summary>
    /// <remarks>
    /// Ограничения несут ID в написании файла требований (<see cref="RootRequirement.Id"/>), а не в регистре
    /// запроса: диагностика называет пакет так, как его написал пользователь, независимо от того, каким регистром
    /// ID пришёл из графа.
    /// </remarks>
    public IReadOnlyList<VersionConstraint> GetUserConstraints(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);

        List<VersionConstraint> result = [];
        if (_rootsById.TryGetValue(id, out var root))
        {
            result.Add(new VersionConstraint(root.Id, root.Range, new ConstraintSource.FromRequirements(RequirementsSection.Packages)));

            if (root.ConstraintRange is { } rootConstraintRange)
            {
                result.Add(new VersionConstraint(root.Id, rootConstraintRange, new ConstraintSource.FromRequirements(RequirementsSection.Constraints)));
            }

            return result;
        }

        if (_constraintsById.TryGetValue(id, out var constraint))
        {
            result.Add(new VersionConstraint(constraint.Id, constraint.Range, new ConstraintSource.FromRequirements(RequirementsSection.Constraints)));
        }

        return result;
    }

    /// <summary>
    /// Явно запрошенные prerelease-версии при запрещающей политике (ТЗ §4.1: «диагностироваться,
    /// а не молча игнорироваться») — по всем секциям. Пусто, если нарушений нет.
    /// </summary>
    /// <remarks>
    /// Явно запрошенными считаются диапазоны, в которых нет ни одной стабильной версии: точная prerelease-версия
    /// («[5.0.0-beta]») и диапазон из одних prerelease («[5.0.0-beta,5.0.0)»). Диапазон, допускающий стабильные
    /// версии, — корректный ввод: prerelease-кандидаты из него исключает политика в Solver. Различить два случая
    /// можно по <see cref="PackageVersionRange.ExactVersion"/>.
    /// </remarks>
    public IReadOnlyList<VersionConstraint> GetExplicitPrereleaseViolations()
    {
        if (Prerelease.AllowPrerelease())
        {
            return [];
        }

        var result = new List<VersionConstraint>();
        foreach (var root in Roots)
        {
            if (IsExplicitPrerelease(root.Range))
            {
                result.Add(new VersionConstraint(root.Id, root.Range, new ConstraintSource.FromRequirements(RequirementsSection.Packages)));
            }

            if (root.ConstraintRange is { } constraintRange && IsExplicitPrerelease(constraintRange))
            {
                result.Add(new VersionConstraint(root.Id, constraintRange, new ConstraintSource.FromRequirements(RequirementsSection.Constraints)));
            }
        }

        foreach (var constraint in Constraints)
        {
            if (IsExplicitPrerelease(constraint.Range))
            {
                result.Add(new VersionConstraint(constraint.Id, constraint.Range, new ConstraintSource.FromRequirements(RequirementsSection.Constraints)));
            }
        }

        return result;
    }

    /// <summary>
    /// Диапазон не может быть удовлетворён ни одной стабильной версией: ровно prerelease-версия или диапазон
    /// без стабильных (<see cref="PackageVersionRange.AdmitsAnyStableVersion"/>).
    /// </summary>
    private static bool IsExplicitPrerelease(PackageVersionRange range) =>
        range.ExactVersion is { IsPrerelease: true } || !range.AdmitsAnyStableVersion;

    private static List<T> Materialize<T>(IEnumerable<T> items, string paramName)
    {
        var list = new List<T>();
        foreach (var item in items)
        {
            if (item is null)
            {
                throw new ArgumentException($"Список содержит null.", paramName);
            }

            list.Add(item);
        }

        return list;
    }
}
