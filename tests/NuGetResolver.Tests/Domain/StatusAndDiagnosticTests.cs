using NuGet.Frameworks;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Статусы поиска и NuGet-проверки (ТЗ §12, §11) с точными именами, хранящиеся раздельно, и диагностика
/// с источником каждого ограничения (ТЗ §10.1, §12).
/// </summary>
public sealed class StatusAndDiagnosticTests
{
    private static readonly NuGetFramework Net8 = NuGetFramework.Parse("net8.0");

    private static readonly PackageSource NuGetOrg = new("nuget.org", "https://api.nuget.org/v3/index.json");

    private static readonly PackageSource Internal = new("internal", "https://feeds.example.com/internal/v3/index.json");

    private static readonly DateTimeOffset CheckedAt = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    // ---- Имена статусов (ТЗ §12: таблица статусов + NotRun/Passed/Failed) ----

    [Fact]
    public void Search_status_names_are_exact()
        => Assert.Equal(
            ["Optimal", "Feasible", "Unsatisfiable", "IncompleteMetadata", "SearchLimitReached", "InvalidInput", "CollectionFailed", "ValidationFailed"],
            Enum.GetNames<SearchStatus>());

    [Fact]
    public void NuGet_validation_status_names_are_exact()
        => Assert.Equal(["NotRun", "Passed", "Failed"], Enum.GetNames<NuGetValidationStatus>());

    [Fact]
    public void NuGet_validation_status_is_a_separate_type()
        => Assert.NotSame(typeof(SearchStatus), typeof(NuGetValidationStatus));

    // ТЗ §12: «Unsatisfiable и Optimal без достаточной полноты запрещены».
    [Theory]
    [InlineData(SearchStatus.Optimal, true)]
    [InlineData(SearchStatus.Unsatisfiable, true)]
    [InlineData(SearchStatus.Feasible, false)]
    [InlineData(SearchStatus.IncompleteMetadata, false)]
    [InlineData(SearchStatus.SearchLimitReached, false)]
    [InlineData(SearchStatus.InvalidInput, false)]
    [InlineData(SearchStatus.CollectionFailed, false)]
    [InlineData(SearchStatus.ValidationFailed, false)]
    public void Only_Optimal_and_Unsatisfiable_require_complete_data(SearchStatus status, bool expected)
        => Assert.Equal(expected, status.RequiresCompleteData());

    [Theory]
    [InlineData(SearchStatus.Optimal, true)]
    [InlineData(SearchStatus.Feasible, true)]
    [InlineData(SearchStatus.Unsatisfiable, false)]
    [InlineData(SearchStatus.IncompleteMetadata, false)]
    [InlineData(SearchStatus.SearchLimitReached, false)]
    [InlineData(SearchStatus.InvalidInput, false)]
    [InlineData(SearchStatus.CollectionFailed, false)]
    [InlineData(SearchStatus.ValidationFailed, false)]
    public void Only_Optimal_and_Feasible_describe_a_found_solution(SearchStatus status, bool expected)
        => Assert.Equal(expected, status.HasSolution());

    [Fact]
    public void Diagnostic_severity_names_are_exact()
        => Assert.Equal(["Info", "Warning", "Error"], Enum.GetNames<DiagnosticSeverity>());

    [Fact]
    public void Diagnostic_code_names_are_exact()
        => Assert.Equal(
            [
                "NoIntersectingVersions", "PrereleaseNotAllowed", "PrereleaseExcluded", "VersionUnavailable", "AvailabilityUnknown",
                "MetadataMissing", "VersionListIncomplete", "DependencyGroupMissing", "CompatibilityUnverified", "SourceConflict",
                "PinAdded", "SearchLimitReached", "InputError", "FrameworkIncompatible", "NoCandidateInRange", "DependencyCycle",
            ],
            Enum.GetNames<DiagnosticCode>());

    // ---- Диагностика конфликта (ТЗ §12): каждое ограничение знает свой источник ----

