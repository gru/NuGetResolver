using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace NuGetResolver.Output;

/// <summary>
/// Ввод отчёта (задача 6; ТЗ §5, §12): результат поиска, snapshot, по которому он получен, эффективные значения
/// настроек, переданные вызывающим кодом, и целевой TFM. Значение неизменяемое.
/// </summary>
/// <remarks>
/// <para>Целевой TFM передаётся отдельно: ни <see cref="SearchResult"/>, ни результат разрешения его не несут, а ТЗ §5
/// требует его в отчёте.</para>
/// <para>Никаких секретов по построению: отчёт читает из <see cref="Snapshot"/> только идентификатор и состояния
/// источников, из <see cref="Result"/> — диагностику Solver'а без адресов с userinfo. Что передано в
/// <see cref="EffectiveSettings"/>, попадает в отчёт как есть — вызывающий код не кладёт туда секреты.</para>
/// </remarks>
public sealed record ReportInput
{
    /// <summary>Создаёт ввод отчёта.</summary>
    /// <param name="result">Результат поиска — <see cref="SearchResolver.Search"/>.</param>
    /// <param name="snapshot">Snapshot, по которому получен результат: его идентификатор и состояния источников попадают в отчёт.</param>
    /// <param name="effectiveSettings">Эффективные значения настроек (ТЗ §12): имя — значение; порядок не влияет на отчёт.</param>
    /// <param name="targetFramework">Целевой TFM, с которым получен результат.</param>
    /// <exception cref="ArgumentNullException">Любой аргумент — <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// TFM не является конкретной поддерживаемой платформой; у настройки пустой ключ, значение <see langword="null"/>
    /// либо один ключ передан дважды.
    /// </exception>
    public ReportInput(
        SearchResult result,
        IMetadataSnapshot snapshot,
        IReadOnlyList<KeyValuePair<string, string>> effectiveSettings,
        NuGetFramework targetFramework)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(effectiveSettings);
        ArgumentNullException.ThrowIfNull(targetFramework);
        if (!TargetFrameworks.IsValid(targetFramework))
        {
            throw new ArgumentException("Целевой TFM должен быть конкретной поддерживаемой платформой.", nameof(targetFramework));
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < effectiveSettings.Count; index++)
        {
            var setting = effectiveSettings[index];
            if (string.IsNullOrWhiteSpace(setting.Key))
            {
                throw new ArgumentException("Имя настройки не должно быть пустым.", nameof(effectiveSettings));
            }

            if (setting.Value is null)
            {
                throw new ArgumentException("Значение настройки не должно быть null.", nameof(effectiveSettings));
            }

            if (!keys.Add(setting.Key))
            {
                throw new ArgumentException($"Настройка «{setting.Key}» передана дважды.", nameof(effectiveSettings));
            }
        }

        Result = result;
        Snapshot = snapshot;
        EffectiveSettings = effectiveSettings;
        TargetFramework = targetFramework;
    }

    /// <summary>Результат поиска.</summary>
    public SearchResult Result { get; }

    /// <summary>Snapshot, по которому получен результат.</summary>
    public IMetadataSnapshot Snapshot { get; }

    /// <summary>Эффективные значения настроек: имя — значение.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> EffectiveSettings { get; }

    /// <summary>Целевой TFM, с которым получен результат.</summary>
    public NuGetFramework TargetFramework { get; }
}

