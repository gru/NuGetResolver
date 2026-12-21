using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Источники пакетов, identity версий в feed (ТЗ §4.3, §9.2, §9.4: данные разных feeds для одного package identity
/// не смешиваются — на уровне модели это значит, что feed входит в identity и в источник ограничения; сам сценарий
/// T22 — предсказуемый выбор источника или конфликт по метаданным — за задачей 6), контекст доступа без секретов
/// и источники ограничений (ТЗ §10.1).
/// </summary>
public sealed class SourceAndIdentityTests
{
    private static readonly PackageSource NuGetOrg = new("nuget.org", "https://api.nuget.org/v3/index.json");

    private static readonly PackageSource Internal = new("internal", "https://feeds.example.com/internal/v3/index.json");

    private const string FeedUrl = "https://feeds.example.com/v3/index.json";

    // ---- Источник пакетов ----

    [Theory]
    [InlineData("https://api.nuget.org/v3/index.json")]
    [InlineData("http://localhost:5080/v3/index.json")]
    public void Package_source_accepts_http_and_https_service_index(string url)
    {
        var source = new PackageSource("feed", url);

        Assert.Equal(new Uri(url), source.Url);
    }

    // Секреты не должны попадать в кеш, отчёт и логи: адрес с учётными данными, query или fragment модель не пропускает.
    [Theory]
    [InlineData("https://user:secret@feeds.example.com/v3/index.json")]
    [InlineData("https://user@feeds.example.com/v3/index.json")]
    [InlineData("https://feeds.example.com/v3/index.json?token=secret")]
    [InlineData("https://feeds.example.com/v3/index.json?")]
    [InlineData("https://feeds.example.com/v3/index.json#fragment")]
    [InlineData("https://feeds.example.com/v3/index.json#")]
    public void Package_source_rejects_addresses_that_may_carry_secrets(string url)
        => Assert.Throws<ArgumentException>(() => new PackageSource("feed", url));

    [Theory]
    [InlineData("ftp://feeds.example.com/v3/index.json")]
    [InlineData("file:///tmp/feed")]
    [InlineData("/v3/index.json")]
    [InlineData("not a url")]
    public void Package_source_rejects_non_http_absolute_addresses(string url)
        => Assert.Throws<ArgumentException>(() => new PackageSource("feed", url));

    // Ключ источника — атрибут key из NuGet.Config в исходном виде; он не является сегментом пути.
    [Theory]
    [InlineData("Microsoft Visual Studio Offline Packages")]
    [InlineData("My Feed")]
    [InlineData("Internal_Prod-01")]
    [InlineData("nuget.org")]
    public void Package_source_name_is_the_config_key_and_may_contain_spaces(string name)
    {
        var source = new PackageSource(name, FeedUrl);

        Assert.True(PackageSource.IsValidName(name));
        Assert.Equal(name, source.Name);
        Assert.Equal(name, source.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" feed")]
    [InlineData("feed ")]
    [InlineData("fee\td")]
    public void Package_source_names_reject_empty_edges_and_control_characters(string? name)
    {
        Assert.False(PackageSource.IsValidName(name));
        Assert.Throws<ArgumentException>(() => new PackageSource(name!, FeedUrl));
    }

    [Fact]
    public void Package_sources_are_equal_by_name_and_url()
        => Assert.Equal(NuGetOrg, new PackageSource("nuget.org", new Uri("https://api.nuget.org/v3/index.json")));

    [Fact]
    public void Package_sources_differ_when_the_name_differs()
        => Assert.NotEqual(NuGetOrg, new PackageSource("nuget", new Uri("https://api.nuget.org/v3/index.json")));

    [Fact]
    public void Package_sources_differ_when_the_url_differs()
        => Assert.NotEqual(NuGetOrg, new PackageSource("nuget.org", new Uri("https://api.nuget.org/v3/output.json")));

    // ---- Identity версии в feed: данные разных feeds не смешиваются (ТЗ §9.4 п. 5) ----

    [Fact]
    public void Same_identity_in_two_feeds_is_two_different_sourced_identities()
    {
        var id = PackageId.Create("PackageA");
        var version = PackageVersion.Parse("2.0.0");

        Assert.NotEqual(new SourcedPackageIdentity(NuGetOrg, id, version), new SourcedPackageIdentity(Internal, id, version));
    }

    [Fact]
    public void Sourced_identities_of_the_same_feed_id_and_version_are_equal()
    {
        var id = PackageId.Create("PackageA");
        var version = PackageVersion.Parse("2.0.0");

        Assert.Equal(new SourcedPackageIdentity(NuGetOrg, id, version), new SourcedPackageIdentity(NuGetOrg, PackageId.Create("packagea"), PackageVersion.Parse("2.0.0.0")));
    }

    [Fact]
    public void Sourced_identity_forgets_the_feed_with_ToIdentity()
    {
        var id = PackageId.Create("PackageA");
        var version = PackageVersion.Parse("2.0.0");

        Assert.Equal(new PackageIdentity(id, version), new SourcedPackageIdentity(NuGetOrg, id, version).ToIdentity());
    }

    [Fact]
    public void Identity_prints_id_and_version_without_feed()
        => Assert.Equal("PackageA 2.0.0", new PackageIdentity(PackageId.Create("PackageA"), PackageVersion.Parse("2.0.0")).ToString());

    [Fact]
    public void Sourced_identity_prints_id_version_and_feed()
        => Assert.Equal("PackageA 2.0.0 (nuget.org)", new SourcedPackageIdentity(NuGetOrg, PackageId.Create("PackageA"), PackageVersion.Parse("2.0.0")).ToString());

    [Fact]
    public void Identities_ignore_case_of_id_and_build_metadata_of_version()
        => Assert.Equal(
            new PackageIdentity(PackageId.Create("PackageA"), PackageVersion.Parse("2.0.0")),
            new PackageIdentity(PackageId.Create("packagea"), PackageVersion.Parse("2.0.0.0+build")));

    [Fact]
    public void Identity_types_reject_null_arguments()
    {
        var version = PackageVersion.Parse("1.0.0");
        var id = PackageId.Create("A");

        Assert.Throws<ArgumentNullException>(() => new PackageIdentity(null!, version));
        Assert.Throws<ArgumentNullException>(() => new PackageIdentity(id, null!));
        Assert.Throws<ArgumentNullException>(() => new SourcedPackageIdentity(null!, id, version));
        Assert.Throws<ArgumentNullException>(() => new SourcedPackageIdentity(NuGetOrg, null!, version));
        Assert.Throws<ArgumentNullException>(() => new SourcedPackageIdentity(NuGetOrg, id, null!));
    }

    // ---- Контекст доступа: безопасный идентификатор, не секрет (ТЗ §9.4 п. 7–8) ----

    [Fact]
    public void Anonymous_access_context_is_shared()
        => Assert.Equal(AccessContext.Create("anonymous"), AccessContext.Anonymous);

    [Fact]
    public void Access_context_keeps_a_safe_identifier()
        => Assert.Equal("user:alice", AccessContext.Create("user:alice").Id);

    [Fact]
    public void Access_contexts_with_different_identifiers_are_not_equal()
        => Assert.NotEqual(AccessContext.Anonymous, AccessContext.Create("user:alice"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("user alice")]
    public void Access_context_rejects_empty_identifiers_and_whitespace(string? id)
        => Assert.Throws<FormatException>(() => AccessContext.Create(id));

    // ---- Источник ограничения (ТЗ §10.1: требования или конкретная версия родителя) ----

    [Fact]
    public void Requirements_section_names_are_exact()
        => Assert.Equal(["Packages", "Constraints"], Enum.GetNames<RequirementsSection>());

    [Fact]
    public void Constraint_sources_distinguish_requirements_sections()
        => Assert.NotEqual(
            new ConstraintSource.FromRequirements(RequirementsSection.Packages),
            new ConstraintSource.FromRequirements(RequirementsSection.Constraints));

    [Fact]
    public void Requirements_source_keeps_its_section()
        => Assert.Equal(RequirementsSection.Constraints, new ConstraintSource.FromRequirements(RequirementsSection.Constraints).Section);

    [Fact]
    public void Requirements_source_rejects_an_unknown_section()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new ConstraintSource.FromRequirements((RequirementsSection)42));

    [Fact]
    public void Dependency_source_keeps_the_parent_with_its_feed()
    {
        var parent = new SourcedPackageIdentity(Internal, PackageId.Create("PackageB"), PackageVersion.Parse("4.0.0"));

        Assert.Equal(parent, new ConstraintSource.FromDependency(parent).Parent);
    }

    // Одна и та же версия в двух feeds может иметь разные метаданные — источник зависимости называет feed.
    [Fact]
    public void Dependency_sources_of_the_same_parent_version_in_two_feeds_are_distinct()
    {
        var id = PackageId.Create("PackageB");
        var version = PackageVersion.Parse("4.0.0");

        var fromInternal = new ConstraintSource.FromDependency(new SourcedPackageIdentity(Internal, id, version));
        var fromNuGetOrg = new ConstraintSource.FromDependency(new SourcedPackageIdentity(NuGetOrg, id, version));

        Assert.NotEqual(fromInternal, fromNuGetOrg);
        Assert.Equal(fromInternal, new ConstraintSource.FromDependency(new SourcedPackageIdentity(Internal, id, version)));
    }

    [Fact]
    public void Dependency_source_rejects_a_null_parent()
        => Assert.Throws<ArgumentNullException>(() => new ConstraintSource.FromDependency(null!));

    [Fact]
    public void Constraint_source_is_a_closed_set_of_requirements_and_dependency()
    {
        var sources = typeof(ConstraintSource).Assembly
            .GetTypes()
            .Where(static t => t.IsSealed && typeof(ConstraintSource).IsAssignableFrom(t))
            .Select(static t => t.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["FromDependency", "FromRequirements"], sources);
    }

    // ---- Ограничение на версию ----

    [Fact]
    public void Version_constraint_combines_target_range_and_source()
    {
        var constraint = new VersionConstraint(
            PackageId.Create("PackageC"),
            PackageVersionRange.Parse("[2.0.0,2.5.0)"),
            new ConstraintSource.FromDependency(new SourcedPackageIdentity(Internal, PackageId.Create("PackageB"), PackageVersion.Parse("4.0.0"))));

        Assert.Equal(("PackageC", "[2.0.0, 2.5.0)"), (constraint.TargetId.Value, constraint.Range.ToString()));
        Assert.IsType<ConstraintSource.FromDependency>(constraint.Source);
    }

    [Fact]
    public void Version_constraint_rejects_null_arguments()
    {
        var id = PackageId.Create("C");
        var range = PackageVersionRange.All;
        var source = new ConstraintSource.FromRequirements(RequirementsSection.Packages);

        Assert.Throws<ArgumentNullException>(() => new VersionConstraint(null!, range, source));
        Assert.Throws<ArgumentNullException>(() => new VersionConstraint(id, null!, source));
        Assert.Throws<ArgumentNullException>(() => new VersionConstraint(id, range, null!));
    }

    // ---- Политика источников и состояние источника (ТЗ §4.3, §9.5) ----

    [Fact]
    public void Source_priority_policy_names_are_exact()
        => Assert.Equal(["ExplicitPriority", "Unordered"], Enum.GetNames<SourcePriorityPolicy>());

    [Fact]
    public void Source_state_distinguishes_available_feed_from_unavailable_with_a_reason()
    {
        var denied = SourceState.IsUnavailable(MetadataUnavailableReason.SourceAccessDenied, "service index");

        Assert.IsType<SourceState.Unavailable>(denied);
        Assert.NotEqual<SourceState>(SourceState.IsAvailable(), denied);
    }

    // 403 на service index: данные источника неполны, но это не «пакетов нет».
    [Fact]
    public void Unavailable_source_state_keeps_a_normalized_reason_and_detail()
    {
        var unavailable = new SourceState.Unavailable(MetadataUnavailableReason.SourceAccessDenied, "service index");

        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, unavailable.Reason);
        Assert.Equal("service index", unavailable.Detail);
    }

    [Theory]
    [InlineData(MetadataUnavailableReason.NotCollected)]
    [InlineData((MetadataUnavailableReason)42)]
    public void Unavailable_source_state_requires_a_failed_attempt_reason(MetadataUnavailableReason reason)
        => Assert.Throws<ArgumentOutOfRangeException>(() => SourceState.IsUnavailable(reason));
}
