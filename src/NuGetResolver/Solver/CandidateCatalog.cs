using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Факт уровня данных, из которого строится <see cref="Diagnostic"/>. Серьёзность и участвовавшие ограничения
/// назначаются при сборке результата: один и тот же факт в одном вызове блокирует разрешение (Error), в другом —
/// только поясняет данные (Warning).
/// </summary>
internal sealed record DiagnosticFact(
    DiagnosticCode Code,
    string Message,
    PackageId? Package = null,
    SourcedPackageIdentity? Version = null,
    PackageSource? Source = null,
    DownloadAvailability? Availability = null,
    MetadataUnavailableReason? MetadataReason = null,
    string? Detail = null)
{
    /// <summary>Строит диагностику; пакет и feed выводятся из версии, когда она задана.</summary>
    public Diagnostic ToDiagnostic(NuGetFramework target, DiagnosticSeverity severity, IReadOnlyList<VersionConstraint>? constraints = null) =>
        new(severity, Code, Message, constraints, Version?.Id ?? Package, target, Version, Version?.Source ?? Source, Availability, MetadataReason, Detail);
}

/// <summary>Неполнота уровня данных: вид и факт.</summary>
internal sealed record IncompletenessFact(IncompletenessKind Kind, DiagnosticFact Fact);

/// <summary>Причина пустого домена: вид и факт.</summary>
internal sealed record ExhaustionFact(CandidateExhaustionKind Kind, DiagnosticFact Fact);

/// <summary>
/// Запись «источник + версия»: метаданные в этом feed (или причина их отсутствия) и результат проверки
/// скачиваемости в этом же feed.
/// </summary>
internal sealed record SourceRecord(SourcedPackageIdentity Identity, PackageVersionMetadataState Metadata, DownloadAvailability Availability)
{
    /// <summary>Источник.</summary>
    public PackageSource Source => Identity.Source;

    /// <summary>Метаданные, если найдены.</summary>
    public PackageVersionMetadata? Found => (Metadata as PackageVersionMetadataState.Found)?.Metadata;

    /// <summary>Доступность подтверждена.</summary>
    public bool IsAvailable => Availability.IsConfirmed;

    /// <summary>Доступность подтверждённо отсутствует.</summary>
    public bool IsUnavailable => Availability.IsUnavailable;

    /// <summary>Доступность не подтверждена и не опровергнута.</summary>
    public bool IsUnknown => Availability.IsUnknown;

    /// <summary>Запись может служить источником пригодной версии: метаданные найдены, доступность подтверждена.</summary>
    public bool IsLive => Found is not null && IsAvailable;
}

/// <summary>Неполнота уровня источника по ID: индекс не собран, неполон или источник недоступен.</summary>
internal sealed record SourceGap(PackageSource Source, IncompletenessKind Kind, MetadataUnavailableReason? Reason, string? Detail);

/// <summary>Судьба версии пакета.</summary>
internal enum VersionDisposition
{
    /// <summary>Пригодна: метаданные известны, доступность подтверждена в выбранном источнике, зависимости известны, совместимость не опровергнута.</summary>
    Eligible = 0,

    /// <summary>Исключена по подтверждённому факту: недоступна, несовместима по assets или конфликт источников.</summary>
    Excluded = 1,

    /// <summary>Не пригодна из-за непроверенных данных: метаданные, зависимости или доступность неизвестны.</summary>
    Unverified = 2,
}

/// <summary>Факты об одной версии пакета во всех применимых источниках.</summary>
internal sealed class VersionFacts
{
    /// <summary>ID пакета.</summary>
    public required PackageId Id { get; init; }

    /// <summary>Версия.</summary>
    public required PackageVersion Version { get; init; }

    /// <summary>Записи источников, где версия есть в индексе, в порядке приоритета.</summary>
    public required IReadOnlyList<SourceRecord> Records { get; init; }

    /// <summary>Судьба версии.</summary>
    public required VersionDisposition Disposition { get; init; }

    /// <summary>Выбранный по политике источников пригодный источник или <see langword="null"/>.</summary>
    public required SourceRecord? Selected { get; init; }

    /// <summary>
    /// Источник метаданных фиксированной версии: выбранный по политике, иначе первый с найденными метаданными. При
    /// конфликте метаданных между источниками без политики приоритета (<see cref="DiagnosticCode.SourceConflict"/>)
    /// представителя нет: рёбра графа зависели бы от порядка источников.
    /// </summary>
    public required SourceRecord? Representative { get; init; }

