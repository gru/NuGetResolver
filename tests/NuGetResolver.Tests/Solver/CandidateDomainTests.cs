using NuGet.Frameworks;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using Xunit;
using static NuGetResolver.Tests.Solver.ResolutionTestHelpers;

namespace NuGetResolver.Tests.Solver;

/// <summary>
/// Домены кандидатов (задача 2, п. 2; ТЗ §4.2, §9.4, §9.5, §10.2 п. 2): версии пакета, отфильтрованные по диапазону,
/// политике prerelease, совместимости с TFM по метаданным и доступности. Подтверждённо недоступные исключаются,
/// непроверенные не могут быть выбраны; причина опустевшего домена сохраняется, а не схлопывается в «версий нет».
/// </summary>
public sealed class CandidateDomainTests
{
    private static readonly NuGetFramework Target = ResolutionTestHelpers.Net8;

    private static readonly PackageId B = PackageId.Create("B");

    // B: 1.0.0 доступна; 1.5.0 подтверждённо недоступна (403); 2.0.0-beta — prerelease; 3.0.0 — только lib net472; 4.0.0 доступна.
    // Nope: полный пустой индекс — пакета в источнике нет. Gone: обе версии подтверждённо недоступны (403, 404).
    // Legacy: обе версии — только lib .NET Framework. U: доступность 1.0.0 неизвестна, метаданных 2.0.0 нет.
    // Mixed: 1.0.0 неизвестна, 2.0.0 подтверждённо недоступна. N: индекс не собран. Unlisted: 1.0.0 скрыта из списка.
    private static SnapshotBuilder Catalog() =>
        new SnapshotBuilder("net8.0")
            .Package("B", p => p
                .Version("1.0.0")
                .Version("1.5.0", static v => v.Unavailable())
                .Version("2.0.0-beta")
                .Version("3.0.0", static v => v.Lib("net472"))
                .Version("4.0.0"))
            .Package("Nope", p => p.From(FixtureDefaults.NuGetOrg, static block => block.Versions()))
            .Package("Gone", p => p.Version("1.0.0", static v => v.Unavailable(403)).Version("2.0.0", static v => v.Unavailable(404)))
            .Package("Legacy", p => p.Version("1.0.0", static v => v.Lib("net472")).Version("2.0.0", static v => v.Lib("net45")))
            .Package("U", p => p
                .Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("2.0.0", static v => v.Missing(MetadataUnavailableReason.NotCollected)))
            .Package("Mixed", p => p
                .Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked))
                .Version("2.0.0", static v => v.Unavailable(404)))
            .Package("N", p => p.IndexNotCollected(FixtureDefaults.NuGetOrg))
            .Package("Unlisted", p => p.Version("1.0.0", static v => v.Listed(false)));

    private static NaturalResolver Resolver(InMemorySnapshot snapshot, PrereleasePolicy policy = PrereleasePolicy.Disallowed) =>
        new(snapshot, Target, policy);

    private static (string Version, string Source)[] Eligible(CandidateSet set) =>
        [.. set.Eligible.Select(static identity => (identity.Version.ToString(), identity.Source.Name))];

    private static string[] Versions(CandidateSet set) => [.. set.Eligible.Select(static identity => identity.Version.ToString())];

    // ---- Порядок и фильтр по диапазону: семантика NuGet, не строковое сравнение ----

    [Fact]
    public void Eligible_versions_are_ascending_by_NuGet_version_not_by_string()
    {
        var set = Resolver(Catalog().Build()).GetCandidates(B, [Range("[1.0.0,)")], RangeUsage.Root);

        Assert.Equal([("1.0.0", "nuget.org"), ("4.0.0", "nuget.org")], Eligible(set));
        Assert.Null(set.Exhaustion);
        Assert.True(set.IsComplete);
        Assert.Empty(set.Incompleteness);
    }

    [Fact]
    public void Range_2_10_is_above_2_9_as_NuGet_compares_versions()
    {
        // ТЗ §4.2: 2.10.0 > 2.9.0; строковое сравнение дало бы обратный порядок.
        var snapshot = new SnapshotBuilder("net8.0").Package("V", p => p.Versions("2.10.0", "1.0.0", "2.9.0")).Build();
        var resolver = Resolver(snapshot);
        var id = PackageId.Create("V");

        Assert.Equal(["1.0.0", "2.9.0", "2.10.0"], Versions(resolver.GetCandidates(id, [Range("*")], RangeUsage.Root)));
        Assert.Equal(["2.10.0"], Versions(resolver.GetCandidates(id, [Range("[2.10.0,)")], RangeUsage.Root)));
        Assert.Equal(["1.0.0", "2.9.0"], Versions(resolver.GetCandidates(id, [Range("(,2.10.0)")], RangeUsage.Root)));
        Assert.Equal(["2.9.0"], Versions(resolver.GetCandidates(id, [Range("[2.9.0,2.10.0)")], RangeUsage.Root)));
    }

    [Fact]
    public void Range_narrows_the_domain_and_empty_ranges_mean_any_version()
    {
        var resolver = Resolver(Catalog().Build());

        Assert.Equal([("4.0.0", "nuget.org")], Eligible(resolver.GetCandidates(B, [Range("[2.0.0,)")], RangeUsage.Root)));
        Assert.Equal([("1.0.0", "nuget.org")], Eligible(resolver.GetCandidates(B, [Range("[1.0.0,2.0.0)")], RangeUsage.Root)));
        Assert.Equal([("1.0.0", "nuget.org")], Eligible(resolver.GetCandidates(B, [Range("[1.0.0,)"), Range("(,2.0.0)")], RangeUsage.Root)));
        Assert.Equal([("1.0.0", "nuget.org"), ("4.0.0", "nuget.org")], Eligible(resolver.GetCandidates(B, [], RangeUsage.Root)));
    }

    [Theory]
    [InlineData("[1.0.0]")]
    [InlineData("[1.0.0,1.5.0)")]
    [InlineData("[1.0.0,2.0.0)")]
    public void Every_range_boundary_form_is_honoured(string range)
    {
        var set = Resolver(Catalog().Build()).GetCandidates(B, [Range(range)], RangeUsage.Root);

        Assert.Equal(["1.0.0"], Versions(set));
    }

    // ---- Пригодность: доступность, совместимость по assets, неизвестные assets, listed ----

    [Fact]
    public void Confirmed_unavailable_version_is_excluded_as_VersionUnavailable()
    {
        var set = Resolver(Catalog().Build()).GetCandidates(B, [Range("[1.0.0,)")], RangeUsage.Root);

        Assert.Equal([DiagnosticCode.VersionUnavailable, DiagnosticCode.PrereleaseExcluded, DiagnosticCode.FrameworkIncompatible], set.Exclusions.Select(static exclusion => exclusion.Code));
        Assert.Equal("1.5.0", set.Exclusions[0].Version!.Version.ToString());
        Assert.Contains("2.0.0-beta", set.Exclusions[1].Message, StringComparison.Ordinal);
        Assert.Equal("3.0.0", set.Exclusions[2].Version!.Version.ToString());
        Assert.All(set.Exclusions, static exclusion => Assert.Equal(DiagnosticSeverity.Warning, exclusion.Severity));
    }

    [Fact]
    public void Unavailable_exclusion_names_the_feed_and_the_http_status()
    {
        var exclusion = Resolver(Catalog().Build()).GetCandidates(B, [Range("[1.0.0,)")], RangeUsage.Root).Exclusions
            .Single(static exclusion => exclusion.Code == DiagnosticCode.VersionUnavailable);

        Assert.Equal(("1.5.0", "nuget.org", AvailabilityStatus.Unavailable, 403), (exclusion.Version!.Version.ToString(), exclusion.Source!.Name, exclusion.Availability!.Status, exclusion.Availability.HttpStatus));
    }

    [Fact]
    public void Known_incompatible_lib_is_excluded_as_FrameworkIncompatible()
    {
        var exclusion = Resolver(Catalog().Build()).GetCandidates(B, [Range("[1.0.0,)")], RangeUsage.Root).Exclusions
            .Single(static exclusion => exclusion.Code == DiagnosticCode.FrameworkIncompatible);

        Assert.Equal("3.0.0", exclusion.Version!.Version.ToString());
        Assert.Contains("net472", exclusion.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("netstandard2.1")]
    [InlineData("netstandard2.0")]
    [InlineData("netstandard1.0")]
    [InlineData("netcoreapp3.1")]
    [InlineData("net6.0")]
    [InlineData("net8.0")]
    public void Lib_compatible_with_net8_by_NuGet_rules_keeps_the_version_eligible(string lib)
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("C", p => p.Version("1.0.0", v => v.Lib(lib))).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("C"), [Range("*")], RangeUsage.Root);

        Assert.Equal(["1.0.0"], Versions(set));
        Assert.Empty(set.Exclusions);
    }

    [Theory]
    [InlineData("net472")]
    [InlineData("net8.0-windows7.0")]
    [InlineData("net5.0-windows")]
    [InlineData("uap10.0")]
    [InlineData("net461")]
    public void Lib_incompatible_with_net8_by_NuGet_rules_excludes_the_version(string lib)
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("C", p => p.Version("1.0.0", v => v.Lib(lib))).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("C"), [Range("*")], RangeUsage.Root);

        Assert.Equal((CandidateExhaustionKind.FrameworkIncompatible, DiagnosticCode.FrameworkIncompatible), (set.Exhaustion!.Kind, set.Exhaustion.Diagnostic.Code));
    }

    [Fact]
    public void Ref_folder_alone_is_enough_for_compatibility()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("C", p => p.Version("1.0.0", v => v.Lib("net472").Ref("net8.0"))).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("C"), [Range("*")], RangeUsage.Root);

        // Ближайшая папка ref совместима — версия пригодна, несмотря на lib под .NET Framework.
        Assert.Equal(["1.0.0"], Versions(set));
    }

    [Theory]
    [InlineData("build")]
    [InlineData("runtimes")]
    [InlineData("contentFiles")]
    public void Asset_folders_other_than_lib_and_ref_do_not_count_for_compatibility(string folder)
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("C", p => p.Version("1.0.0", v => v.NoAssets().AssetFolder(folder, "net8.0"))).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("C"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", "nuget.org")], Eligible(set));
        Assert.Empty(set.Incompleteness);
    }

    [Fact]
    public void Lib_folder_with_an_empty_framework_list_counts_as_absent()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("C", p => p.Version("1.0.0", static v => v.Lib())).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("C"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", "nuget.org")], Eligible(set));
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void Version_without_lib_assets_is_eligible_and_complete()
    {
        // Meta-пакет: известных lib/ref папок нет — отбрасывать версию только за это нельзя (ТЗ §10.3).
        var snapshot = new SnapshotBuilder("net8.0").Package("M", p => p.Version("1.0.0", static v => v.NoAssets())).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("M"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", "nuget.org")], Eligible(set));
        Assert.True(set.IsComplete);
        Assert.Empty(set.Exclusions);
        Assert.Empty(set.Incompleteness);
    }

    [Fact]
    public void Unknown_assets_do_not_exclude_the_version()
    {
        var snapshot = new SnapshotBuilder("net8.0").Package("M", p => p.Version("1.0.0", static v => v.AssetsUnknown(MetadataUnavailableReason.NotCollected))).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("M"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", "nuget.org")], Eligible(set));
        Assert.Null(set.Exhaustion);
    }

    [Fact]
    public void Unlisted_version_remains_a_candidate()
    {
        // ТЗ не задаёт правила для listed-статуса: скрытая из списка версия — обычный кандидат.
        var set = Resolver(Catalog().Build()).GetCandidates(PackageId.Create("Unlisted"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("1.0.0", "nuget.org")], Eligible(set));
    }

    // ---- Причина пустого домена — первый этап воронки, после которого не осталось пригодных версий ----

    [Theory]
    [InlineData("B", "[1.0.0,2.0.0)|[3.0.0,)", CandidateExhaustionKind.NoIntersectingVersions, DiagnosticCode.NoIntersectingVersions, "Пересечение диапазонов пусто")]
    [InlineData("B", "[5.0.0,)", CandidateExhaustionKind.NoCandidateInRange, DiagnosticCode.NoCandidateInRange, "нет версий в этом диапазоне")]
    [InlineData("Nope", "*", CandidateExhaustionKind.PackageAbsent, DiagnosticCode.NoCandidateInRange, "Пакета Nope нет ни в одном разрешённом источнике")]
    [InlineData("B", "[2.0.0-beta,3.0.0)", CandidateExhaustionKind.PrereleaseExcluded, DiagnosticCode.PrereleaseExcluded, "исключены политикой prerelease")]
    [InlineData("Legacy", "*", CandidateExhaustionKind.FrameworkIncompatible, DiagnosticCode.FrameworkIncompatible, "несовместимы")]
    [InlineData("Gone", "*", CandidateExhaustionKind.VersionUnavailable, DiagnosticCode.VersionUnavailable, "подтверждённо недоступны")]
    [InlineData("B", "[1.5.0,2.0.0)", CandidateExhaustionKind.VersionUnavailable, DiagnosticCode.VersionUnavailable, "подтверждённо недоступны")]
    [InlineData("B", "[3.0.0,4.0.0)", CandidateExhaustionKind.FrameworkIncompatible, DiagnosticCode.FrameworkIncompatible, "несовместимы")]
    public void Exhaustion_reason_is_the_first_stage_after_which_nothing_remains(string id, string ranges, CandidateExhaustionKind kind, DiagnosticCode code, string messageAnchor)
    {
        var set = Resolver(Catalog().Build()).GetCandidates(PackageId.Create(id), [.. ranges.Split('|').Select(Range)], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal((kind, code, id), (set.Exhaustion!.Kind, set.Exhaustion.Diagnostic.Code, set.Exhaustion.Diagnostic.Package!.Value));
        Assert.Contains(messageAnchor, set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("B", "[1.0.0,2.0.0)|[3.0.0,)", "Разрешение невозможно для net8.0.")]
    [InlineData("Nope", "*", "Разрешение невозможно для net8.0.")]
    [InlineData("Gone", "*", "Разрешение невозможно для net8.0.")]
    public void Proven_exhaustion_is_reported_as_impossible_not_unconfirmed(string id, string ranges, string closingLine)
    {
        var exhaustion = Resolver(Catalog().Build()).GetCandidates(PackageId.Create(id), [.. ranges.Split('|').Select(Range)], RangeUsage.Root).Exhaustion!;

        Assert.EndsWith(closingLine, exhaustion.Diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("не подтверждено", exhaustion.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Package_absent_from_every_complete_source_is_a_proven_fact_without_incompleteness()
    {
        var set = Resolver(Catalog().Build()).GetCandidates(PackageId.Create("Nope"), [Range("*")], RangeUsage.Root);

        Assert.True(set.IsComplete);
        Assert.Empty(set.Incompleteness);
        Assert.Empty(set.Exclusions);
    }

    [Fact]
    public void Package_without_any_applicable_source_is_absent_from_every_allowed_source()
    {
        // Source mapping не оставляет пакету ни одного feed: его нет ни в одном разрешённом источнике.
        var snapshot = new SnapshotBuilder("net8.0").Source(FixtureDefaults.NuGetOrg).Package("Mapped", p => p.Version("1.0.0").AllowedSources()).Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("Mapped"), [Range("*")], RangeUsage.Root);

        Assert.Equal((CandidateExhaustionKind.PackageAbsent, DiagnosticCode.NoCandidateInRange), (set.Exhaustion!.Kind, set.Exhaustion.Diagnostic.Code));
        Assert.Contains("не имеет применимых источников", set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void All_versions_unavailable_is_a_confirmed_exclusion_not_incompleteness()
    {
        var set = Resolver(Catalog().Build()).GetCandidates(PackageId.Create("Gone"), [Range("*")], RangeUsage.Root);

        Assert.Equal(2, set.Exclusions.Count);
        Assert.All(set.Exclusions, static exclusion => Assert.Equal(DiagnosticCode.VersionUnavailable, exclusion.Code));
        Assert.Empty(set.Incompleteness);
        Assert.True(set.IsComplete);
    }

    [Fact]
    public void Exhaustion_diagnostic_follows_the_section_12_structure()
    {
        var exhaustion = Resolver(Catalog().Build()).GetCandidates(B, [Range("[1.0.0,2.0.0)"), Range("[3.0.0,)")], RangeUsage.Root).Exhaustion!;

        Assert.Equal(DiagnosticCode.NoIntersectingVersions, exhaustion.Diagnostic.Code);
        Assert.Equal(
            """
            диапазон [1.0.0, 2.0.0)
            диапазон [3.0.0, )
            Пересечение диапазонов пусто.
            Разрешение невозможно для net8.0.
            """,
            exhaustion.Diagnostic.Message);
    }

    // ---- Непроверенные данные: версия не выбирается, домен не полон — это не «версий нет» ----

    [Fact]
    public void Unverified_versions_make_the_domain_incomplete_instead_of_exhausted()
    {
        var set = Resolver(Catalog().Build()).GetCandidates(PackageId.Create("U"), [Range("[1.0.0,)")], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal(CandidateExhaustionKind.IncompleteMetadata, set.Exhaustion!.Kind);
        Assert.False(set.IsComplete);
        Assert.Equal(
            [IncompletenessKind.VersionMetadataMissing, IncompletenessKind.AvailabilityUnknown],
            set.Incompleteness.Select(static item => item.Kind).OrderBy(static kind => kind).ToArray());
        Assert.All(set.Incompleteness, static item => Assert.True(item.BlocksProof));
    }

    [Fact]
    public void Incomplete_domain_says_not_confirmed_rather_than_impossible()
    {
        var exhaustion = Resolver(Catalog().Build()).GetCandidates(PackageId.Create("U"), [Range("[1.0.0,)")], RangeUsage.Root).Exhaustion!;

        Assert.Equal(DiagnosticCode.AvailabilityUnknown, exhaustion.Diagnostic.Code);
        Assert.EndsWith("Разрешение не подтверждено из-за неполноты метаданных для net8.0.", exhaustion.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unavailable_next_to_unknown_is_incomplete_not_proven_unavailable()
    {
        // 2.0.0 подтверждённо недоступна, но 1.0.0 может оказаться доступной: неизвестное — не доказательство отсутствия.
        var set = Resolver(Catalog().Build()).GetCandidates(PackageId.Create("Mixed"), [Range("*")], RangeUsage.Root);

        Assert.Equal(CandidateExhaustionKind.IncompleteMetadata, set.Exhaustion!.Kind);
        Assert.False(set.IsComplete);
        Assert.Equal([IncompletenessKind.AvailabilityUnknown], set.Incompleteness.Select(static item => item.Kind).ToArray());
    }

    [Fact]
    public void Unknown_lower_version_does_not_hide_an_available_higher_one()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("C", p => p.Version("1.0.0", static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)).Version("2.0.0"))
            .Build();

        var set = Resolver(snapshot).GetCandidates(PackageId.Create("C"), [Range("*")], RangeUsage.Root);

        Assert.Equal([("2.0.0", "nuget.org")], Eligible(set));
        Assert.Null(set.Exhaustion);
        Assert.False(set.IsComplete);
    }

    [Fact]
    public void Uncollected_index_is_incompleteness_not_absence()
    {
        var set = Resolver(Catalog().Build()).GetCandidates(PackageId.Create("N"), [Range("*")], RangeUsage.Root);

        Assert.Empty(set.Eligible);
        Assert.Equal(CandidateExhaustionKind.IncompleteMetadata, set.Exhaustion!.Kind);
        Assert.Equal((IncompletenessKind.IndexNotCollected, DiagnosticCode.MetadataMissing), (Assert.Single(set.Incompleteness).Kind, set.Exhaustion.Diagnostic.Code));
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", set.Exhaustion.Diagnostic.Message, StringComparison.Ordinal);
    }

    // ---- Та же реализация фильтров работает в естественном разрешении ----

    [Fact]
    public void Natural_resolution_skips_unavailable_prerelease_and_incompatible_versions()
    {
        var result = Resolve(CatalogWithRoot("B", "[1.0.0,)"));

        Assert.Equal([("B", "1.0.0"), ("R", "1.0.0")], Assignments(result));
    }

    [Fact]
    public void Natural_resolution_takes_the_next_eligible_version_when_the_minimum_is_unavailable()
    {
        // 1.5.0 недоступна, 2.0.0-beta отсечена политикой, 3.0.0 несовместима — следующая пригодная 4.0.0.
        var result = Resolve(CatalogWithRoot("B", "[1.5.0,)"));

        Assert.Equal([("B", "4.0.0"), ("R", "1.0.0")], Assignments(result));
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Natural_resolution_reports_why_lower_versions_were_skipped()
    {
        var result = Resolve(CatalogWithRoot("B", "[1.5.0,)"));

        // Диагностики упорядочены по коду (план L): PrereleaseExcluded, VersionUnavailable, FrameworkIncompatible.
        Assert.Equal(
            [DiagnosticCode.PrereleaseExcluded, DiagnosticCode.VersionUnavailable, DiagnosticCode.FrameworkIncompatible],
            result.Exclusions.Select(static exclusion => exclusion.Code).ToArray());
        Assert.All(result.Exclusions, static exclusion => Assert.Equal(DiagnosticSeverity.Warning, exclusion.Severity));
    }

    [Fact]
    public void Unresolved_dependency_blocks_the_result_with_the_real_reason()
    {
        var result = Resolve(CatalogWithRoot("Gone", "[1.0.0,)"));

        var violation = Assert.Single(result.Violations);
        Assert.Equal((ViolationKind.DependencyTargetMissing, "Gone"), (violation.Kind, violation.Package!.Value));
        Assert.Equal((DiagnosticSeverity.Error, DiagnosticCode.VersionUnavailable), (violation.Diagnostic!.Severity, violation.Diagnostic.Code));
        Assert.Contains("подтверждённо недоступны", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Missing")]
    public void Unverified_only_versions_block_with_incompleteness(string kind)
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("C", "[1.0.0,)")))
            .Package("C", p => p.Version("1.0.0", kind == "Unknown"
                ? static v => v.AvailabilityUnknown(AvailabilityReason.NotChecked)
                : static v => v.Missing(MetadataUnavailableReason.NotCollected)))
            .Build();

        var result = Resolver(snapshot).Resolve(TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal(DiagnosticSeverity.Error, violation.Diagnostic!.Severity);
        Assert.Equal(kind == "Unknown" ? IncompletenessKind.AvailabilityUnknown : IncompletenessKind.VersionMetadataMissing, Assert.Single(result.Incompleteness).Kind);
        Assert.Contains("Разрешение не подтверждено из-за неполноты метаданных", violation.Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Dependency_that_exists_nowhere_is_a_proven_conflict()
    {
        var snapshot = new SnapshotBuilder("net8.0")
            .Package("R", p => p.Version("1.0.0", v => v.DependsOn("Nope", "[1.0.0,)")))
            .Package("Nope", p => p.From(FixtureDefaults.NuGetOrg, static block => block.Versions()))
            .Build();

        var result = Resolver(snapshot).Resolve(TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));

        var violation = Assert.Single(result.Violations);
        Assert.Equal(DiagnosticCode.NoCandidateInRange, violation.Diagnostic!.Code);
        Assert.Contains("Пакета Nope нет ни в одном разрешённом источнике", violation.Diagnostic.Message, StringComparison.Ordinal);
        Assert.Empty(result.Incompleteness);
    }

    // ---- Естественный минимум: для каждого natural-узла первая пригодная версия пересечения входящих диапазонов ----

    [Fact]
    public void Each_natural_node_equals_the_first_eligible_version_of_its_incoming_ranges()
    {
        var snapshot = NaturalResolutionScenarios.WideDiamond().Build();
        var requirements = TestRequirements.Roots(("A", "*")).Build();
        var result = Resolver(snapshot).Resolve(requirements, Fixed.Roots(("A", "1.0.0")));

        foreach (var (id, version) in Assignments(result).Where(static package => package.Id != "A"))
        {
            var incoming = result.ActiveConstraints
                .Where(constraint => constraint.TargetId.Equals(PackageId.Create(id)))
                .OfType<ActiveConstraint.Dependency>()
                .Select(static constraint => constraint.Constraint.Range)
                .ToArray();
            var domain = Resolver(snapshot).GetCandidates(PackageId.Create(id), incoming, RangeUsage.Dependency);

            Assert.Equal(version, Assert.Single(domain.Eligible.Take(1)).Version.ToString());
        }
    }

    [Fact]
    public void Minimum_of_the_intersection_is_taken_not_the_maximum_or_a_single_range_minimum()
    {
        // B 1.0.0 → D [1.0.0,2.0.0); C 1.0.0 → D [1.5.0,); D ∈ {1.0.0, 1.5.0, 1.8.0, 2.0.0, 2.5.0}: пересечение содержит 1.5.0 и 1.8.0.
        var snapshot = NaturalResolutionScenarios.WideDiamond().Build();
        var resolver = Resolver(snapshot);
        var d = PackageId.Create("D");

        Assert.Equal(["1.5.0", "1.8.0"], Versions(resolver.GetCandidates(d, [Range("[1.0.0,2.0.0)"), Range("[1.5.0,)")], RangeUsage.Dependency)));
        Assert.Equal("1.5.0", Assignments(resolver.Resolve(TestRequirements.Roots(("A", "*")).Build(), Fixed.Roots(("A", "1.0.0")))).Single(static package => package.Id == "D").Version);
    }

    // ---- Контракт аргументов ----

    [Fact]
    public void GetCandidates_rejects_invalid_arguments()
    {
        var resolver = Resolver(Catalog().Build());

        Assert.Throws<ArgumentNullException>(() => resolver.GetCandidates(null!, [Range("*")], RangeUsage.Root));
        Assert.Throws<ArgumentNullException>(() => resolver.GetCandidates(B, null!, RangeUsage.Root));
        Assert.Throws<ArgumentNullException>(() => resolver.GetCandidates(B, [null!], RangeUsage.Root));
        Assert.Throws<ArgumentOutOfRangeException>(() => resolver.GetCandidates(B, [Range("*")], (RangeUsage)9));
    }

    // ---- Помощники ----

    /// <summary>Каталог плюс root R 1.0.0 → <paramref name="dependency"/> <paramref name="range"/>.</summary>
    private static SnapshotBuilder CatalogWithRoot(string dependency, string range) =>
        Catalog().Package("R", p => p.Version("1.0.0", v => v.DependsOn(dependency, range)));

    private static ResolutionResult Resolve(SnapshotBuilder builder) =>
        Resolver(builder.Build()).Resolve(TestRequirements.Roots(("R", "*")).Build(), Fixed.Roots(("R", "1.0.0")));
}
