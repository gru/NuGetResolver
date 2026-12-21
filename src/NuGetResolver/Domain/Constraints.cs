namespace NuGetResolver.Domain;

/// <summary>
/// Секция файла требований, из которой взято ограничение (ТЗ §4.1): <c>packages</c> или <c>constraints</c>.
/// </summary>
public enum RequirementsSection
{
    /// <summary>Обязательные пакеты (roots).</summary>
    Packages = 0,

    /// <summary>Условные ограничения (constraint-only).</summary>
    Constraints = 1,
}

/// <summary>
/// Источник ограничения на версию (ТЗ §10.1): требования пользователя с указанием секции — либо конкретная
/// версия пакета-родителя, чья зависимость предъявила диапазон.
/// </summary>
/// <remarks>
/// Наследники — закрытое множество: <see cref="FromRequirements"/> и <see cref="FromDependency"/>;
/// для диагностики конфликта (ТЗ §12) каждое участвовавшее ограничение знает свой источник.
/// </remarks>
public abstract record ConstraintSource
{
    private ConstraintSource()
    {
    }

    /// <summary>
    /// Ограничение из файла требований — с указанием секции <c>packages</c> или <c>constraints</c>.
    /// </summary>
    public sealed record FromRequirements : ConstraintSource
    {
        /// <summary>Создаёт источник для секции файла требований.</summary>
        public FromRequirements(RequirementsSection section)
        {
            if (!Enum.IsDefined(section))
            {
                throw new ArgumentOutOfRangeException(nameof(section), section, "Неизвестная секция требований.");
            }

            Section = section;
        }

        /// <summary>Секция файла требований.</summary>
        public RequirementsSection Section { get; }
    }

    /// <summary>
    /// Диапазон, предъявленный зависимостью конкретной версии пакета-родителя в конкретном feed. Родитель
    /// задаётся с feed: одна и та же версия в двух feeds может иметь разные метаданные (ТЗ §9.4 п. 5),
    /// и диагностика конфликта должна назвать, из какого feed пришёл диапазон.
    /// </summary>
    public sealed record FromDependency : ConstraintSource
    {
        /// <summary>Создаёт источник «зависимость родителя <paramref name="parent"/>».</summary>
        public FromDependency(SourcedPackageIdentity parent)
        {
            Parent = parent ?? throw new ArgumentNullException(nameof(parent));
        }

        /// <summary>Версия пакета-родителя и feed, из которого взяты метаданные зависимости.</summary>
        public SourcedPackageIdentity Parent { get; }
    }
}

/// <summary>
/// Активное ограничение на версию пакета (ТЗ §10.1): целевой ID + диапазон + источник.
/// </summary>
/// <remarks>
/// Используется и для требований пользователя, и для рёбер графа: так диагностика конфликта называет источник
/// каждого диапазона.
/// </remarks>
public sealed record VersionConstraint
{
    /// <summary>Создаёт ограничение.</summary>
    public VersionConstraint(PackageId targetId, PackageVersionRange range, ConstraintSource source)
    {
        TargetId = targetId ?? throw new ArgumentNullException(nameof(targetId));
        Range = range ?? throw new ArgumentNullException(nameof(range));
        Source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>ID пакета, к которому относится диапазон.</summary>
    public PackageId TargetId { get; }

    /// <summary>Диапазон версий.</summary>
    public PackageVersionRange Range { get; }

    /// <summary>Откуда взято ограничение.</summary>
    public ConstraintSource Source { get; }
}
