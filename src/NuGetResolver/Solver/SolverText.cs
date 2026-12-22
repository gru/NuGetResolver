using System.Globalization;
using System.Text;
using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Тексты диагностики Solver'а (ТЗ §12, задача 2 п. 7): по-русски, структура примера §12 — участвующие диапазоны
/// с источником каждого, вывод, затронутые roots и целевой TFM. Диапазоны печатаются канонической записью
/// <see cref="PackageVersionRange.ToString"/>, версии — нормированной; строковых сравнений версий здесь нет.
/// </summary>
internal static class SolverText
{
    /// <summary>Каноническое короткое имя целевого TFM (net8.0).</summary>
    public static string Tfm(NuGetFramework target) => TargetFrameworks.GetCanonicalName(target);

    /// <summary>Источник ограничения: секция requirements.json либо конкретная версия родителя в feed.</summary>
    public static string DescribeSource(ConstraintSource source) => source switch
    {
        ConstraintSource.FromRequirements requirements => $"requirements.json ({Section(requirements.Section)})",
        ConstraintSource.FromDependency dependency => $"зависимость {dependency.Parent.Id} {dependency.Parent.Version} ({dependency.Parent.Source.Name})",
        _ => "неизвестный источник",
    };

    /// <summary>Источники через запятую по именам.</summary>
    public static string DescribeSources(IEnumerable<PackageSource> sources) =>
        string.Join(", ", sources.Select(static source => source.Name));

    /// <summary>Имя секции файла требований — как в JSON.</summary>
    public static string Section(RequirementsSection section) => section == RequirementsSection.Packages ? "packages" : "constraints";

    /// <summary>Строка «ID диапазон — источник» — как в примере §12.</summary>
    public static string ConstraintLine(VersionConstraint constraint) =>
        $"{constraint.TargetId} {constraint.Range} — {DescribeSource(constraint.Source)}";

    /// <summary>Перечисление TFM через запятую по коротким именам, в ординальном порядке.</summary>
    public static string FrameworkList(IEnumerable<NuGetFramework> frameworks) =>
        string.Join(", ", frameworks.Select(static framework => framework.GetShortFolderName()).Order(StringComparer.Ordinal));

    /// <summary>Запись результата проверки скачиваемости: статус, причина, HTTP-статус, попытки.</summary>
    public static string AvailabilityText(DownloadAvailability availability) =>
        $"{availability.Status}/{availability.Reason}"
        + (availability.HttpStatus is int status ? $", HTTP {status.ToString(CultureInfo.InvariantCulture)}" : string.Empty)
        + $", попыток: {availability.Attempts.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Порядок сортировки диагностик: серьёзность по убыванию, затем код, пакет, версия, feed, текст.</summary>
    public static int Compare(Diagnostic left, Diagnostic right)
    {
        var bySeverity = ((int)right.Severity).CompareTo((int)left.Severity);
        if (bySeverity != 0)
        {
            return bySeverity;
        }

        var byCode = left.Code.CompareTo(right.Code);
        if (byCode != 0)
        {
            return byCode;
        }

        var byPackage = Comparer<PackageId>.Default.Compare(left.Package, right.Package);
        if (byPackage != 0)
        {
            return byPackage;
        }

        var byVersion = Comparer<PackageVersion>.Default.Compare(left.Version?.Version, right.Version?.Version);
        if (byVersion != 0)
        {
            return byVersion;
        }

        var bySource = string.Compare(left.Source?.Name, right.Source?.Name, StringComparison.Ordinal);
        if (bySource != 0)
        {
            return bySource;
        }

        // Полный порядок: совпадающие адреса различаются деталями, записью доступности и ограничениями.
        var byMessage = string.Compare(left.Message, right.Message, StringComparison.Ordinal);
        if (byMessage != 0)
        {
            return byMessage;
        }

        var byDetail = string.Compare(left.Detail, right.Detail, StringComparison.Ordinal);
        if (byDetail != 0)
        {
            return byDetail;
        }

        var byAvailability = string.Compare(left.Availability?.ToString(), right.Availability?.ToString(), StringComparison.Ordinal);
        return byAvailability != 0 ? byAvailability : string.Compare(Describe(left.Constraints), Describe(right.Constraints), StringComparison.Ordinal);

        static string Describe(IEnumerable<VersionConstraint> constraints) => string.Join(" | ", constraints);
    }