    // Пример диагностики из ТЗ §12: ограничение из requirements.json и диапазон зависимости конкретного родителя.
    [Fact]
    public void Conflict_diagnostic_names_the_source_of_each_constraint()
    {
        var packageC = PackageId.Create("PackageC");
        var parentB = new SourcedPackageIdentity(NuGetOrg, PackageId.Create("PackageB"), PackageVersion.Parse("4.0.0"));
        var diagnostic = new Diagnostic(
            DiagnosticSeverity.Error,
            DiagnosticCode.NoIntersectingVersions,
            "No intersecting versions; PackageB constrained to [4.0.0].",
            [
                new VersionConstraint(packageC, PackageVersionRange.Parse("[2.10.0,)"), new ConstraintSource.FromRequirements(RequirementsSection.Constraints)),
                new VersionConstraint(packageC, PackageVersionRange.Parse("[2.0.0,2.5.0)"), new ConstraintSource.FromDependency(parentB)),
            ],
            packageC,
            Net8);

        Assert.Equal(RequirementsSection.Constraints, Assert.IsType<ConstraintSource.FromRequirements>(diagnostic.Constraints[0].Source).Section);
        Assert.Equal(parentB, Assert.IsType<ConstraintSource.FromDependency>(diagnostic.Constraints[1].Source).Parent);
        Assert.Equal("[2.0.0, 2.5.0)", diagnostic.Constraints[1].Range.ToString());
    }

    [Fact]
    public void Conflict_diagnostic_keeps_its_target_and_framework()
    {
        var packageC = PackageId.Create("PackageC");

        var diagnostic = new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.NoIntersectingVersions, "Conflict", package: packageC, targetFramework: Net8);