/// <summary>
/// JSON-отчёт по результату поиска (задача 6; ТЗ §5, §12): что выбрано и почему, что исключено и по какой причине,
/// насколько результату можно доверять. Детерминированный и без секретов.
/// </summary>
/// <remarks>
/// <para>Отчёт строится только по <see cref="SearchResult"/> и <see cref="IMetadataSnapshot"/> — без сети, консоли и
/// файлового ввода-вывода; файл пишет вызывающий код, например <see cref="PropsWriter.WriteAtomically"/>.</para>
/// <para>Формат фиксирован: ключи в порядке объявления модели, отступ в два пробела, переводы строки LF, без перевода
/// строки в конце, необязательные значения — явные <c>null</c>. Имена перечислений — как они объявлены; в нижнем
/// регистре — только то, что так пишет ТЗ: стратегия и статусы constraints. Отчёт не зависит от платформы, культуры и
/// порядка значений на входе (ТЗ §5: повторный запуск с теми же требованиями, политикой и snapshot даёт тот же
/// отчёт).</para>
/// <para>Источники названы по имени — отчёт не читает адрес источника. Адрес встречается только внутри безопасных
/// деталей состояния источника и диагностики, как их подготовили Collector и Solver: без userinfo, query и fragment.
/// Идентификатор контекста доступа, заголовки и учётные данные в отчёт не попадают никогда.</para>
/// </remarks>
public static class ReportWriter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        // Ключи — в нижнем верблюжьем регистре, как в JSON записей кеша и во входном requirements.json.
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,

        // Не экранировать символы языков: тексты диагностик по-русски и должны читаться глазами. HTML-чувствительные
        // символы кодировщик по-прежнему экранирует.
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>
    /// Рендерит JSON-отчёт по ТЗ §5: TFM, стратегия и кеш; roots и pins с причинами; разрешённый граф; результаты
    /// проверки скачиваемости и исключения; статусы constraints; статус поиска, неполнота, конфликты и диагностика;
    /// статус проверки NuGet — всегда <see cref="NuGetValidationStatus.NotRun"/> (результат поиска не подтверждён
    /// NuGet; проверка <c>validate</c> задачи 8 сообщается отдельно); эффективные настройки.
    /// </summary>
    /// <param name="input">Ввод отчёта.</param>
    /// <returns>Содержимое файла: JSON с отступами, переводы строки LF, без перевода строки в конце.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> — <see langword="null"/>.</exception>
    public static string Render(ReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var json = JsonSerializer.Serialize(ReportModel.Of(input), Options);

        // Отступы сериализатор пишет с переводом строки операционной системы; внутри JSON-строк сырых переводов
        // строки не бывает (они экранированы), поэтому заменяются только отступы — отчёт одинаков на любой платформе.
        return json.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}

/// <summary>
/// Сборка модели отчёта из результата поиска и snapshot. Записи — позиционные: порядок параметров — это порядок
/// свойств в JSON.
/// </summary>
internal static class ReportModel
{
    /// <summary>Строит модель отчёта.</summary>
    public static Report Of(ReportInput input)
    {
        var result = input.Result;
        var groups = new Dictionary<PackageId, AppliedGroup>();
        foreach (var group in result.ApplicableGroups)
        {
            groups.TryAdd(group.Id, group);
        }

        return new Report(
            TargetFrameworks.GetCanonicalName(input.TargetFramework),
            result.Strategy.ToString().ToLowerInvariant(),
            new CacheSection(
                input.Snapshot.SnapshotId,
                [.. input.Snapshot.Sources.Select(source => SourceOf(source, input.Snapshot.GetSourceState(source)))]),
            [.. result.Catalog.OfType<CatalogEntry.Root>().Select(entry => RootOf(entry, result.Freshness))],
            [.. result.Catalog.OfType<CatalogEntry.Pin>().Select(PinOf)],
            result.Graph is null ? [] : [.. result.Graph.Packages.Select(package => GraphOf(package, AppliedGroupOf(package, groups)))],
            AvailabilityOf(result),
            ConstraintsOf(result),
            new SearchSection(
                result.Status.ToString(),
                result.StopReason.ToString(),
                result.Score is null ? null : new ScoreSection(result.Score.PinCount, result.Score.RankSum),
                new StatisticsSection(result.Statistics.StatesEvaluated, result.Statistics.ValidFound, result.Statistics.MaxStates)),
            [.. result.Incompleteness.Select(IncompletenessOf)],
            [.. result.Conflicts.Select(ViolationOf)],
            [.. result.Diagnostics.Select(DiagnosticOf)],
            result.NuGetValidation.ToString(),
            SettingsOf(input.EffectiveSettings));
    }

    // ---- Кеш: идентификатор snapshot и источники по именам ----

    private static SourceEntry SourceOf(PackageSource source, SourceState state) => state switch
    {
        SourceState.Unavailable unavailable => new SourceEntry(source.Name, "Unavailable", unavailable.Reason.ToString(), unavailable.Detail),
        _ => new SourceEntry(source.Name, "Available", null, null),
    };

