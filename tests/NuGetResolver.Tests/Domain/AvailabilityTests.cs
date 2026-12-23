using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Проверка скачиваемости версии (ТЗ §9.2, §9.4, §9.5): состояния <c>Available</c> / <c>Unavailable</c> /
/// <c>Unknown</c> с точными именами, нормализованная причина, число попыток, HTTP-статус и время проверки,
/// а также согласованность записи (фабрика не даёт создать противоречивое состояние).
/// </summary>
public sealed class AvailabilityTests
{
    private static readonly AccessContext Anonymous = AccessContext.Anonymous;

    /// <summary>Значения из условного примера записи кеша ТЗ §9.2.</summary>
    private static readonly DateTimeOffset CheckedAt = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    private static DownloadAvailability Create(
        AvailabilityStatus status,
        AvailabilityReason reason,
        int attempts = 1,
        int? httpStatus = 200,
        DateTimeOffset? checkedAt = null) =>
        DownloadAvailability.Create(status, reason, attempts, httpStatus, checkedAt ?? CheckedAt, Anonymous);

    // ---- Имена состояний (ТЗ §9.5) ----

    [Fact]
    public void Availability_status_names_are_exact()
        => Assert.Equal(["Available", "Unavailable", "Unknown"], Enum.GetNames<AvailabilityStatus>());

    [Fact]
    public void Availability_reason_names_are_exact()
        => Assert.Equal(
            ["Confirmed", "Forbidden", "NotFound", "Gone", "AuthenticationFailed", "SourceAccessDenied", "TemporaryFailure", "ProtocolError", "NotChecked", "Expired", "AccessContextMismatch", "Corrupted"],
            Enum.GetNames<AvailabilityReason>());

    // ---- Available: пробный GET вернул данные пакета с 200 или 206 (ТЗ §9.4 п. 4) ----

    [Theory]
    [InlineData(200)]
    [InlineData(206)]
    public void Available_requires_a_content_response_200_or_206(int httpStatus)
    {
        var availability = DownloadAvailability.Available(attempts: 1, httpStatus, CheckedAt, Anonymous);

        Assert.Equal(AvailabilityStatus.Available, availability.Status);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(403)]
    [InlineData(401)]
    [InlineData(0)]
    [InlineData(302)]
    [InlineData(500)]
    [InlineData(null)]
    public void Available_rejects_any_other_http_status(int? httpStatus)
        => Assert.Throws<ArgumentException>(() => DownloadAvailability.Create(AvailabilityStatus.Available, AvailabilityReason.Confirmed, 1, httpStatus, CheckedAt, Anonymous));

    [Fact]
    public void Available_record_has_reason_Confirmed()
        => Assert.Equal(AvailabilityReason.Confirmed, DownloadAvailability.Available(attempts: 1, httpStatus: 206, CheckedAt, Anonymous).Reason);