    /// <summary>
    /// Полное сообщение конфликта по структуре §12: по строке на каждое участвующее ограничение; строка вывода,
    /// где вывод и фиксации участвующих родителей соединены через «; »; затронутые roots; итог для TFM.
    /// </summary>
    /// <param name="target">Целевой TFM.</param>
    /// <param name="verdict">Вывод: «Пересечение диапазонов пусто» либо «В диапазоне … нет подходящей версии: причина».</param>
    /// <param name="constraints">Участвующие ограничения с источниками, в порядке вывода.</param>
    /// <param name="fixedParents">Участвующие фиксированные родители (roots и pins) с видом фиксации.</param>
    /// <param name="affectedRoots">Roots, от которых достижим конфликтующий пакет.</param>
    /// <param name="proven"><see langword="true"/> — доказанный конфликт («Разрешение невозможно»), иначе неполнота («не подтверждено»).</param>
    /// <param name="unsourcedRanges">Диапазоны без источника (запрос <see cref="NaturalResolver.GetCandidates"/>): по строке «диапазон …» перед выводом.</param>
    /// <param name="note">Дополнительная строка после затронутых roots и перед итогом (например, повторившиеся состояния), или <see langword="null"/>.</param>
    public static string ConflictMessage(
        NuGetFramework target,
        string verdict,
        IReadOnlyList<VersionConstraint> constraints,
        IReadOnlyList<ActiveConstraint.Fixation> fixedParents,
        IReadOnlyList<PackageId> affectedRoots,
        bool proven,
        IReadOnlyList<PackageVersionRange>? unsourcedRanges = null,
        string? note = null)
    {
        var builder = new StringBuilder();
        foreach (var constraint in constraints)
        {
            builder.Append(ConstraintLine(constraint)).Append('\n');
        }

        if (unsourcedRanges is not null)
        {
            foreach (var range in unsourcedRanges)
            {
                builder.Append("диапазон ").Append(range).Append('\n');
            }
        }

        var fixations = fixedParents
            .OrderBy(static fixation => fixation.Id, Comparer<PackageId>.Default)
            .Select(static fixation => $"{fixation.Id} зафиксирован как {(fixation.Kind == FixedVersionKind.Root ? "root" : "pin")} на версии {fixation.Version}");
        builder.Append(fixations.Any() ? $"{verdict}; {string.Join("; ", fixations)}." : $"{verdict}.").Append('\n');

        if (affectedRoots.Count > 0)
        {
            builder.Append("Затронутые roots: ").Append(string.Join(", ", affectedRoots)).Append(".\n");
        }

        if (note is not null)
        {
            builder.Append(note).Append('\n');
        }

        builder.Append(proven ? $"Разрешение невозможно для {Tfm(target)}." : $"Разрешение не подтверждено из-за неполноты метаданных для {Tfm(target)}.");
        return builder.ToString();
    }

    /// <summary>
    /// Порядок ограничений в сообщении: пользовательские (секция <c>packages</c>, затем <c>constraints</c>),
    /// затем рёбра по ID родителя и его версии.
    /// </summary>
    public static IReadOnlyList<VersionConstraint> OrderConstraints(IEnumerable<VersionConstraint> constraints) =>
        [.. constraints.OrderBy(Rank).ThenBy(static constraint => constraint.Source, ConstraintSourceComparer.Instance)];

    private static int Rank(VersionConstraint constraint) => constraint.Source switch
    {
        ConstraintSource.FromRequirements requirements => requirements.Section == RequirementsSection.Packages ? 0 : 1,
        _ => 2,
    };

    private sealed class ConstraintSourceComparer : IComparer<ConstraintSource>
    {
        public static ConstraintSourceComparer Instance { get; } = new();

        public int Compare(ConstraintSource? left, ConstraintSource? right)
        {
            if (left is ConstraintSource.FromDependency leftDependency && right is ConstraintSource.FromDependency rightDependency)
            {
                var byId = leftDependency.Parent.Id.CompareTo(rightDependency.Parent.Id);
                return byId != 0 ? byId : leftDependency.Parent.Version.CompareTo(rightDependency.Parent.Version);
            }

            return string.Compare(left?.ToString(), right?.ToString(), StringComparison.Ordinal);
        }
    }
}
