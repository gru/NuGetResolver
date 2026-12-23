using NuGetResolver.Domain;
using NuGetResolver.Storage;
using Xunit;

namespace NuGetResolver.Tests.Storage;

/// <summary>
/// Срок актуальности проверки скачиваемости и контекст доступа (ТЗ §9.4 п. 7–8, §9.5; задача 4, этап 1): TTL и
/// контекст вычисляются один раз при открытии — запись другого контекста доступа читается как
/// <c>Unknown(AccessContextMismatch)</c>, истёкшая — как <c>Unknown(Expired)</c>, отсутствующая — как
/// <c>NotChecked</c> в контексте запуска.
/// </summary>
public sealed class CacheAvailabilityPolicyTests
{
    private const string Alice = "user:alice";

    private static readonly PackageSource NuGetOrg = CacheTestWrite.NuGetOrg;

    /// <summary>Возраст записей кеша на момент открытия — 23 часа.</summary>
    private static readonly TimeSpan Age = CacheTestWrite.Now - CacheTestWrite.WrittenAt;

    // Записи кеша: A — подтверждена (206), B — подтверждённо недоступна (403), C — Unknown/TemporaryFailure (429),
    // D — подтверждена, но в контексте «user:alice», E — записи нет.
    public static readonly IReadOnlyList<(string Id, DownloadAvailability? Stored)> Records =
    [
        ("A", DownloadAvailability.Available(1, 206, CacheTestWrite.WrittenAt, AccessContext.Anonymous)),
        ("B", DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CacheTestWrite.WrittenAt, AccessContext.Anonymous)),
        ("C", DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, 429, CacheTestWrite.WrittenAt, AccessContext.Anonymous)),
        ("D", DownloadAvailability.Available(1, 200, CacheTestWrite.WrittenAt, AccessContext.Create(Alice))),
        ("E", null),
    ];

    public static IEnumerable<object?[]> CheckedRecords() =>
        [.. Records.Where(static record => record.Stored is { } stored && stored.AccessContext.Equals(AccessContext.Anonymous))
            .Select(record => new object?[] { record.Id })];

    // ---- Отсутствующая запись ----

    [Theory]
    [InlineData("anonymous")]
    [InlineData(Alice)]
    public void Missing_record_is_NotChecked_in_the_access_context_of_the_run(string contextId)
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var availability = Open(directory.CacheRoot, contextId).GetAvailability(Identity("E"));

        Assert.Equal(DownloadAvailability.NotChecked(AccessContext.Create(contextId)), availability);
    }

    // ---- Чужой контекст доступа ----

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void Record_of_another_access_context_is_Unknown_AccessContextMismatch(int? ttlHours)
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var availability = Open(directory.CacheRoot, ttl: ttlHours is { } hours ? TimeSpan.FromHours(hours) : (TimeSpan?)null)
            .GetAvailability(Identity("D"));

        Assert.Equal(
            DownloadAvailability.Create(AvailabilityStatus.Unknown, AvailabilityReason.AccessContextMismatch, 0, null, null, AccessContext.Anonymous),
            availability);
    }

    // Подтверждённая доступность из чужого контекста не выдаётся за свою даже при свежей записи.
    [Fact]
    public void A_fresh_confirmed_record_of_another_access_context_is_never_confirmed_in_this_one()
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var availability = Open(directory.CacheRoot, ttl: Age + TimeSpan.FromHours(1)).GetAvailability(Identity("D"));

        Assert.False(availability.IsConfirmed);
        Assert.False(availability.IsUnavailable);
    }

    // ---- Истёкшая запись ----

    [Theory]
    [MemberData(nameof(CheckedRecords))]
    public void Expired_record_is_Unknown_Expired_and_keeps_attempts_http_status_and_check_time(string id)
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);
        var stored = Stored(id);

        var availability = Open(directory.CacheRoot, ttl: Age - TimeSpan.FromHours(1)).GetAvailability(Identity(id));

        Assert.Equal(
            DownloadAvailability.Unknown(AvailabilityReason.Expired, stored.Attempts, stored.HttpStatus, stored.CheckedAt, stored.AccessContext),
            availability);
    }

    [Theory]
    [MemberData(nameof(CheckedRecords))]
    public void Record_inside_its_ttl_keeps_its_stored_status(string id)
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var availability = Open(directory.CacheRoot, ttl: Age + TimeSpan.FromHours(1)).GetAvailability(Identity(id));

        Assert.Equal(Stored(id), availability);
    }

    [Theory]
    [MemberData(nameof(CheckedRecords))]
    public void Without_a_ttl_a_record_never_expires(string id)
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var availability = Open(directory.CacheRoot, now: CacheTestWrite.Now.AddYears(10)).GetAvailability(Identity(id));

        Assert.Equal(Stored(id), availability);
    }

    // Запись действует, если checkedAt + TTL >= now.
    [Fact]
    public void Record_checked_exactly_one_ttl_ago_is_still_valid_and_one_tick_older_is_expired()
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var atBoundary = Open(directory.CacheRoot, ttl: Age).GetAvailability(Identity("A"));
        var oneTickOlder = Open(directory.CacheRoot, ttl: Age - TimeSpan.FromTicks(1)).GetAvailability(Identity("A"));

        Assert.Equal(Stored("A"), atBoundary);
        Assert.Equal(AvailabilityReason.Expired, oneTickOlder.Reason);
    }

    // Запись чужого контекста не годится ни свежая, ни истёкшая: причина — именно чужой контекст.
    [Fact]
    public void Another_access_context_takes_precedence_over_expiry()
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var availability = Open(directory.CacheRoot, ttl: Age - TimeSpan.FromHours(1)).GetAvailability(Identity("D"));

        Assert.Equal(AvailabilityReason.AccessContextMismatch, availability.Reason);
    }

    // ---- Offline: зафиксированный snapshot ----

    [Theory]
    [MemberData(nameof(CheckedRecords))]
    public void T37_Offline_snapshot_returns_the_stored_check_result_as_it_was_fixed(string id)
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);

        var availability = Open(directory.CacheRoot).GetAvailability(Identity(id));

        Assert.Equal(Stored(id), availability);
    }

    // TTL отсчитывается от времени открытия snapshot'а и больше ни от чего: тот же кеш, открытый до истечения
    // срока, подтверждает версию, открытый после — уже нет.
    [Fact]
    public void Ttl_and_access_context_are_decided_once_at_open_from_the_policy_alone()
    {
        using var directory = new CacheTestDirectory();
        Write(directory.CacheRoot);
        var ttl = Age + TimeSpan.FromHours(1);

        var beforeExpiry = Open(directory.CacheRoot, ttl: ttl, now: CacheTestWrite.Now).GetAvailability(Identity("A"));
        var afterExpiry = Open(directory.CacheRoot, ttl: ttl, now: CacheTestWrite.Now.AddHours(2)).GetAvailability(Identity("A"));
        var readAgain = Open(directory.CacheRoot, ttl: ttl, now: CacheTestWrite.Now).GetAvailability(Identity("A"));

        Assert.Equal(AvailabilityStatus.Available, beforeExpiry.Status);
        Assert.Equal(AvailabilityReason.Expired, afterExpiry.Reason);
        Assert.Equal(beforeExpiry, readAgain);
    }

    private static SourcedPackageIdentity Identity(string id) =>
        new(NuGetOrg, PackageId.Create(id), PackageVersion.Parse("1.0.0"));

    private static DownloadAvailability Stored(string id) =>
        Records.Single(record => record.Id == id).Stored!;

    private static FileMetadataSnapshot Open(string cacheRoot, string contextId = "anonymous", TimeSpan? ttl = null, DateTimeOffset? now = null) =>
        CacheStore.OpenSnapshot(
            cacheRoot,
            new SnapshotPolicy(AccessContext.Create(contextId), ttl, now ?? CacheTestWrite.Now, SourcePriorityPolicy.ExplicitPriority));

    private static void Write(string cacheRoot)
    {
        var writer = CacheWriter.Open(cacheRoot);
        writer.WriteManifest(new CacheManifest(CacheTestWrite.WrittenAt, SourcePriorityPolicy.ExplicitPriority, [new CacheSourceEntry(NuGetOrg, 0)]));
        writer.WriteSourceState(NuGetOrg, SourceState.IsAvailable(), CacheTestWrite.WrittenAt);
        foreach (var (id, stored) in Records)
        {
            var identity = Identity(id);
            writer.WriteVersionIndex(new PackageVersionIndex(NuGetOrg, identity.Id, [identity.Version], Completeness.Complete, CacheTestWrite.WrittenAt));
            writer.WriteVersionMetadata(CacheTestWrite.StandardMetadata(identity));
            if (stored is not null)
            {
                writer.WriteAvailability(identity, stored);
            }
        }
    }
}
