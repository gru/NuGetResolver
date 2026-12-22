using NuGet.Frameworks;
using NuGetResolver.Domain;

namespace NuGetResolver.Solver;

/// <summary>
/// Запрос диапазона для выборки домена: сам диапазон и, если он пришёл с источником, ограничение с источником.
/// Диапазоны без источника — только у <see cref="NaturalResolver.GetCandidates"/>, которому источник неизвестен.
/// </summary>
internal readonly record struct DomainRequest(PackageVersionRange Range, VersionConstraint? Sourced)
{
    public static IReadOnlyList<DomainRequest> Of(IReadOnlyList<VersionConstraint> constraints) =>
        [.. constraints.Select(static constraint => new DomainRequest(constraint.Range, constraint))];
}

/// <summary>Причина пустого домена до сборки сообщения: вид, вывод, участвовавшие ограничения и адрес первичной неполноты.</summary>
internal sealed class ExhaustionInfo
{
    private readonly IReadOnlyList<DomainRequest> _requests;

    public ExhaustionInfo(
        CandidateExhaustionKind kind,
        string verdict,
        bool proven,
        IReadOnlyList<DomainRequest> requests,
        IReadOnlyList<VersionConstraint> orderedConstraints,
        DiagnosticFact? primaryFact)
    {
        Kind = kind;
        Verdict = verdict;
        Proven = proven;
        Constraints = orderedConstraints;
        UnsourcedRanges = [.. requests.Where(static request => request.Sourced is null).Select(static request => request.Range)];
        PrimaryFact = primaryFact;
        _requests = requests;
    }

    /// <summary>Вид причины.</summary>
    public CandidateExhaustionKind Kind { get; }

    /// <summary>Вывод строкой: «Пересечение диапазонов пусто» или «В диапазоне … нет подходящей версии: …».</summary>
    public string Verdict { get; }

    /// <summary>
    /// Причина доказанная (конфликт), а не неполнота: среди собранных данных подходящей версии нет, и недостающие
    /// данные (неполные источники пакета, непроверенные версии, которые выбор мог бы взять) не могут её дать.
    /// </summary>
    public bool Proven { get; }

    /// <summary>Та же причина как недоказанная: непроверенные данные могли бы дать другую неподвижную точку.</summary>
    public ExhaustionInfo AsUnproven() => new(Kind, Verdict, proven: false, _requests, Constraints, PrimaryFact);

    /// <summary>Участвовавшие ограничения с источниками, в порядке вывода.</summary>
    public IReadOnlyList<VersionConstraint> Constraints { get; }

    /// <summary>Участвовавшие диапазоны без источника (только у <see cref="NaturalResolver.GetCandidates"/>).</summary>
    public IReadOnlyList<PackageVersionRange> UnsourcedRanges { get; }

    /// <summary>Факт-адрес первичной неполноты (для IncompleteMetadata) или <see langword="null"/>.</summary>
    public DiagnosticFact? PrimaryFact { get; }

    /// <summary>Код диагностики причины.</summary>
    public DiagnosticCode Code => Kind switch
    {
        CandidateExhaustionKind.NoIntersectingVersions => DiagnosticCode.NoIntersectingVersions,
        CandidateExhaustionKind.NoCandidateInRange or CandidateExhaustionKind.PackageAbsent => DiagnosticCode.NoCandidateInRange,
        CandidateExhaustionKind.PrereleaseExcluded => DiagnosticCode.PrereleaseExcluded,
        CandidateExhaustionKind.FrameworkIncompatible => DiagnosticCode.FrameworkIncompatible,
        CandidateExhaustionKind.SourceConflict => DiagnosticCode.SourceConflict,
        CandidateExhaustionKind.VersionUnavailable => DiagnosticCode.VersionUnavailable,
        _ => PrimaryFact?.Code ?? DiagnosticCode.MetadataMissing,
    };