        Assert.Equal(packageC, diagnostic.Package);
        Assert.Equal(Net8, diagnostic.TargetFramework);
    }

    [Fact]
    public void Diagnostic_prints_severity_code_and_message()
    {
        var diagnostic = new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.InputError, "Broken JSON");

        Assert.Equal("[Error] InputError: Broken JSON", diagnostic.ToString());
    }

    // ---- Машиночитаемые адреса: оркестратор собирает недостающее, не разбирая текст ----

    [Fact]
    public void Version_level_diagnostic_derives_package_and_source_from_the_version()
    {
        var id = PackageId.Create("PackageC");
        var identity = new SourcedPackageIdentity(Internal, id, PackageVersion.Parse("2.0.0"));

        var diagnostic = new Diagnostic(DiagnosticSeverity.Warning, DiagnosticCode.AvailabilityUnknown, "Not confirmed", version: identity);

        Assert.Equal(identity, diagnostic.Version);
        Assert.Equal(id, diagnostic.Package);
        Assert.Equal(Internal, diagnostic.Source);
    }

    // ТЗ §12 (IncompleteMetadata): сообщить недостающие ID, версии, feeds, диапазоны, группы и причины неподтверждённого доступа.
    [Fact]
    public void Version_level_diagnostic_carries_the_availability_result()
    {
        var availability = DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429, CheckedAt, AccessContext.Anonymous);

        var diagnostic = new Diagnostic(
            DiagnosticSeverity.Warning, DiagnosticCode.AvailabilityUnknown, "Not confirmed",
            version: new SourcedPackageIdentity(Internal, PackageId.Create("PackageC"), PackageVersion.Parse("2.0.0")),
            availability: availability);

        Assert.Equal(availability, diagnostic.Availability);
        Assert.Null(diagnostic.MetadataReason);
    }

    [Fact]
    public void Source_level_diagnostic_names_the_feed_and_the_metadata_reason()
    {
        var id = PackageId.Create("PackageC");

        var diagnostic = new Diagnostic(
            DiagnosticSeverity.Error,
            DiagnosticCode.VersionListIncomplete,
            "Source data incomplete",
            package: id,
            source: Internal,
            metadataReason: MetadataUnavailableReason.SourceAccessDenied,
            detail: "service index");

        Assert.Null(diagnostic.Version);
        Assert.Equal(Internal, diagnostic.Source);
        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, diagnostic.MetadataReason);
        Assert.Equal("service index", diagnostic.Detail);
    }

    [Fact]
    public void Diagnostic_without_a_version_or_source_has_neither()
    {
        var diagnostic = new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.InputError, "Broken JSON");

        Assert.Null(diagnostic.Version);
        Assert.Null(diagnostic.Source);
        Assert.Null(diagnostic.Package);
    }

    [Fact]
    public void Diagnostic_keeps_an_explicitly_specified_package_without_a_version()
    {
        var id = PackageId.Create("PackageC");

        var diagnostic = new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.DependencyGroupMissing, "No group", package: id);

        Assert.Equal(id, diagnostic.Package);
    }

    [Theory]
    [InlineData(42)]
    [InlineData(16)]
    [InlineData(-1)]
    public void Diagnostic_rejects_an_unknown_code(int code)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new Diagnostic(DiagnosticSeverity.Error, (DiagnosticCode)code, "Message"));

    // ---- Равенство и неизменность ----

    [Fact]
    public void Diagnostics_are_equal_by_content()
    {
        var fromConstraints = new ConstraintSource.FromRequirements(RequirementsSection.Constraints);
        var left = new Diagnostic(
            DiagnosticSeverity.Warning,
            DiagnosticCode.AvailabilityUnknown,
            "Not confirmed",
            [new VersionConstraint(PackageId.Create("C"), PackageVersionRange.All, fromConstraints)]);
        var right = new Diagnostic(
            DiagnosticSeverity.Warning,
            DiagnosticCode.AvailabilityUnknown,
            "Not confirmed",
            [new VersionConstraint(PackageId.Create("c"), PackageVersionRange.Parse("(, )"), fromConstraints)]);

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void Diagnostics_differ_by_code_message_or_constraints()
    {
        var diagnostic = new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.NoIntersectingVersions, "Conflict");

        Assert.NotEqual(diagnostic, new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.NoCandidateInRange, "Conflict"));
        Assert.NotEqual(diagnostic, new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.NoIntersectingVersions, "Other conflict"));
        Assert.NotEqual(
            diagnostic,
            new Diagnostic(
                DiagnosticSeverity.Error,
                DiagnosticCode.NoIntersectingVersions,
                "Conflict",
                [new VersionConstraint(PackageId.Create("C"), PackageVersionRange.All, new ConstraintSource.FromRequirements(RequirementsSection.Packages))]));
    }

    [Fact]
    public void Diagnostic_without_constraints_has_none()
        => Assert.Empty(new Diagnostic(DiagnosticSeverity.Info, DiagnosticCode.PinAdded, "Pin").Constraints);

    [Fact]
    public void Diagnostics_are_immutable_snapshots_of_the_constraint_list()
    {
        var source = new List<VersionConstraint>
        {
            new(PackageId.Create("C"), PackageVersionRange.All, new ConstraintSource.FromRequirements(RequirementsSection.Packages)),
        };

        var diagnostic = new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.NoIntersectingVersions, "Conflict", source);
        source.Clear();

        Assert.Single(diagnostic.Constraints);
    }

    // ---- Валидация аргументов ----

    [Theory]
    [InlineData(" ")]
    [InlineData("")]
    [InlineData(null)]
    public void Diagnostic_rejects_a_blank_message(string? message)
        => Assert.Throws<ArgumentException>(() => new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.InputError, message!));

    [Fact]
    public void Diagnostic_rejects_an_unknown_severity()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new Diagnostic((DiagnosticSeverity)42, DiagnosticCode.InputError, "Message"));

    [Fact]
    public void Diagnostic_rejects_an_unknown_metadata_reason()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.MetadataMissing, "Message", metadataReason: (MetadataUnavailableReason)42));

    [Fact]
    public void Diagnostic_rejects_a_null_constraint()
        => Assert.Throws<ArgumentException>(() => new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.InputError, "Message", [null!]));

    [Fact]
    public void Diagnostic_rejects_a_package_that_contradicts_the_version()
    {
        var identity = new SourcedPackageIdentity(Internal, PackageId.Create("PackageC"), PackageVersion.Parse("2.0.0"));

        Assert.Throws<ArgumentException>(
            () => new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.MetadataMissing, "Message", package: PackageId.Create("PackageD"), version: identity));
    }

    [Fact]
    public void Diagnostic_rejects_a_source_that_contradicts_the_version()
    {
        var identity = new SourcedPackageIdentity(Internal, PackageId.Create("PackageC"), PackageVersion.Parse("2.0.0"));

        Assert.Throws<ArgumentException>(
            () => new Diagnostic(DiagnosticSeverity.Error, DiagnosticCode.MetadataMissing, "Message", source: NuGetOrg, version: identity));
    }

    // ---- Значения перечислений ----

    [Fact]
    public void Status_enums_have_distinct_values_for_every_name()
    {
        foreach (var enumType in new[] { typeof(SearchStatus), typeof(NuGetValidationStatus), typeof(AvailabilityStatus), typeof(DiagnosticCode) })
        {
            var values = Enum.GetValues(enumType).Cast<int>().ToArray();

            Assert.Equal(values.Length, values.Distinct().Count());
        }
    }
}