    /// <summary>Применимая группа метаданных <see cref="Representative"/> или <see langword="null"/>, если метаданных нет.</summary>
    public required GroupSelection? Group { get; init; }

    /// <summary>Оценка assets <see cref="Representative"/>.</summary>
    public required AssetCompatibility? Assets { get; init; }

    /// <summary>Подтверждённые исключения версии.</summary>
    public required IReadOnlyList<DiagnosticFact> Exclusions { get; init; }

    /// <summary>Неполнота версии.</summary>
    public required IReadOnlyList<IncompletenessFact> Gaps { get; init; }

    /// <summary>Assets известны, и lib/ref папок нет (meta-пакет) — информационная диагностика.</summary>
    public required bool HasInfoNoAssets { get; init; }

    /// <summary>Версия пригодна для естественного выбора.</summary>
    public bool IsEligible => Disposition == VersionDisposition.Eligible;

    /// <summary>Метаданные версии найдены хотя бы в одном источнике.</summary>
    public bool HasMetadata => Representative is not null;

    /// <summary>Версии нет ни в одном индексе применимых источников.</summary>
    public bool IsListedNowhere => Records.Count == 0;

    /// <summary>
    /// Метаданные доступных записей версии в разных источниках расходятся — выбор источника неоднозначен
    /// (<see cref="DiagnosticCode.SourceConflict"/>); факт об уже собранных источниках, недостающие данные его не меняют.
    /// </summary>
    public bool HasSourceConflict => Exclusions.Any(static fact => fact.Code == DiagnosticCode.SourceConflict);

    /// <summary>Зависимости применимой группы.</summary>
    public IReadOnlyList<PackageDependency> Dependencies =>
        Group?.Group is ApplicableDependencyGroup.WithDependencies withDependencies ? withDependencies.Dependencies : [];
}

/// <summary>Факты о пакете (ID) во всех применимых источниках.</summary>
internal sealed class PackageFacts
{
    /// <summary>ID пакета.</summary>
    public required PackageId Id { get; init; }

    /// <summary>Применимые источники в порядке приоритета.</summary>
    public required IReadOnlyList<PackageSource> Sources { get; init; }

    /// <summary>Индексы версий по источникам (параллельно <see cref="Sources"/>); <see langword="null"/> — не собран.</summary>
    public required IReadOnlyList<PackageVersionIndex?> Indexes { get; init; }

    /// <summary>Неполнота уровня источника.</summary>
    public required IReadOnlyList<SourceGap> Gaps { get; init; }

    /// <summary>Все версии всех применимых источников, по возрастанию.</summary>
    public required IReadOnlyList<PackageVersion> Versions { get; init; }

    /// <summary>Есть неполнота уровня источника.</summary>
    public bool HasSourceGaps => Gaps.Count > 0;

    /// <summary>Ни один применимый источник не содержит ID, и все индексы полны — доказанный факт.</summary>
    public bool IsProvenAbsent => Sources.Count > 0 && Versions.Count == 0 && !HasSourceGaps;

    /// <summary>К источникам ID вообще не применим ни один feed (source mapping) — пакета нет ни в одном разрешённом источнике.</summary>
    public bool HasNoApplicableSources => Sources.Count == 0;
}

/// <summary>
/// Каталог фактов движка (задача 2, п. 2): для каждого прочитанного ID — источники, их состояния и индексы; для
/// каждой прочитанной версии — записи источников, выбранный по политике источник и пригодность. Всё вычисляется
/// один раз и мемоизируется; ID читается не раньше, чем достигнут, pins — не раньше, чем стали достигнуты.
/// </summary>
/// <remarks>
/// <para>Доступность не переносится с feed на feed, метаданные разных feeds не смешиваются: всё адресуется парой
/// «источник + версия». TTL и контекст доступа — ответственность реализации snapshot: чужая или просроченная запись
/// приходит со статусом Unknown, Solver смотрит только на статус.</para>
/// <para>Не потокобезопасен: один экземпляр на resolver.</para>
/// </remarks>
internal sealed class CandidateCatalog
{
    private readonly IMetadataSnapshot _snapshot;
    private readonly NuGetFramework _target;
    private readonly PrereleasePolicy _policy;
    private readonly Dictionary<PackageId, PackageFacts> _packages = [];
    private readonly Dictionary<VersionKey, VersionFacts> _versions = [];

    public CandidateCatalog(IMetadataSnapshot snapshot, NuGetFramework target, PrereleasePolicy policy)
    {
        _snapshot = snapshot;
        _target = target;
        _policy = policy;
    }