    /// <summary>
    /// Строит факт диагностики причины: сообщение по структуре §12 с фиксированными родителями и затронутыми
    /// roots данного разрешения.
    /// </summary>
    public DiagnosticFact ToFact(NuGetFramework target, PackageId id, IReadOnlyList<ActiveConstraint.Fixation> fixedParents, IReadOnlyList<PackageId> affectedRoots) =>
        new(
            Code,
            SolverText.ConflictMessage(target, Verdict, Constraints, fixedParents, affectedRoots, Proven, UnsourcedRanges),
            Package: id,
            Version: PrimaryFact?.Version,
            Source: PrimaryFact?.Source,
            Availability: PrimaryFact?.Availability,
            MetadataReason: PrimaryFact?.MetadataReason,
            Detail: PrimaryFact?.Detail);
}

/// <summary>Внутренний результат выборки домена: факты без серьёзности; наружу отдаётся <see cref="CandidateSet"/>.</summary>
internal sealed class SelectionResult
{
    public required IReadOnlyList<SourcedPackageIdentity> Eligible { get; init; }

    public required IReadOnlyList<DiagnosticFact> Exclusions { get; init; }

    public required IReadOnlyList<IncompletenessFact> Incompleteness { get; init; }

    public ExhaustionInfo? Exhaustion { get; init; }

    public bool IsComplete => Incompleteness.Count == 0;

    /// <summary>Публичный вид: факты о данных с серьёзностью Warning.</summary>
    public CandidateSet ToCandidateSet(NuGetFramework target, PackageId id)
    {
        var exhaustion = Exhaustion?.ToFact(target, id, [], []);
        return new CandidateSet(
            Eligible,
            [.. Exclusions.Select(fact => fact.ToDiagnostic(target, DiagnosticSeverity.Warning))],
            [.. Incompleteness.Select(gap => new IncompletenessItem(gap.Kind, gap.Fact.ToDiagnostic(target, DiagnosticSeverity.Warning)))],
            exhaustion is null ? null : new CandidateExhaustion(Exhaustion!.Kind, exhaustion.ToDiagnostic(target, DiagnosticSeverity.Warning)));
    }
}

/// <summary>
/// Домен кандидатов и минимум (задача 2, п. 2; ТЗ §6.2, §10.2 п. 2) — одна реализация фильтров для
/// естественного разрешения и <see cref="NaturalResolver.GetCandidates"/>.
/// </summary>
/// <remarks>
/// <para>Версия проходит, если входит в пересечение диапазонов и каждый диапазон допускает её при заданной роли
/// (<see cref="RangeUsage"/>); далее — пригодность по фактам версии. Подтверждённо недоступные исключаются,
/// непроверенные не выбираются.</para>
/// <para>Воронка причин пустого домена: причина — первый этап, после которого не осталось пригодных версий:
/// (0) источники (индекс не собран, неполон, источник недоступен, пакета нет ни в одном разрешённом источнике);
/// (1) ни одна версия не входит в пересечение; (2) все отсечены правилом prerelease — политикой при
/// <see cref="PrereleasePolicy.Disallowed"/> либо отсутствием prerelease-границы диапазона зависимости при
/// <see cref="PrereleasePolicy.Allowed"/> (правило NuGet); (3) все несовместимы по assets; (4) неизвестные группы и
/// конфликт источников; (5) все подтверждённо недоступны; (6) остались только непроверенные — домен не полон.
/// Этапы (1), (2), (3) и (5) доказаны только при полных источниках пакета: неполный индекс или недоступный источник
/// могут содержать подходящие версии, и тогда причина — неполнота, а не конфликт.</para>
/// </remarks>
internal sealed class CandidateSelection
{
    private readonly CandidateCatalog _catalog;

    public CandidateSelection(CandidateCatalog catalog)
    {
        _catalog = catalog;
    }

