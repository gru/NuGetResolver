using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Полнота данных (ТЗ §9.2, §10.1: «конечный набор допустимых кандидатов пакета и состояние полноты»),
/// индекс версий пакета в feed и результат чтения метаданных версии.
/// </summary>
public sealed class CompletenessTests
{
    private static readonly PackageSource NuGetOrg = new("nuget.org", "https://api.nuget.org/v3/index.json");

    private static readonly DateTimeOffset UpdatedAt = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private static SourcedPackageIdentity Identity() =>
        new(NuGetOrg, PackageId.Create("PackageA"), PackageVersion.Parse("1.0.0"));

    // ---- Состояние полноты ----

    [Fact]
    public void Completeness_names_are_exact()
        => Assert.Equal(["Complete", "Incomplete"], Enum.GetNames<CompletenessStatus>());

    [Fact]
    public void Complete_completeness_has_no_reason_or_detail()
    {
        var complete = Completeness.Complete;

        Assert.True(complete.IsComplete);
        Assert.Null(complete.Reason);
        Assert.Null(complete.Detail);
    }

    [Fact]
    public void Incomplete_completeness_keeps_a_normalized_reason_and_detail()
    {
        var incomplete = Completeness.Incomplete(MetadataUnavailableReason.SourceAccessDenied, "service index");

        Assert.Equal((CompletenessStatus.Incomplete, false), (incomplete.Status, incomplete.IsComplete));
        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, incomplete.Reason);
        Assert.Equal("service index", incomplete.Detail);
    }

    [Fact]
    public void Incomplete_completeness_prints_status_and_reason()
        => Assert.Equal("Incomplete: NotCollected", Completeness.Incomplete(MetadataUnavailableReason.NotCollected).ToString());

    [Fact]
    public void Unknown_completeness_reason_is_rejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() => Completeness.Incomplete((MetadataUnavailableReason)42));

    [Fact]
    public void Metadata_unavailable_reason_names_are_exact()
        => Assert.Equal(
            ["NotCollected", "SourceAccessDenied", "AuthenticationFailed", "TemporaryFailure", "SourceError", "Corrupted", "Expired"],
            Enum.GetNames<MetadataUnavailableReason>());

    // «Ещё не собирали» нужно отличать от неудачной попытки: оркестратор собирает недостающее по-разному.
    [Fact]
    public void Only_NotCollected_is_not_a_failed_attempt()
    {
        foreach (var reason in Enum.GetValues<MetadataUnavailableReason>())
        {
            Assert.Equal(reason != MetadataUnavailableReason.NotCollected, reason.IsFailedAttempt());
        }
    }

    // ---- Индекс версий пакета в feed (ТЗ §9.2) ----

    [Fact]
    public void Version_index_is_deduplicated_and_sorted_ascending()
    {
        var index = new PackageVersionIndex(
            NuGetOrg,
            PackageId.Create("PackageA"),
            [PackageVersion.Parse("2.10.0"), PackageVersion.Parse("2.9.0"), PackageVersion.Parse("1.0.0.0"), PackageVersion.Parse("1.0.0")],
            Completeness.Complete,
            UpdatedAt);

        Assert.Equal(["1.0.0", "2.9.0", "2.10.0"], index.Versions.Select(static v => v.ToString()));
    }

    [Fact]
    public void Prerelease_versions_are_sorted_before_their_stable_version()
    {
        var index = new PackageVersionIndex(
            NuGetOrg,
            PackageId.Create("PackageA"),
            [PackageVersion.Parse("1.0.0"), PackageVersion.Parse("1.0.0-rc"), PackageVersion.Parse("1.0.0-beta"), PackageVersion.Parse("1.0.1-beta")],
            Completeness.Complete,
            UpdatedAt);

        Assert.Equal(["1.0.0-beta", "1.0.0-rc", "1.0.0", "1.0.1-beta"], index.Versions.Select(static v => v.ToString()));
    }

    [Fact]
    public void Version_index_keeps_source_id_and_update_time()
    {
        var index = new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [], Completeness.Complete, UpdatedAt);

        Assert.Equal(NuGetOrg, index.Source);
        Assert.Equal("PackageA", index.Id.Value);
        Assert.Equal(UpdatedAt, index.UpdatedAt);
    }

    // Полный пустой список — подтверждённое отсутствие пакета в feed; неполный список может расти.
    [Fact]
    public void An_empty_complete_index_means_the_feed_has_no_versions()
    {
        var index = new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [], Completeness.Complete, UpdatedAt);

        Assert.Empty(index.Versions);
        Assert.True(index.Completeness.IsComplete);
    }

    [Fact]
    public void An_incomplete_index_still_lists_the_versions_it_knows()
    {
        var index = new PackageVersionIndex(
            NuGetOrg, PackageId.Create("PackageA"), [PackageVersion.Parse("1.0.0")],
            Completeness.Incomplete(MetadataUnavailableReason.NotCollected), UpdatedAt);

        Assert.Equal("1.0.0", Assert.Single(index.Versions).ToString());
        Assert.False(index.Completeness.IsComplete);
    }

    [Fact]
    public void Version_index_equality_is_by_content()
    {
        var left = new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [PackageVersion.Parse("1.0.0")], Completeness.Complete, UpdatedAt);
        var right = new PackageVersionIndex(NuGetOrg, PackageId.Create("packagea"), [PackageVersion.Parse("1.0.0.0")], Completeness.Complete, UpdatedAt);

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void Version_indexes_differ_by_versions_completeness_or_update_time()
    {
        var index = new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [PackageVersion.Parse("1.0.0")], Completeness.Complete, UpdatedAt);

        Assert.NotEqual(index, new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [PackageVersion.Parse("2.0.0")], Completeness.Complete, UpdatedAt));
        Assert.NotEqual(index, new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [PackageVersion.Parse("1.0.0")], Completeness.Incomplete(MetadataUnavailableReason.NotCollected), UpdatedAt));
        Assert.NotEqual(index, new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [PackageVersion.Parse("1.0.0")], Completeness.Complete, UpdatedAt.AddMinutes(1)));
    }

    [Fact]
    public void Version_index_rejects_a_null_version()
        => Assert.Throws<ArgumentException>(
            () => new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [null!], Completeness.Complete, UpdatedAt));

    [Fact]
    public void Version_index_rejects_a_null_completeness()
        => Assert.Throws<ArgumentNullException>(
            () => new PackageVersionIndex(NuGetOrg, PackageId.Create("PackageA"), [PackageVersion.Parse("1.0.0")], null!, UpdatedAt));

    // ---- Результат чтения метаданных версии ----

    [Fact]
    public void Found_state_keeps_the_metadata()
    {
        var metadata = Metadata();

        Assert.Equal(metadata, Assert.IsType<PackageVersionMetadataState.Found>(new PackageVersionMetadataState.Found(metadata)).Metadata);
    }

    // Отсутствие метаданных — не доказательство чего-либо: причина сохраняется, чтобы Solver учёл её при оценке полноты.
    [Fact]
    public void Missing_state_keeps_a_normalized_reason_and_detail()
    {
        var missing = new PackageVersionMetadataState.Missing(MetadataUnavailableReason.Corrupted, "index.json");

        Assert.Equal(MetadataUnavailableReason.Corrupted, missing.Reason);
        Assert.Equal("index.json", missing.Detail);
    }

    [Fact]
    public void Found_and_missing_states_are_distinct()
        => Assert.NotEqual<PackageVersionMetadataState>(
            new PackageVersionMetadataState.Found(Metadata()),
            new PackageVersionMetadataState.Missing(MetadataUnavailableReason.Corrupted));

    [Fact]
    public void Missing_state_rejects_an_unknown_reason()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new PackageVersionMetadataState.Missing((MetadataUnavailableReason)42));

    [Fact]
    public void Found_state_rejects_null_metadata()
        => Assert.Throws<ArgumentNullException>(() => new PackageVersionMetadataState.Found(null!));

    // ---- Метаданные версии ----

    [Fact]
    public void Version_metadata_default_listed_status_is_unknown()
        => Assert.Equal(ListedStatus.Unknown, Metadata().Listed);

    [Fact]
    public void Version_metadata_default_content_hash_and_retrieval_time_are_unknown()
    {
        var metadata = Metadata();

        Assert.Null(metadata.ContentHash);
        Assert.Null(metadata.RetrievedAt);
    }

    [Fact]
    public void Version_metadata_keep_listed_status_and_content_hash_when_known()
    {
        var metadata = new PackageVersionMetadata(Identity(), DependencyGroupSet.NoDependencies(), PackageAssets.FromFolders([]), ListedStatus.Unlisted, "sha512-abc");

        Assert.Equal(ListedStatus.Unlisted, metadata.Listed);
        Assert.Equal("sha512-abc", metadata.ContentHash);
    }

    // Срок жизни метаданных — отдельно от TTL доступности (ТЗ §9.4 п. 7).
    [Fact]
    public void Version_metadata_keep_the_retrieval_time_separately_from_availability()
    {
        var retrievedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var metadata = new PackageVersionMetadata(Identity(), DependencyGroupSet.NoDependencies(), PackageAssets.FromFolders([]), retrievedAt: retrievedAt);

        Assert.Equal(retrievedAt, metadata.RetrievedAt);
    }

    private static PackageVersionMetadata Metadata() =>
        new(Identity(), DependencyGroupSet.NoDependencies(), PackageAssets.FromFolders([]));
}