    // ---- Каталог: roots с рангом и тем, относительно чего он считается; pins с обоснованием и нарушениями ----

    private static RootEntry RootOf(CatalogEntry.Root entry, IReadOnlyList<RootRanking> freshness)
    {
        var ranking = freshness.FirstOrDefault(candidate => candidate.Id.Equals(entry.Id));
        IReadOnlyList<string> candidates = ranking is null
            ? []
            : [.. ranking.NewestFirst.Select(static version => version.ToNormalizedString())];
        return new RootEntry(entry.Id.Value, entry.Version.ToNormalizedString(), entry.Rank, candidates);
    }

    private static PinEntry PinOf(CatalogEntry.Pin entry)
    {
        var justification = entry.Justification;
        return new PinEntry(
            entry.Id.Value,
            entry.Version.ToNormalizedString(),
            justification.Kind.ToString(),
            justification.Proven,
            DiagnosticOf(justification.Diagnostic),
            [.. justification.WithoutPin.Select(ViolationOf)]);
    }

    // ---- Граф: узел с применимой группой и зависимостями с диапазонами ----

    private static AppliedGroup AppliedGroupOf(ResolvedPackage package, Dictionary<PackageId, AppliedGroup> groups) =>
        groups.TryGetValue(package.Id, out var applied) && applied.Version.Equals(package.Version)
            ? applied
            : throw new InvalidOperationException($"У узла {package} нет применённой dependency group.");

    private static GraphEntry GraphOf(ResolvedPackage package, AppliedGroup applied)
    {
        var selection = applied.Selection;
        var framework = selection.Group switch
        {
            ApplicableDependencyGroup.WithDependencies withDependencies => withDependencies.Framework.GetShortFolderName(),
            ApplicableDependencyGroup.Empty empty => empty.Framework.GetShortFolderName(),
            _ => null,
        };
        IReadOnlyList<DependencyEntry> dependencies = selection.Group is ApplicableDependencyGroup.WithDependencies group
            ? [.. group.Dependencies.Select(static dependency => new DependencyEntry(dependency.Id.Value, dependency.Range.ToString()))]
            : [];
        var (reason, detail) = selection.Group is ApplicableDependencyGroup.Unknown unknown
            ? (unknown.Reason.ToString(), unknown.Detail)
            : (null, null);

        return new GraphEntry(
            package.Id.Value,
            package.Version.ToNormalizedString(),
            package.Identity.Source.Name,
            new GroupEntry(KindOf(selection.Group), framework, selection.Origin.ToString(), reason, detail),
            dependencies);
    }

    private static string KindOf(ApplicableDependencyGroup group) => group switch
    {
        ApplicableDependencyGroup.WithDependencies => "WithDependencies",
        ApplicableDependencyGroup.Empty => "Empty",
        ApplicableDependencyGroup.Unknown => "Unknown",
        ApplicableDependencyGroup.NoDependencies => "NoDependencies",
        _ => "Absent",
    };

    // ---- Скачиваемость: выбранные версии графа и исключённые версии с причинами исключения ----

    private static IReadOnlyList<AvailabilityEntry> AvailabilityOf(SearchResult result)
    {
        var entries = new Dictionary<(string Source, PackageId Id, PackageVersion Version), AvailabilityEntry>();
        if (result.Graph is { } graph)
        {
            foreach (var package in graph.Packages)
            {
                entries[(package.Identity.Source.Name, package.Id, package.Version)] = new AvailabilityEntry(
                    package.Identity.Source.Name,
                    package.Id.Value,
                    package.Version.ToNormalizedString(),
                    package.Availability.Status.ToString(),
                    package.Availability.Reason.ToString(),
                    package.Availability.HttpStatus,
                    package.Availability.Attempts,
                    package.Availability.CheckedAt,
                    null,
                    null);
            }
        }

        // Выбранная версия не может быть исключена; запись графа при совпадении адреса остаётся.
        foreach (var exclusion in result.Exclusions.Where(static exclusion => exclusion.Version is not null))
        {
            var version = exclusion.Version!;
            entries.TryAdd((version.Source.Name, version.Id, version.Version), new AvailabilityEntry(
                version.Source.Name,
                version.Id.Value,
                version.Version.ToNormalizedString(),
                exclusion.Availability?.Status.ToString(),
                exclusion.Availability?.Reason.ToString(),
                exclusion.Availability?.HttpStatus,
                exclusion.Availability?.Attempts,
                exclusion.Availability?.CheckedAt,
                exclusion.Code.ToString(),
                exclusion.Message));
        }

        return [.. entries
            .OrderBy(static pair => pair.Key.Source, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Key.Id, Comparer<PackageId>.Default)
            .ThenBy(static pair => pair.Key.Version)
            .Select(static pair => pair.Value)];
    }