    /// <summary>
    /// Выбирает пригодные версии ID, удовлетворяющие ограничениям.
    /// </summary>
    /// <param name="id">ID пакета.</param>
    /// <param name="requests">Диапазоны с источниками (или без); пересечение их диапазонов и роль диапазона задают фильтр.</param>
    /// <param name="usage">Роль диапазонов.</param>
    /// <param name="exclusiveCeiling">Рассматривать только версии строго ниже (для explain-прохода) или <see langword="null"/>.</param>
    /// <param name="stopAtFirstEligible">Остановиться на первой пригодной версии (минимум).</param>
    /// <param name="cancellationToken">Токен отмены; проверяется на каждой версии.</param>
    public SelectionResult Select(
        PackageId id,
        IReadOnlyList<DomainRequest> requests,
        RangeUsage usage,
        PackageVersion? exclusiveCeiling = null,
        bool stopAtFirstEligible = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(requests);

        var package = _catalog.Facts(id);
        var incompleteness = new List<IncompletenessFact>(package.Gaps.Select(gap => SourceGapFact(id, gap)));

        // Без диапазонов домен — «любая версия»: политика prerelease применяется так же, как к диапазону «*».
        IReadOnlyList<DomainRequest> checks = requests.Count == 0 ? [new DomainRequest(PackageVersionRange.All, null)] : requests;
        var intersection = PackageVersionRange.IntersectAll(checks.Select(static request => request.Range));
        if (intersection is null)
        {
            return Exhausted(
                incompleteness,
                [],
                new ExhaustionInfo(CandidateExhaustionKind.NoIntersectingVersions, "Пересечение диапазонов пусто", true, requests, Sourced(requests), null));
        }

        var eligible = new List<SourcedPackageIdentity>();
        var exclusions = new List<DiagnosticFact>();
        var inRange = 0;
        var prereleaseExcluded = 0;
        var blocked = new List<VersionFacts>();

        foreach (var version in package.Versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (exclusiveCeiling is not null && version.CompareTo(exclusiveCeiling) >= 0)
            {
                break;
            }

            if (!intersection.Satisfies(version))
            {
                continue;
            }

            inRange++;
            var passes = checks.All(request => usage == RangeUsage.Root
                ? request.Range.SatisfiesAsRoot(version, _catalog.Policy)
                : request.Range.SatisfiesAsDependency(version, _catalog.Policy));
            if (!passes)
            {
                // Стабильная версия, входящая в диапазон, проходит всегда: не прошла — значит prerelease.
                prereleaseExcluded++;
                exclusions.Add(PrereleaseFact(id, version, checks, usage));
                continue;
            }

            var facts = _catalog.Version(id, version);
            if (facts.IsEligible)
            {
                eligible.Add(facts.Selected!.Identity);
                exclusions.AddRange(facts.Exclusions);
                incompleteness.AddRange(facts.Gaps);
                if (stopAtFirstEligible)
                {
                    break;
                }

                continue;
            }

            exclusions.AddRange(facts.Exclusions);
            incompleteness.AddRange(facts.Gaps);
            blocked.Add(facts);
        }

        if (eligible.Count > 0)
        {
            return new SelectionResult { Eligible = eligible, Exclusions = exclusions, Incompleteness = incompleteness };
        }

        return Exhausted(
            incompleteness,
            exclusions,
            ExplainExhaustion(id, package, intersection, requests, incompleteness, inRange, prereleaseExcluded, blocked));
    }

    /// <summary>Минимальная пригодная версия из пересечения входящих диапазонов или <see langword="null"/>.</summary>
    public PackageVersion? PickMinimum(PackageId id, IReadOnlyList<VersionConstraint> incoming, CancellationToken cancellationToken = default) =>
        Select(id, DomainRequest.Of(incoming), RangeUsage.Dependency, null, true, cancellationToken).Eligible.FirstOrDefault()?.Version;

