using System.Collections.Immutable;
using NuGet.Frameworks;

namespace NuGetResolver.Domain;

/// <summary>
/// Зависимость пакета (ТЗ §10.1): ID целевого пакета + диапазон версий + группа TFM, в которой она объявлена.
/// </summary>
public sealed record PackageDependency
{
    /// <summary>Создаёт зависимость.</summary>
    public PackageDependency(PackageId id, PackageVersionRange range, NuGetFramework framework)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Range = range ?? throw new ArgumentNullException(nameof(range));
        Framework = framework ?? throw new ArgumentNullException(nameof(framework));
    }

    /// <summary>ID пакета, на который ссылаются.</summary>
    public PackageId Id { get; }

    /// <summary>Диапазон версий зависимости.</summary>
    public PackageVersionRange Range { get; }

    /// <summary>TFM dependency group, в которой объявлена зависимость.</summary>
    public NuGetFramework Framework { get; }

    /// <summary>Каноническая запись «ID диапазон».</summary>
    public override string ToString() => $"{Id} {Range}";
}

/// <summary>
/// Dependency group одной версии пакета для одного TFM (ТЗ §9.2): все зависимости объявлены для <see cref="Framework"/>.
/// </summary>
/// <remarks>
/// <para>Пустая группа (<see cref="IsEmpty"/>) — отдельное состояние: группа для TFM существует и не содержит
/// зависимостей. Зависимости внутри группы имеют уникальные ID (после нормализации регистра) и упорядочены по ID.
/// Равенство — по содержимому.</para>
/// <para>Реализует <see cref="IFrameworkSpecific"/>, поэтому выбор ближайшей совместимой группы делается
/// средствами NuGet (<c>GetNearest</c>), а не собственным перебором.</para>
/// </remarks>
public sealed record DependencyGroup : IFrameworkSpecific
{
    private readonly ImmutableArray<PackageDependency> _dependencies;

    /// <summary>Создаёт группу.</summary>
    /// <param name="framework">TFM группы.</param>
    /// <param name="dependencies">Зависимости, объявленные для этого TFM.</param>
    /// <param name="frameworkName">
    /// Исходное имя TFM, полученное от feed (например «net8.0»). По умолчанию — каноническое короткое имя.
    /// Сохраняется, чтобы группы для платформ, неизвестных NuGet.Frameworks (оба парсятся в один
    /// <c>Unsupported</c>), оставались различимы.
    /// </param>
    /// <exception cref="ArgumentException">
    /// Зависимость объявлена для другого TFM, ID зависимостей дублируются или имя TFM пусто.
    /// </exception>
    public DependencyGroup(
        NuGetFramework framework,
        IEnumerable<PackageDependency> dependencies,
        string? frameworkName = null)
    {
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(dependencies);

        if (frameworkName is not null && string.IsNullOrWhiteSpace(frameworkName))
        {
            throw new ArgumentException("Имя TFM группы должно быть непустой строкой.", nameof(frameworkName));
        }

        var seen = new HashSet<PackageId>();
        var list = new List<PackageDependency>();
        foreach (var dependency in dependencies)
        {
            if (dependency is null)
            {
                throw new ArgumentException("Группа содержит null-зависимость.", nameof(dependencies));
            }

            if (!dependency.Framework.Equals(framework))
            {
                throw new ArgumentException(
                    $"Зависимость {dependency} объявлена для TFM {dependency.Framework}, а группа — {framework}.",
                    nameof(dependencies));
            }

            if (!seen.Add(dependency.Id))
            {
                throw new ArgumentException(
                    $"Зависимость с ID \"{dependency.Id}\" встречается в группе {framework} более одного раза.",
                    nameof(dependencies));
            }

            list.Add(dependency);
        }

        Framework = framework;
        FrameworkName = frameworkName ?? TargetFrameworks.GetCanonicalName(framework);
        _dependencies = [.. list.OrderBy(static d => d.Id)];
    }

    /// <summary>TFM группы.</summary>
    public NuGetFramework Framework { get; }

    /// <inheritdoc />
    NuGetFramework IFrameworkSpecific.TargetFramework => Framework;

    /// <summary>Исходное имя TFM группы, полученное от feed, либо каноническое короткое имя.</summary>
    public string FrameworkName { get; }

    /// <summary>Зависимости группы, упорядоченные по ID.</summary>
    public IReadOnlyList<PackageDependency> Dependencies => _dependencies;

    /// <summary>Тот же список в виде массива — для записей, включающих группу.</summary>
    internal ImmutableArray<PackageDependency> DependenciesArray => _dependencies;

    /// <summary>Равенство по TFM, имени TFM и содержимому зависимостей.</summary>
    public bool Equals(DependencyGroup? other) =>
        other is not null
        && Framework.Equals(other.Framework)
        && string.Equals(FrameworkName, other.FrameworkName, StringComparison.Ordinal)
        && CollectionEquality.AreEquivalent(_dependencies, other._dependencies);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(Framework, FrameworkName, CollectionEquality.GetHash(_dependencies));