    /// <summary>Целевой TFM.</summary>
    public NuGetFramework Target => _target;

    /// <summary>Политика prerelease.</summary>
    public PrereleasePolicy Policy => _policy;

    /// <summary>Факты об ID: читает источники, их состояния и индексы один раз.</summary>
    public PackageFacts Facts(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_packages.TryGetValue(id, out var facts))
        {
            return facts;
        }

        facts = Load(id);
        _packages[id] = facts;
        return facts;
    }

    /// <summary>Факты о версии: читает метаданные и доступность каждого источника один раз.</summary>
    public VersionFacts Version(PackageId id, PackageVersion version)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(version);
        var key = new VersionKey(id, version);
        if (_versions.TryGetValue(key, out var facts))
        {
            return facts;
        }

        facts = Classify(id, version);
        _versions[key] = facts;
        return facts;
    }

    /// <summary>Пригодные версии ID по возрастанию.</summary>
    public IReadOnlyList<PackageVersion> EligibleVersions(PackageId id) =>
        [.. Facts(id).Versions.Where(version => Version(id, version).IsEligible)];

    /// <summary>
    /// ID в каноническом написании — как в индексе пакета первого по приоритету применимого источника с собранным
    /// индексом; если собранных индексов нет — тот же ID. Регистр ID ни на что не влияет, кроме вывода (props, отчёт,
    /// диагностика), поэтому цель зависимости, записанная родителем в другом регистре, печатается написанием самого
    /// пакета. Применим только к достигнутым ID: читает факты пакета.
    /// </summary>
    public PackageId CanonicalId(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return SpellingOf(Facts(id)) ?? id;
    }

    /// <summary>
    /// Каноническое написание по уже прочитанным фактам пакета — без чтения snapshot; <see langword="null"/>, если
    /// факты этого ID ещё не читались (тогда написание неизвестно и остаётся тем, что пришло).
    /// </summary>
    public PackageId? FindCanonicalId(PackageId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _packages.TryGetValue(id, out var facts) ? SpellingOf(facts) ?? id : null;
    }

    // Написание ID в первом по приоритету собранном индексе.
    private static PackageId? SpellingOf(PackageFacts facts)
    {
        foreach (var index in facts.Indexes)
        {
            if (index is not null)
            {
                return index.Id;
            }
        }

        return null;
    }

    private PackageFacts Load(PackageId id)
    {
        var sources = _snapshot.GetSources(id);
        var indexes = new List<PackageVersionIndex?>(sources.Count);
        var gaps = new List<SourceGap>();
        var versions = new SortedSet<PackageVersion>();

        foreach (var source in sources)
        {
            var state = _snapshot.GetSourceState(source);
            var index = _snapshot.GetVersionIndex(source, id);
            indexes.Add(index);

            if (state is SourceState.Unavailable unavailable)
            {
                // 403 на service index: данные источника неполны, но не «пакетов нет».
                gaps.Add(new SourceGap(source, IncompletenessKind.SourceUnavailable, unavailable.Reason, unavailable.Detail));
            }
            else if (index is null)
            {
                gaps.Add(new SourceGap(source, IncompletenessKind.IndexNotCollected, MetadataUnavailableReason.NotCollected, null));
            }
            else if (!index.Completeness.IsComplete)
            {
                gaps.Add(new SourceGap(source, IncompletenessKind.VersionListIncomplete, index.Completeness.Reason, index.Completeness.Detail));
            }

            if (index is not null)
            {
                versions.UnionWith(index.Versions);
            }
        }

        return new PackageFacts
        {
            Id = id,
            Sources = sources,
            Indexes = indexes,
            Gaps = gaps,
            Versions = [.. versions],
        };
    }

    private VersionFacts Classify(PackageId id, PackageVersion version)
    {
        var package = Facts(id);
        var records = new List<SourceRecord>();
        for (var i = 0; i < package.Sources.Count; i++)
        {
            var index = package.Indexes[i];
            if (index is null || !index.Versions.Contains(version))
            {
                continue;
            }

            var identity = new SourcedPackageIdentity(package.Sources[i], id, version);
            records.Add(new SourceRecord(identity, _snapshot.GetVersionMetadata(identity), _snapshot.GetAvailability(identity)));
        }

        var exclusions = new List<DiagnosticFact>();
        var gaps = new List<IncompletenessFact>();
        var selected = _snapshot.SourcePriority == SourcePriorityPolicy.ExplicitPriority
            ? SelectByPriority(records, exclusions, gaps)
            : SelectUnordered(records, exclusions, gaps);

        var representative = selected
            ?? (exclusions.Any(static fact => fact.Code == DiagnosticCode.SourceConflict)
                ? null
                : records.FirstOrDefault(static record => record.Found is not null));
        var group = representative?.Found is { } metadata ? ApplicableGroupSelector.Select(metadata, _target) : null;
        var assets = representative?.Found is { } knownAssets ? AssetCompatibility.Assess(knownAssets.Assets, _target) : null;

        var disposition = VersionDisposition.Unverified;
        var hasInfoNoAssets = false;
        if (selected is not null)
        {
            if (group!.Group is ApplicableDependencyGroup.Unknown unknown)
            {
                gaps.Add(new IncompletenessFact(
                    IncompletenessKind.DependencyGroupsUnknown,
                    new DiagnosticFact(
                        DiagnosticCode.MetadataMissing,
                        $"Зависимости версии {id} {version} в источнике {selected.Source.Name} неизвестны ({unknown.Reason}).",
                        Version: selected.Identity,
                        MetadataReason: unknown.Reason,
                        Detail: unknown.Detail)));
            }
            else if (assets!.IsIncompatible)
            {
                exclusions.Add(IncompatibleFact(id, selected, assets));
                disposition = VersionDisposition.Excluded;
            }
            else
            {
                disposition = VersionDisposition.Eligible;
                if (assets.IsUnknown)
                {
                    gaps.Add(new IncompletenessFact(
                        IncompletenessKind.CompatibilityUnverified,
                        new DiagnosticFact(
                            DiagnosticCode.CompatibilityUnverified,
                            $"Совместимость версии {id} {version} с {SolverText.Tfm(_target)} не подтверждена: assets неизвестны ({assets.Reason}).",
                            Version: selected.Identity,
                            MetadataReason: assets.Reason,
                            Detail: assets.Detail)));
                }
                else if (assets.IsNoAssets)
                {
                    hasInfoNoAssets = true;
                }
            }
        }
        else if (exclusions.Count > 0 && gaps.Count == 0)
        {
            disposition = VersionDisposition.Excluded;
        }

        return new VersionFacts
        {
            Id = id,
            Version = version,
            Records = records,
            Disposition = disposition,
            Selected = selected,
            Representative = representative,
            Group = group,
            Assets = assets,
            Exclusions = exclusions,
            Gaps = gaps,
            HasInfoNoAssets = hasInfoNoAssets,
        };
    }

    // ExplicitPriority: записи по приоритету; Missing → неполнота, Unavailable → исключение, Unknown → неполнота,
    // Available с найденными метаданными → выбранный источник, стоп.
    private SourceRecord? SelectByPriority(List<SourceRecord> records, List<DiagnosticFact> exclusions, List<IncompletenessFact> gaps)
    {
        foreach (var record in records)
        {
            if (record.Found is null)
            {
                gaps.Add(MetadataMissing(record));
                continue;
            }

            if (record.IsUnavailable)
            {
                exclusions.Add(UnavailableFact(record));
                continue;
            }

            if (record.IsUnknown)
            {
                // Restore по порядку NuGet.Config взял бы этот источник, окажись версия доступной.
                gaps.Add(UnknownAvailability(record));
                continue;
            }

            return record;
        }

        return null;
    }

    // Unordered: метаданные всех Available-записей обязаны совпадать, иначе SourceConflict; при совпадении —
    // источник по имени; Unknown с другими метаданными может изменить граф, с теми же — нет.
    private SourceRecord? SelectUnordered(List<SourceRecord> records, List<DiagnosticFact> exclusions, List<IncompletenessFact> gaps)
    {
        foreach (var record in records.Where(static record => record.Found is null))
        {
            gaps.Add(MetadataMissing(record));
        }

        SourceRecord? selected = null;
        var live = records.Where(static record => record.IsLive).ToList();
        if (live.Count > 0)
        {
            var first = live[0];
            var conflicting = live.Skip(1).FirstOrDefault(record => !MetadataEquivalence.Same(first.Found!, record.Found!));
            if (conflicting is not null)
            {
                exclusions.Add(new DiagnosticFact(
                    DiagnosticCode.SourceConflict,
                    $"Версия {first.Identity.Id} {first.Identity.Version} в источниках {first.Source.Name} и {conflicting.Source.Name} имеет разные метаданные — выбор источника неоднозначен.",
                    Version: first.Identity,
                    Source: conflicting.Source,
                    Detail: SolverText.DescribeSources(live.Select(static record => record.Source))));
                return null;
            }

            selected = live.OrderBy(static record => record.Source.Name, StringComparer.Ordinal).First();
        }
        else
        {
            foreach (var record in records.Where(static record => record.Found is not null && record.IsUnavailable))
            {
                exclusions.Add(UnavailableFact(record));
            }
        }

        foreach (var record in records.Where(static record => record.Found is not null && record.IsUnknown))
        {
            if (selected is null || !MetadataEquivalence.Same(selected.Found!, record.Found!))
            {
                gaps.Add(UnknownAvailability(record));
            }
        }

        return selected;
    }

    private static IncompletenessFact MetadataMissing(SourceRecord record)
    {
        var missing = (PackageVersionMetadataState.Missing)record.Metadata;
        return new IncompletenessFact(
            IncompletenessKind.VersionMetadataMissing,
            new DiagnosticFact(
                DiagnosticCode.MetadataMissing,
                $"Метаданные версии {record.Identity.Id} {record.Identity.Version} в источнике {record.Source.Name} отсутствуют ({missing.Reason}).",
                Version: record.Identity,
                MetadataReason: missing.Reason,
                Detail: missing.Detail));
    }

    private static DiagnosticFact UnavailableFact(SourceRecord record) =>
        new(
            DiagnosticCode.VersionUnavailable,
            $"Версия {record.Identity.Id} {record.Identity.Version} подтверждённо недоступна в источнике {record.Source.Name} ({SolverText.AvailabilityText(record.Availability)}).",
            Version: record.Identity,
            Availability: record.Availability);

    private static IncompletenessFact UnknownAvailability(SourceRecord record) =>
        new(
            IncompletenessKind.AvailabilityUnknown,
            new DiagnosticFact(
                DiagnosticCode.AvailabilityUnknown,
                $"Доступность версии {record.Identity.Id} {record.Identity.Version} в источнике {record.Source.Name} не подтверждена ({SolverText.AvailabilityText(record.Availability)}); Unknown не является доказательством отсутствия.",
                Version: record.Identity,
                Availability: record.Availability));

    private static DiagnosticFact IncompatibleFact(PackageId id, SourceRecord record, AssetCompatibility assets) =>
        new(
            DiagnosticCode.FrameworkIncompatible,
            $"Версия {id} {record.Identity.Version} несовместима с {SolverText.Tfm(assets.Target)}: поддерживает {SolverText.FrameworkList(assets.SupportedFrameworks)}.",
            Version: record.Identity);

    private readonly record struct VersionKey(PackageId Id, PackageVersion Version);
}