    /// <summary>Неполнота уровня источника как факт с адресом пакета и источника.</summary>
    public static IncompletenessFact SourceGapFact(PackageId id, SourceGap gap)
    {
        var reasonText = gap.Reason is { } reason ? $" ({reason})" : string.Empty;
        var (code, message) = gap.Kind switch
        {
            IncompletenessKind.SourceUnavailable => (
                DiagnosticCode.VersionListIncomplete,
                $"Источник {gap.Source.Name} недоступен{reasonText}: данные о пакете {id} неполны."),
            IncompletenessKind.IndexNotCollected => (
                DiagnosticCode.MetadataMissing,
                $"Индекс версий пакета {id} в источнике {gap.Source.Name} не собран{reasonText}."),
            _ => (
                DiagnosticCode.VersionListIncomplete,
                $"Список версий пакета {id} в источнике {gap.Source.Name} неполон{reasonText}."),
        };
        return new IncompletenessFact(
            gap.Kind,
            new DiagnosticFact(code, message, Package: id, Source: gap.Source, MetadataReason: gap.Reason, Detail: gap.Detail));
    }

    private static IReadOnlyList<VersionConstraint> Sourced(IReadOnlyList<DomainRequest> requests) =>
        SolverText.OrderConstraints(requests.Where(static request => request.Sourced is not null).Select(static request => request.Sourced!));

    private ExhaustionInfo ExplainExhaustion(
        PackageId id,
        PackageFacts package,
        PackageVersionRange intersection,
        IReadOnlyList<DomainRequest> requests,
        List<IncompletenessFact> incompleteness,
        int inRange,
        int prereleaseExcluded,
        List<VersionFacts> blocked)
    {
        var constraints = Sourced(requests);
        var inText = $"В диапазоне {intersection} нет подходящей версии: ";
        if (package.Versions.Count == 0)
        {
            if (!package.HasSourceGaps)
            {
                return new ExhaustionInfo(
                    CandidateExhaustionKind.PackageAbsent,
                    package.HasNoApplicableSources
                        ? $"Пакет {id} не имеет применимых источников — его нет ни в одном разрешённом источнике"
                        : $"Пакета {id} нет ни в одном разрешённом источнике",
                    true,
                    requests,
                    constraints,
                    null);
            }

            var why = incompleteness.FirstOrDefault()?.Kind switch
            {
                IncompletenessKind.IndexNotCollected => "индекс версий не собран",
                IncompletenessKind.SourceUnavailable => "источник недоступен",
                _ => "список версий неполон",
            };
            return Incomplete(requests, incompleteness, $"Пакет {id}: пригодных версий не найдено ({why})");
        }

        // Источники пакета неполны (индекс не собран, неполон, источник недоступен): в недостающих данных могут быть
        // версии, которые прошли бы и этот этап, — причина пустого домена не доказана, пока они не собраны.
        ExhaustionInfo Established(CandidateExhaustionKind kind, string verdict) =>
            package.HasSourceGaps
                ? Incomplete(requests, incompleteness, verdict)
                : new ExhaustionInfo(kind, verdict, true, requests, constraints, null);

        if (inRange == 0)
        {
            return Established(CandidateExhaustionKind.NoCandidateInRange, inText + (package.HasSourceGaps ? "в собранных источниках нет версий в этом диапазоне" : "в источниках нет версий в этом диапазоне"));
        }

        if (prereleaseExcluded > 0 && blocked.Count == 0)
        {
            // При запрещающей политике prerelease отсечена политикой; при разрешающей — правило NuGet: диапазон зависимости
            // без prerelease-границы prerelease не запрашивает, и restore такую версию не рассмотрит.
            return Established(
                CandidateExhaustionKind.PrereleaseExcluded,
                inText + (_catalog.Policy == PrereleasePolicy.Disallowed
                    ? $"все версии ({ResolverContext.Number(prereleaseExcluded)}) исключены политикой prerelease"
                    : $"все версии ({ResolverContext.Number(prereleaseExcluded)}) — prerelease, а диапазон зависимости без prerelease-границы их не запрашивает (правило NuGet)"));
        }

        if (blocked.Count > 0 && blocked.All(static facts => facts.Exclusions.Any(static fact => fact.Code == DiagnosticCode.FrameworkIncompatible)))
        {
            return Established(
                CandidateExhaustionKind.FrameworkIncompatible,
                inText + $"все версии ({ResolverContext.Number(blocked.Count)}) несовместимы с {SolverText.Tfm(_catalog.Target)}");
        }

        var rest = blocked.Where(facts => !facts.Exclusions.Any(static fact => fact.Code == DiagnosticCode.FrameworkIncompatible)).ToList();
        var unknownGroups = rest.Where(facts => facts.Gaps.Any(static gap => gap.Kind == IncompletenessKind.DependencyGroupsUnknown)).ToList();
        if (unknownGroups.Count > 0 && rest.All(facts => unknownGroups.Contains(facts) || facts.Exclusions.Any(static fact => fact.Code == DiagnosticCode.SourceConflict)))
        {
            return Incomplete(requests, incompleteness, inText + "зависимости версий неизвестны");
        }

        if (rest.Count > 0 && rest.All(static facts => facts.Exclusions.Any(static fact => fact.Code == DiagnosticCode.SourceConflict)))
        {
            return new ExhaustionInfo(
                CandidateExhaustionKind.SourceConflict,
                inText + "метаданные версий в разных источниках расходятся — выбор источника неоднозначен",
                true,
                requests,
                constraints,
                null);
        }

        var unverified = rest.Where(facts => !facts.Exclusions.Any(static fact => fact.Code == DiagnosticCode.SourceConflict)).ToList();
        if (unverified.Count > 0 && unverified.All(static facts => facts.Gaps.Count == 0))
        {
            return Established(
                CandidateExhaustionKind.VersionUnavailable,
                inText + $"все версии ({ResolverContext.Number(unverified.Count)}) подтверждённо недоступны");
        }

        var firstGap = unverified.SelectMany(static facts => facts.Gaps).FirstOrDefault()
            ?? incompleteness.FirstOrDefault();
        var reason = firstGap?.Kind switch
        {
            IncompletenessKind.AvailabilityUnknown => "доступность версий не подтверждена",
            IncompletenessKind.VersionMetadataMissing => "метаданные версий отсутствуют",
            IncompletenessKind.VersionListIncomplete => "список версий неполон",
            IncompletenessKind.IndexNotCollected => "индекс версий не собран",
            IncompletenessKind.SourceUnavailable => "источник недоступен",
            _ => "часть версий не проверена",
        };
        return new ExhaustionInfo(
            CandidateExhaustionKind.IncompleteMetadata,
            $"В диапазоне {intersection} нет подтверждённой версии: {reason}",
            false,
            requests,
            constraints,
            firstGap?.Fact);
    }

