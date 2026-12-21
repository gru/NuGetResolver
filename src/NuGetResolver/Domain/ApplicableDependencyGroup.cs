using System.Collections.Immutable;
using NuGet.Frameworks;

namespace NuGetResolver.Domain;

/// <summary>
/// Dependency group версии, применимая к целевому TFM запуска (ТЗ §9.2, §10.3), — четыре различаемых состояния
/// плюс обычный случай группы с зависимостями.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="Absent"/> — группа отсутствует: метаданные известны, но ни одна группа не совместима
/// с целевым TFM;</item>
/// <item><see cref="Empty"/> — группа пустая: совместимая группа есть и не содержит зависимостей;</item>
/// <item><see cref="Unknown"/> — метаданные зависимостей неизвестны;</item>
/// <item><see cref="NoDependencies"/> — подтверждённое отсутствие зависимостей: метаданные известны и полны,
/// у версии нет ни одной группы ни для какого TFM;</item>
/// <item><see cref="WithDependencies"/> — совместимая группа с зависимостями.</item>
/// </list>
/// <para>Выбор единственной ближайшей совместимой группы по правилам NuGet делает Solver (задача 2); здесь только
/// тип результата. Одновременно все группы одной версии никогда не применяются.</para>
/// </remarks>
public abstract record ApplicableDependencyGroup
{
    private ApplicableDependencyGroup()
    {
    }

    /// <summary>Группа отсутствует: совместимой с целевым TFM группы нет.</summary>
    public sealed record Absent : ApplicableDependencyGroup;

    /// <summary>Группа пустая: есть совместимая группа без зависимостей.</summary>
    public sealed record Empty : ApplicableDependencyGroup
    {
        /// <summary>Создаёт состояние для пустой группы.</summary>
        public Empty(NuGetFramework framework)
        {
            Framework = framework ?? throw new ArgumentNullException(nameof(framework));
        }

        /// <summary>TFM пустой группы.</summary>
        public NuGetFramework Framework { get; }
    }

    /// <summary>Метаданные зависимостей неизвестны — с нормализованной причиной.</summary>
    public sealed record Unknown : ApplicableDependencyGroup
    {
        /// <summary>Создаёт состояние «неизвестно» с причиной.</summary>
        /// <exception cref="ArgumentOutOfRangeException">Неизвестная причина.</exception>
        public Unknown(MetadataUnavailableReason reason, string? detail = null)
        {
            if (!Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(nameof(reason), reason, "Неизвестная причина неизвестности.");
            }

            Reason = reason;
            Detail = detail;
        }

        /// <summary>Нормализованная причина неизвестности.</summary>
        public MetadataUnavailableReason Reason { get; }

        /// <summary>Детали причины — без секретов.</summary>
        public string? Detail { get; }
    }

    /// <summary>Подтверждённое отсутствие зависимостей.</summary>
    public sealed record NoDependencies : ApplicableDependencyGroup;

    /// <summary>Совместимая группа с зависимостями.</summary>
    public sealed record WithDependencies : ApplicableDependencyGroup
    {
        private readonly ImmutableArray<PackageDependency> _dependencies;

        /// <summary>Создаёт состояние для группы с зависимостями.</summary>
        /// <exception cref="ArgumentException">Группа пуста.</exception>
        public WithDependencies(NuGetFramework framework, IEnumerable<PackageDependency> dependencies)
        {
            ArgumentNullException.ThrowIfNull(framework);
            var group = new DependencyGroup(framework, dependencies);
            if (group.IsEmpty)
            {
                throw new ArgumentException(
                    "Для группы без зависимостей используйте ApplicableDependencyGroup.Empty.", nameof(dependencies));
            }

            Framework = framework;
            _dependencies = group.DependenciesArray;
        }

        /// <summary>TFM применимой группы.</summary>
        public NuGetFramework Framework { get; }

        /// <summary>Зависимости применимой группы, упорядоченные по ID.</summary>
        public IReadOnlyList<PackageDependency> Dependencies => _dependencies;

        /// <summary>Равенство по TFM и содержимому зависимостей.</summary>
        public bool Equals(WithDependencies? other) =>
            other is not null
            && Framework.Equals(other.Framework)
            && CollectionEquality.AreEquivalent(_dependencies, other._dependencies);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Framework, CollectionEquality.GetHash(_dependencies));
    }
}