    // ---- Constraints: оценки лучшего решения; без решения — ограничения, которые конфликты показывают нарушенными ----

    private static IReadOnlyList<ConstraintEntry> ConstraintsOf(SearchResult result)
    {
        // Статус conflict недостижим в оценках найденного решения (граф допустим), а без решения оценки пусты —
        // поэтому он выводится из нарушений ConstraintViolated: диапазон — из требований, версия — из диагностики.
        var constraints = new List<ConstraintEntry>();
        var seen = new HashSet<(PackageId Id, string Range)>();
        foreach (var evaluation in result.ConstraintEvaluations)
        {
            var text = evaluation.Constraint.Range.ToString();
            if (seen.Add((evaluation.Constraint.TargetId, text)))
            {
                constraints.Add(new ConstraintEntry(
                    evaluation.Constraint.TargetId.Value,
                    text,
                    evaluation.Status.ToString().ToLowerInvariant(),
                    evaluation.Version?.ToNormalizedString()));
            }
        }

        foreach (var violation in result.Conflicts.Where(static violation => violation.Kind == ViolationKind.ConstraintViolated))
        {
            var constraint = violation.Constraints.FirstOrDefault(static candidate => candidate.Source
                is ConstraintSource.FromRequirements { Section: RequirementsSection.Constraints });
            if (constraint is null)
            {
                continue;
            }

            var text = constraint.Range.ToString();
            if (seen.Add((constraint.TargetId, text)))
            {
                constraints.Add(new ConstraintEntry(
                    constraint.TargetId.Value,
                    text,
                    ConstraintStatus.Conflict.ToString().ToLowerInvariant(),
                    violation.Diagnostic?.Version?.Version.ToNormalizedString()));
            }
        }

        return constraints;
    }

    // ---- Диагностика: структурные поля, без разбора текста ----

    private static IncompletenessEntry IncompletenessOf(IncompletenessItem item) =>
        new(item.Kind.ToString(), item.IsCollectable, item.BlocksProof, DiagnosticOf(item.Diagnostic));

    // Код и серьёзность диагностики нарушения — в самой записи: текст и ограничения нарушения те же, и отдельный
    // вложенный объект их лишь повторял бы.
    private static ViolationEntry ViolationOf(RuleViolation violation) =>
        new(
            violation.Rule.ToString(),
            violation.Kind.ToString(),
            violation.Diagnostic?.Severity.ToString(),
            violation.Diagnostic?.Code.ToString(),
            violation.Package?.Value,
            violation.Diagnostic?.Version?.Version.ToNormalizedString(),
            violation.Diagnostic?.Source?.Name,
            violation.Message,
            [.. violation.Constraints.Select(ConstraintOf)]);

    private static DiagnosticEntry DiagnosticOf(Diagnostic diagnostic) =>
        new(
            diagnostic.Severity.ToString(),
            diagnostic.Code.ToString(),
            diagnostic.Message,
            diagnostic.Package?.Value,
            diagnostic.Version?.Version.ToNormalizedString(),
            diagnostic.Source?.Name,
            diagnostic.TargetFramework?.GetShortFolderName(),
            diagnostic.Detail,
            diagnostic.MetadataReason?.ToString(),
            diagnostic.Availability is { } availability
                ? new AvailabilityFacts(
                    availability.Status.ToString(),
                    availability.Reason.ToString(),
                    availability.HttpStatus,
                    availability.Attempts,
                    availability.CheckedAt)
                : null,
            [.. diagnostic.Constraints.Select(ConstraintOf)]);