/// <summary>
/// Эквивалентность метаданных одной версии в разных feeds (ТЗ §4.3, ТЗ §13 T22): dependency groups и assets
/// сравниваются по содержимому; исходное имя TFM группы игнорируется, кроме Unsupported-платформ.
/// </summary>
internal static class MetadataEquivalence
{
    public static bool Same(PackageVersionMetadata left, PackageVersionMetadata right) =>
        Same(left.DependencyGroups, right.DependencyGroups) && left.Assets.Equals(right.Assets);

    private static bool Same(DependencyGroupSet left, DependencyGroupSet right) => (left, right) switch
    {
        (DependencyGroupSet.Known leftKnown, DependencyGroupSet.Known rightKnown) => SameGroups(leftKnown, rightKnown),
        (DependencyGroupSet.Unknown leftUnknown, DependencyGroupSet.Unknown rightUnknown) =>
            leftUnknown.Reason == rightUnknown.Reason && string.Equals(leftUnknown.Detail, rightUnknown.Detail, StringComparison.Ordinal),
        _ => false,
    };

    private static bool SameGroups(DependencyGroupSet.Known left, DependencyGroupSet.Known right) =>
        left.Groups.Count == right.Groups.Count
        && left.Groups.All(group => right.Groups.Any(candidate => SameGroup(group, candidate)));

    private static bool SameGroup(DependencyGroup left, DependencyGroup right) =>
        left.Framework.Equals(right.Framework)
        && (!left.Framework.IsUnsupported || string.Equals(left.FrameworkName, right.FrameworkName, StringComparison.OrdinalIgnoreCase))
        && left.Dependencies.Count == right.Dependencies.Count
        && left.Dependencies.All(dependency => right.Dependencies.Any(candidate =>
            candidate.Id.Equals(dependency.Id) && candidate.Range.Equals(dependency.Range)));

    public static int Hash(PackageVersionMetadata metadata) => HashCode.Combine(metadata.DependencyGroups, metadata.Assets);
}