    /// <summary>Группа существует, но не содержит зависимостей.</summary>
    public bool IsEmpty => _dependencies.IsEmpty;

    /// <summary>Каноническая запись группы.</summary>
    public override string ToString() => $"{FrameworkName}: {_dependencies.Length}";
}

/// <summary>
/// Dependency groups одной версии пакета по всем TFM (ТЗ §9.2, §9.1: хранятся для всех TFM, не только текущего
/// запуска).
/// </summary>
/// <remarks>
/// Различаются неизвестные метаданные (<see cref="Unknown"/>) и известные (<see cref="Known"/>); внутри известных
/// пустой список групп — подтверждённое отсутствие зависимостей, а непустой — обычные группы, среди которых для
/// целевого TFM может не оказаться подходящей. Четыре различаемых состояния относительно целевого TFM
/// закрепляет <see cref="ApplicableDependencyGroup"/>. Равенство — по содержимому.
/// </remarks>
public abstract record DependencyGroupSet
{
    private DependencyGroupSet()
    {
    }

    /// <summary>
    /// Метаданные зависимостей известны: полный список групп версии по всем TFM.
    /// </summary>
    public sealed record Known : DependencyGroupSet
    {
        private readonly ImmutableArray<DependencyGroup> _groups;

        /// <summary>
        /// Создаёт известный набор групп; одна группа на TFM (для платформ, неизвестных NuGet.Frameworks, —
        /// одна группа на исходное имя TFM).
        /// </summary>
        /// <exception cref="ArgumentException">Для одного TFM задано более одной группы.</exception>
        public Known(IEnumerable<DependencyGroup> groups)
        {
            ArgumentNullException.ThrowIfNull(groups);

            var seenFrameworks = new HashSet<NuGetFramework>();
            var seenUnsupportedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<DependencyGroup>();
            foreach (var group in groups)
            {
                if (group is null)
                {
                    throw new ArgumentException("Набор групп содержит null.", nameof(groups));
                }

                // Известные NuGet.Frameworks платформы различаются по TFM; все неизвестные парсятся
                // в один Unsupported, поэтому различаются по исходному имени TFM.
                var isDuplicate = group.Framework.IsUnsupported
                    ? !seenUnsupportedNames.Add(group.FrameworkName)
                    : !seenFrameworks.Add(group.Framework);
                if (isDuplicate)
                {
                    throw new ArgumentException(
                        $"Для TFM {group.FrameworkName} задано более одной dependency group.", nameof(groups));
                }

                list.Add(group);
            }

            // NuGetFrameworkSorter даёт детерминированный (хотя и не «осмысленный») порядок разных платформ.
            _groups =
            [
                .. list
                    .OrderBy(static g => g.Framework, NuGetFrameworkSorter.Instance)
                    .ThenBy(static g => g.FrameworkName, StringComparer.Ordinal),
            ];
        }

        /// <summary>Группы версии по всем TFM, в детерминированном порядке.</summary>
        public IReadOnlyList<DependencyGroup> Groups => _groups;

        /// <summary>
        /// Подтверждённое отсутствие зависимостей: групп нет вообще (метаданные известны и полны).
        /// </summary>
        public bool HasNoDependencies => _groups.IsEmpty;

        /// <summary>Равенство по содержимому групп.</summary>
        public bool Equals(Known? other) =>
            other is not null && CollectionEquality.AreEquivalent(_groups, other._groups);

        /// <inheritdoc />
        public override int GetHashCode() => CollectionEquality.GetHash(_groups);
    }

    /// <summary>
    /// Метаданные зависимостей неизвестны — с нормализованной причиной (не собраны, повреждены, источник недоступен).
    /// </summary>
    public sealed record Unknown : DependencyGroupSet
    {
        /// <summary>Создаёт состояние «неизвестно» с причиной.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Неизвестная причина.</exception>
        public Unknown(MetadataUnavailableReason reason, string? detail = null)
        {
            if (!Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(nameof(reason), reason, "Неизвестная причина неизвестных метаданных.");
            }

            Reason = reason;
            Detail = detail;
        }

        /// <summary>Нормализованная причина, по которой метаданные неизвестны.</summary>
        public MetadataUnavailableReason Reason { get; }

        /// <summary>Детали причины — без секретов.</summary>
        public string? Detail { get; }
    }

    /// <summary>Подтверждённое отсутствие зависимостей: метаданные известны, групп нет.</summary>
    public static DependencyGroupSet NoDependencies() => new Known([]);

    /// <summary>Известный набор групп.</summary>
    public static DependencyGroupSet FromGroups(IEnumerable<DependencyGroup> groups) => new Known(groups);
}