    private static ExhaustionInfo Incomplete(IReadOnlyList<DomainRequest> requests, List<IncompletenessFact> incompleteness, string verdict) =>
        new(CandidateExhaustionKind.IncompleteMetadata, verdict, false, requests, Sourced(requests), incompleteness.FirstOrDefault()?.Fact);

    private static SelectionResult Exhausted(List<IncompletenessFact> incompleteness, List<DiagnosticFact> exclusions, ExhaustionInfo info) =>
        new() { Eligible = [], Exclusions = exclusions, Incompleteness = incompleteness, Exhaustion = info };

    // Причина отсечения prerelease-версии: политика (allowPrerelease = false) либо — при разрешающей политике —
    // правило NuGet для диапазона зависимости без prerelease-границы.
    private DiagnosticFact PrereleaseFact(PackageId id, PackageVersion version, IReadOnlyList<DomainRequest> checks, RangeUsage usage)
    {
        if (!_catalog.Policy.Allows(version))
        {
            return new DiagnosticFact(
                DiagnosticCode.PrereleaseExcluded,
                $"Версия {id} {version} исключена политикой prerelease.",
                Package: id);
        }

        var ranges = checks
            .Where(request => !(usage == RangeUsage.Root ? request.Range.SatisfiesAsRoot(version, _catalog.Policy) : request.Range.SatisfiesAsDependency(version, _catalog.Policy)))
            .Select(static request => request.Range.ToString())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return new DiagnosticFact(
            DiagnosticCode.PrereleaseExcluded,
            $"Версия {id} {version} не рассматривается: диапазон зависимости {string.Join(", ", ranges)} без prerelease-границы не запрашивает prerelease (правило NuGet).",
            Package: id);
    }
}