    // HEAD, метаданные или HTML-страница с HTTP 200 не являются подтверждением: записать Available
    // с причиной, отличной от Confirmed, нельзя.
    [Fact]
    public void Available_allows_no_reason_but_Confirmed()
        => Assert.Throws<ArgumentException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Available, AvailabilityReason.ProtocolError, 1, 200, CheckedAt, Anonymous));

    [Fact]
    public void Available_record_keeps_the_number_of_attempts()
        => Assert.Equal(3, DownloadAvailability.Available(attempts: 3, httpStatus: 206, CheckedAt, Anonymous).Attempts);

    [Fact]
    public void Available_record_keeps_the_http_status()
        => Assert.Equal(206, DownloadAvailability.Available(attempts: 1, httpStatus: 206, CheckedAt, Anonymous).HttpStatus);

    [Fact]
    public void Available_record_keeps_the_check_time()
        => Assert.Equal(CheckedAt, DownloadAvailability.Available(attempts: 1, httpStatus: 206, CheckedAt, Anonymous).CheckedAt);

    [Fact]
    public void Availability_record_is_bound_to_the_access_context()
        => Assert.Equal(Anonymous, DownloadAvailability.Available(attempts: 1, httpStatus: 206, CheckedAt, Anonymous).AccessContext);

    [Theory]
    [InlineData(AvailabilityStatus.Available, true, false, false)]
    [InlineData(AvailabilityStatus.Unavailable, false, true, false)]
    [InlineData(AvailabilityStatus.Unknown, false, false, true)]
    public void Flags_follow_the_status(AvailabilityStatus status, bool confirmed, bool unavailable, bool unknown)
    {
        var availability = status switch
        {
            AvailabilityStatus.Available => DownloadAvailability.Available(1, 200, CheckedAt, Anonymous),
            AvailabilityStatus.Unavailable => DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, 1, 403, CheckedAt, Anonymous),
            _ => DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, 3, 503, CheckedAt, Anonymous),
        };

        Assert.Equal((confirmed, unavailable, unknown), (availability.IsConfirmed, availability.IsUnavailable, availability.IsUnknown));
    }

    // ---- Unavailable: подтверждённая недоступность версии в feed (ТЗ §9.5: package-level 403, 404, 410) ----

    [Theory]
    [InlineData(AvailabilityReason.Forbidden, 403)]
    [InlineData(AvailabilityReason.NotFound, 404)]
    [InlineData(AvailabilityReason.Gone, 410)]
    public void Package_level_403_404_and_410_are_Unavailable_with_their_own_reason(AvailabilityReason reason, int httpStatus)
    {
        var availability = DownloadAvailability.Unavailable(reason, attempts: 1, httpStatus, CheckedAt, Anonymous);

        Assert.Equal(AvailabilityStatus.Unavailable, availability.Status);
        Assert.Equal(reason, availability.Reason);
    }

    // Штатный 403 внутреннего feed на конкретный пакет — не глобальная ошибка авторизации: запись
    // описывает одну версию в одном feed и может измениться при refresh.
    [Fact]
    public void Forbidden_keeps_the_http_status_attempts_and_time_of_the_package_level_check()
    {
        var availability = DownloadAvailability.Unavailable(AvailabilityReason.Forbidden, attempts: 1, httpStatus: 403, CheckedAt, Anonymous);

        Assert.Equal(403, availability.HttpStatus);
        Assert.Equal(1, availability.Attempts);
        Assert.Equal(CheckedAt, availability.CheckedAt);
    }

    [Theory]
    [InlineData(AvailabilityReason.Forbidden, 404)]
    [InlineData(AvailabilityReason.NotFound, 403)]
    [InlineData(AvailabilityReason.Gone, 404)]
    [InlineData(AvailabilityReason.Forbidden, null)]
    public void Unavailable_requires_the_http_status_of_its_reason(AvailabilityReason reason, int? httpStatus)
        => Assert.Throws<ArgumentException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Unavailable, reason, 1, httpStatus, CheckedAt, Anonymous));

    [Theory]
    [InlineData(AvailabilityReason.Confirmed)]
    [InlineData(AvailabilityReason.AuthenticationFailed)]
    [InlineData(AvailabilityReason.SourceAccessDenied)]
    [InlineData(AvailabilityReason.TemporaryFailure)]
    [InlineData(AvailabilityReason.ProtocolError)]
    public void Unavailable_allows_no_reason_but_package_level_errors(AvailabilityReason reason)
        => Assert.Throws<ArgumentException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Unavailable, reason, 1, 200, CheckedAt, Anonymous));

    // ---- Unknown: проверка не выполнялась, не завершилась достоверно или устарела ----

    [Theory]
    [InlineData(AvailabilityReason.AuthenticationFailed, 401)]
    [InlineData(AvailabilityReason.SourceAccessDenied, 403)]
    [InlineData(AvailabilityReason.TemporaryFailure, 408)]
    [InlineData(AvailabilityReason.TemporaryFailure, 429)]
    [InlineData(AvailabilityReason.TemporaryFailure, 503)]
    [InlineData(AvailabilityReason.TemporaryFailure, null)]
    [InlineData(AvailabilityReason.ProtocolError, 200)]
    [InlineData(AvailabilityReason.Expired, 206)]
    [InlineData(AvailabilityReason.AccessContextMismatch, null)]
    public void Failed_unfinished_or_stale_checks_are_Unknown_with_their_reason(AvailabilityReason reason, int? httpStatus)
    {
        var availability = DownloadAvailability.Unknown(reason, attempts: 3, httpStatus, CheckedAt, Anonymous);

        Assert.Equal((AvailabilityStatus.Unknown, reason), (availability.Status, availability.Reason));
    }

    // Исчерпаны повторы при временной ошибке: Unknown, а не Unavailable — отсутствие версии не доказано.
    [Fact]
    public void TemporaryFailure_is_Unknown_even_after_many_attempts()
    {
        var availability = DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429, CheckedAt, Anonymous);

        Assert.Equal(AvailabilityStatus.Unknown, availability.Status);
    }

    [Fact]
    public void Unknown_record_keeps_attempts_http_status_and_time()
    {
        var availability = DownloadAvailability.Unknown(AvailabilityReason.TemporaryFailure, attempts: 3, httpStatus: 429, CheckedAt, Anonymous);

        Assert.Equal(3, availability.Attempts);
        Assert.Equal(429, availability.HttpStatus);
        Assert.Equal(CheckedAt, availability.CheckedAt);
    }

    [Theory]
    [InlineData(AvailabilityReason.Confirmed)]
    [InlineData(AvailabilityReason.Forbidden)]
    [InlineData(AvailabilityReason.NotFound)]
    [InlineData(AvailabilityReason.Gone)]
    public void Unknown_allows_no_reason_that_belongs_to_a_definite_result(AvailabilityReason reason)
        => Assert.Throws<ArgumentException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Unknown, reason, 1, 200, CheckedAt, Anonymous));

    // ---- Проверка не выполнялась ----

    [Fact]
    public void NotChecked_is_Unknown()
        => Assert.Equal(AvailabilityStatus.Unknown, DownloadAvailability.NotChecked(Anonymous).Status);

    [Fact]
    public void NotChecked_has_no_attempts_status_or_time()
    {
        var availability = DownloadAvailability.NotChecked(Anonymous);

        Assert.Equal(0, availability.Attempts);
        Assert.Null(availability.HttpStatus);
        Assert.Null(availability.CheckedAt);
    }

    // ---- Согласованность записи: фабрика не даёт создать противоречивое состояние ----

    [Fact]
    public void NotChecked_rejects_a_check_that_was_actually_performed()
        => Assert.Throws<ArgumentException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 3, 200, CheckedAt, Anonymous));

    [Theory]
    [InlineData(AvailabilityStatus.Available, AvailabilityReason.Forbidden)]
    [InlineData(AvailabilityStatus.Available, AvailabilityReason.TemporaryFailure)]
    [InlineData(AvailabilityStatus.Unavailable, AvailabilityReason.Confirmed)]
    [InlineData(AvailabilityStatus.Unavailable, AvailabilityReason.AuthenticationFailed)]
    [InlineData(AvailabilityStatus.Unavailable, AvailabilityReason.TemporaryFailure)]
    [InlineData(AvailabilityStatus.Unavailable, AvailabilityReason.SourceAccessDenied)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.Confirmed)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.Forbidden)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.NotFound)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.Gone)]
    public void Reason_must_match_the_status(AvailabilityStatus status, AvailabilityReason reason)
    {
        Assert.False(DownloadAvailability.IsReasonAllowed(status, reason));
        Assert.Throws<ArgumentException>(() => DownloadAvailability.Create(status, reason, 1, 200, CheckedAt, Anonymous));
    }

    [Fact]
    public void Every_reason_is_allowed_for_exactly_one_status()
    {
        foreach (var reason in Enum.GetValues<AvailabilityReason>())
        {
            var statuses = Enum.GetValues<AvailabilityStatus>()
                .Where(status => DownloadAvailability.IsReasonAllowed(status, reason))
                .ToArray();

            Assert.Single(statuses);
        }
    }

    [Theory]
    [InlineData(AvailabilityStatus.Available, AvailabilityReason.Confirmed, 200)]
    [InlineData(AvailabilityStatus.Unavailable, AvailabilityReason.Forbidden, 403)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.TemporaryFailure, 503)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.AuthenticationFailed, 401)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.SourceAccessDenied, 403)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.ProtocolError, 200)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.Expired, 206)]
    public void A_performed_check_requires_at_least_one_attempt(AvailabilityStatus status, AvailabilityReason reason, int httpStatus)
        => Assert.Throws<ArgumentException>(() => Create(status, reason, attempts: 0, httpStatus));

    [Theory]
    [InlineData(AvailabilityStatus.Available, AvailabilityReason.Confirmed, 200)]
    [InlineData(AvailabilityStatus.Unavailable, AvailabilityReason.Gone, 410)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.TemporaryFailure, 429)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.Expired, 206)]
    public void A_performed_check_requires_the_check_time(AvailabilityStatus status, AvailabilityReason reason, int httpStatus)
        => Assert.Throws<ArgumentException>(() => DownloadAvailability.Create(status, reason, 1, httpStatus, null, Anonymous));

    // Число попыток, HTTP-статус и время описывают одну проверку независимо от причины.
    [Theory]
    [InlineData(200, true)]
    [InlineData(200, false)]
    [InlineData(null, true)]
    public void Zero_attempts_mean_no_http_status_or_time_even_for_another_access_context(int? httpStatus, bool hasTime)
        => Assert.Throws<ArgumentException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Unknown, AvailabilityReason.AccessContextMismatch, 0, httpStatus, hasTime ? CheckedAt : null, Anonymous));

    [Theory]
    [InlineData(AvailabilityReason.AccessContextMismatch, 429)]
    [InlineData(AvailabilityReason.AccessContextMismatch, null)]
    public void Attempts_without_a_check_time_are_rejected_even_for_another_access_context(AvailabilityReason reason, int? httpStatus)
        => Assert.Throws<ArgumentException>(() => DownloadAvailability.Create(AvailabilityStatus.Unknown, reason, 3, httpStatus, null, Anonymous));

    [Fact]
    public void NotChecked_rejects_a_status_or_time_even_with_zero_attempts()
        => Assert.Throws<ArgumentException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, 0, null, CheckedAt, Anonymous));

    // Результат другого контекста доступа можно описать и без проверки в текущем контексте.
    [Fact]
    public void Another_access_context_result_may_come_without_any_check()
    {
        var availability = DownloadAvailability.Create(AvailabilityStatus.Unknown, AvailabilityReason.AccessContextMismatch, 0, null, null, Anonymous);

        Assert.Equal((AvailabilityStatus.Unknown, AvailabilityReason.AccessContextMismatch), (availability.Status, availability.Reason));
    }

    [Theory]
    [InlineData(AvailabilityStatus.Available, AvailabilityReason.Confirmed, 200)]
    [InlineData(AvailabilityStatus.Unavailable, AvailabilityReason.Forbidden, 403)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.NotChecked, null)]
    [InlineData(AvailabilityStatus.Unknown, AvailabilityReason.AccessContextMismatch, null)]
    public void Negative_attempts_are_rejected(AvailabilityStatus status, AvailabilityReason reason, int? httpStatus)
        => Assert.Throws<ArgumentException>(() => DownloadAvailability.Create(status, reason, -1, httpStatus, null, Anonymous));

    [Fact]
    public void Undefined_status_or_reason_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DownloadAvailability.Create((AvailabilityStatus)42, AvailabilityReason.Confirmed, 1, 200, CheckedAt, Anonymous));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DownloadAvailability.Create(AvailabilityStatus.Available, (AvailabilityReason)42, 1, 200, CheckedAt, Anonymous));
    }

    [Fact]
    public void NotChecked_rejects_a_null_context()
        => Assert.Throws<ArgumentNullException>(() => DownloadAvailability.NotChecked(null!));

    // ---- Контекст доступа ----

    [Fact]
    public void Results_of_different_access_contexts_are_not_equal()
    {
        var anonymous = DownloadAvailability.Available(attempts: 1, httpStatus: 206, CheckedAt, AccessContext.Anonymous);
        var internalUser = DownloadAvailability.Available(attempts: 1, httpStatus: 206, CheckedAt, AccessContext.Create("user:alice"));

        Assert.NotEqual(anonymous, internalUser);
    }

    [Fact]
    public void ToString_gives_status_and_reason()
        => Assert.Equal("Available/Confirmed", DownloadAvailability.Available(attempts: 1, httpStatus: 206, CheckedAt, Anonymous).ToString());
}