    // Источник ограничения: секция требований либо версия родителя в feed — структурно, а не строкой.
    private static ConstraintSourceEntry ConstraintOf(VersionConstraint constraint) => constraint.Source switch
    {
        ConstraintSource.FromRequirements requirements => new ConstraintSourceEntry(
            constraint.TargetId.Value,
            constraint.Range.ToString(),
            "requirements",
            requirements.Section == RequirementsSection.Packages ? "packages" : "constraints",
            null),
        ConstraintSource.FromDependency dependency => new ConstraintSourceEntry(
            constraint.TargetId.Value,
            constraint.Range.ToString(),
            "dependency",
            null,
            new IdentityEntry(
                dependency.Parent.Id.Value,
                dependency.Parent.Version.ToNormalizedString(),
                dependency.Parent.Source.Name)),
        _ => throw new InvalidOperationException("Неизвестный источник ограничения."),
    };

    private static SortedDictionary<string, string> SettingsOf(IReadOnlyList<KeyValuePair<string, string>> settings)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var setting in settings)
        {
            sorted.Add(setting.Key, setting.Value);
        }

        return sorted;
    }

    // ---- Записи отчёта: порядок параметров — порядок свойств в JSON ----

    internal sealed record Report(
        string TargetFramework,
        string Optimization,
        CacheSection Cache,
        IReadOnlyList<RootEntry> Roots,
        IReadOnlyList<PinEntry> Pins,
        IReadOnlyList<GraphEntry> Graph,
        IReadOnlyList<AvailabilityEntry> Availability,
        IReadOnlyList<ConstraintEntry> Constraints,
        SearchSection Search,
        IReadOnlyList<IncompletenessEntry> Incompleteness,
        IReadOnlyList<ViolationEntry> Conflicts,
        IReadOnlyList<DiagnosticEntry> Diagnostics,
        string NuGetValidation,
        SortedDictionary<string, string> Settings);

    internal sealed record CacheSection(string SnapshotId, IReadOnlyList<SourceEntry> Sources);

    internal sealed record SourceEntry(string Name, string State, string? Reason, string? Detail);

    internal sealed record RootEntry(string Id, string Version, int Rank, IReadOnlyList<string> Candidates);

    internal sealed record PinEntry(
        string Id,
        string Version,
        string Reason,
        bool Proven,
        DiagnosticEntry Diagnostic,
        IReadOnlyList<ViolationEntry> WithoutPin);

    internal sealed record GraphEntry(string Id, string Version, string Source, GroupEntry Group, IReadOnlyList<DependencyEntry> Dependencies);

    internal sealed record GroupEntry(string Kind, string? Framework, string Origin, string? Reason, string? Detail);

    internal sealed record DependencyEntry(string Id, string Range);

    internal sealed record AvailabilityEntry(
        string Source,
        string Id,
        string Version,
        string? Status,
        string? Reason,
        int? HttpStatus,
        int? Attempts,
        DateTimeOffset? CheckedAt,
        string? Exclusion,
        string? Message);

    internal sealed record ConstraintEntry(string Id, string Range, string Status, string? Version);

    internal sealed record SearchSection(string Status, string StopReason, ScoreSection? Score, StatisticsSection Statistics);

    internal sealed record ScoreSection(int PinCount, int RankSum);

    internal sealed record StatisticsSection(int StatesEvaluated, int ValidFound, int MaxStates);

    internal sealed record IncompletenessEntry(string Kind, bool Collectable, bool BlocksProof, DiagnosticEntry Diagnostic);

    internal sealed record ViolationEntry(
        string Rule,
        string Kind,
        string? Severity,
        string? Code,
        string? Package,
        string? Version,
        string? Source,
        string Message,
        IReadOnlyList<ConstraintSourceEntry> Constraints);

    internal sealed record DiagnosticEntry(
        string Severity,
        string Code,
        string Message,
        string? Package,
        string? Version,
        string? Source,
        string? TargetFramework,
        string? Detail,
        string? MetadataReason,
        AvailabilityFacts? Availability,
        IReadOnlyList<ConstraintSourceEntry> Constraints);

    internal sealed record AvailabilityFacts(string Status, string Reason, int? HttpStatus, int? Attempts, DateTimeOffset? CheckedAt);

    internal sealed record ConstraintSourceEntry(string Id, string Range, string From, string? Section, IdentityEntry? Parent);

    internal sealed record IdentityEntry(string Id, string Version, string Source);
}
