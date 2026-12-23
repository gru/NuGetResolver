using NuGetResolver.Collector;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Политика повторов (ТЗ §9.6; задача 4, этап 2): экспоненциальная задержка с jitter на управляемых генераторе,
/// часах и ожидании — без реального ожидания.
/// </summary>
public sealed class RetryPolicyTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public void Defaults_are_three_attempts_one_second_thirty_seconds_and_thirty_seconds()
    {
        var policy = new RetryPolicy();

        Assert.Equal(3, policy.MaxAttempts);
        Assert.Equal(Second, policy.InitialDelay);
        Assert.Equal(TimeSpan.FromSeconds(30), policy.MaxDelay);
        Assert.Equal(TimeSpan.FromSeconds(30), policy.MaxRetryAfter);
    }

    [Fact]
    public void Backoff_doubles_each_attempt_and_is_capped_at_max_delay()
    {
        var policy = new RetryPolicy(random: () => 0.0);

        var delays = new[] { 1, 2, 3, 4, 5, 6, 7, 8 }
            .Select(policy.BackoffDelay)
            .ToArray();

        Assert.Equal(
            [.. new[] { 0.5, 1, 2, 4, 8, 15, 15, 15 }.Select(TimeSpan.FromSeconds)],
            delays);
    }

    [Theory]
    [InlineData(1, 0.0, 500)]
    [InlineData(2, 0.0, 1_000)]
    [InlineData(3, 0.0, 2_000)]
    [InlineData(1, 0.5, 750)]
    [InlineData(2, 0.5, 1_500)]
    [InlineData(1, 0.999_999, 999.9995)]
    [InlineData(3, 0.75, 3_500)]
    public void Delay_of_attempt_n_is_initial_times_two_to_the_n_minus_one_with_jitter_from_half_to_one(
        int failedAttempt,
        double sample,
        double expectedMilliseconds)
    {
        var policy = new RetryPolicy(random: () => sample);

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), policy.BackoffDelay(failedAttempt));
    }

    [Theory]
    [InlineData(1, 0.0)]
    [InlineData(1, 0.25)]
    [InlineData(2, 0.5)]
    [InlineData(4, 0.9)]
    [InlineData(7, 0.999_999)]
    public void Jitter_keeps_the_delay_within_half_to_one_of_the_base(int attemptSeed, double sample)
    {
        var policy = new RetryPolicy(initialDelay: TimeSpan.FromSeconds(4), maxDelay: TimeSpan.FromDays(1), random: () => sample);
        var baseline = TimeSpan.FromSeconds(4) * Math.Pow(2, attemptSeed);

        var delay = policy.BackoffDelay(attemptSeed + 1);

        Assert.InRange(delay, TimeSpan.FromTicks((long)(baseline.Ticks * 0.5)), TimeSpan.FromTicks(baseline.Ticks - 1));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    [InlineData(-0.5)]
    [InlineData(double.NaN)]
    public void A_generator_outside_the_unit_interval_cannot_push_the_delay_out_of_half_to_one(double sample)
    {
        var policy = new RetryPolicy(random: () => sample);

        var delay = policy.BackoffDelay(1);

        Assert.InRange(delay, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1_000) - TimeSpan.FromTicks(1));
    }

    [Fact]
    public void Max_delay_caps_the_backoff()
    {
        var policy = new RetryPolicy(initialDelay: TimeSpan.FromSeconds(20), maxDelay: TimeSpan.FromSeconds(30), random: () => 1.0);

        Assert.Equal(TimeSpan.FromSeconds(20) - TimeSpan.FromTicks(1), policy.BackoffDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1), policy.BackoffDelay(2));
    }

    [Fact]
    public void Max_delay_caps_the_backoff_below_the_base()
    {
        var policy = new RetryPolicy(initialDelay: TimeSpan.FromSeconds(20), maxDelay: TimeSpan.FromSeconds(30), random: () => 0.0);

        Assert.Equal(TimeSpan.FromSeconds(15), policy.BackoffDelay(2));
    }

    [Fact]
    public void Backoff_of_a_huge_attempt_number_does_not_overflow()
    {
        var policy = new RetryPolicy();

        Assert.True(policy.BackoffDelay(int.MaxValue) <= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Backoff_rejects_attempt_numbers_below_one()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy().BackoffDelay(0));

    // ---- Retry-After ----

    [Fact]
    public void T33_Retry_After_in_seconds_raises_the_delay_to_the_server_value()
    {
        var policy = new RetryPolicy(random: () => 0.0);

        Assert.Equal(TimeSpan.FromSeconds(5), policy.DelayBeforeRetry(failedAttempt: 1, retryAfter: "5"));
        Assert.Equal(TimeSpan.FromSeconds(5), policy.DelayBeforeRetry(failedAttempt: 2, retryAfter: " 5 "));
    }

    [Fact]
    public void T33_Retry_After_below_the_backoff_does_not_shorten_the_delay()
    {
        var policy = new RetryPolicy(random: () => 0.0);

        Assert.Equal(TimeSpan.FromMilliseconds(2_000), policy.DelayBeforeRetry(failedAttempt: 3, retryAfter: "1"));
        Assert.Equal(TimeSpan.FromMilliseconds(500), policy.DelayBeforeRetry(failedAttempt: 1, retryAfter: "0"));
    }

    [Theory]
    [InlineData("Tue, 22 Dec 2026 10:00:07 GMT", 7)]
    [InlineData("Tue, 22 Dec 2026 12:00:07 GMT", 7_207)]
    public void T33_Retry_After_as_http_date_is_measured_from_the_injected_clock(string httpDate, int expectedSeconds)
    {
        var clock = new FakeClock(CollectorTest.Now);
        var policy = new RetryPolicy(now: clock.Read, random: () => 0.0);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), policy.ParseRetryAfter(httpDate));
    }

    [Fact]
    public void T33_Retry_After_as_http_date_sets_the_delay_until_that_moment()
    {
        var clock = new FakeClock(CollectorTest.Now);
        var policy = new RetryPolicy(now: clock.Read, random: () => 0.0);

        Assert.Equal(TimeSpan.FromSeconds(7), policy.DelayBeforeRetry(failedAttempt: 2, retryAfter: "Tue, 22 Dec 2026 10:00:07 GMT"));
    }

    [Fact]
    public void T33_Retry_After_obsolete_http_date_formats_are_understood_as_gmt()
    {
        var clock = new FakeClock(new DateTimeOffset(1994, 11, 6, 8, 49, 40, TimeSpan.Zero));
        var policy = new RetryPolicy(now: clock.Read, random: () => 0.0);

        Assert.Equal(TimeSpan.FromSeconds(3), policy.ParseRetryAfter("Sunday, 06-Nov-94 08:49:43 GMT"));
        Assert.Equal(TimeSpan.FromSeconds(3), policy.ParseRetryAfter("Sun Nov  6 08:49:43 1994"));
        Assert.Equal(TimeSpan.FromSeconds(3), policy.ParseRetryAfter("Sun Nov 6 08:49:43 1994"));
    }

    [Fact]
    public void T33_Retry_After_date_in_the_past_does_not_remove_the_backoff()
    {
        var clock = new FakeClock(CollectorTest.Now);
        var policy = new RetryPolicy(now: clock.Read, random: () => 0.0);

        Assert.Equal(TimeSpan.FromMilliseconds(500), policy.DelayBeforeRetry(1, "Wed, 21 Oct 2015 07:28:00 GMT"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("junk")]
    [InlineData("-5")]
    [InlineData("1, 2")]
    [InlineData("5s")]
    public void An_invalid_Retry_After_is_ignored_and_the_backoff_stays(string? retryAfter)
    {
        var policy = new RetryPolicy(random: () => 0.0);

        Assert.Equal(TimeSpan.FromMilliseconds(500), policy.DelayBeforeRetry(1, retryAfter));
    }

    [Theory]
    [InlineData("31")]
    [InlineData("3600")]
    [InlineData("99999999999999999999")]
    [InlineData("Tue, 22 Dec 2026 10:00:31 GMT")]
    public void T33_Retry_After_above_the_limit_stops_instead_of_waiting_or_retrying_early(string retryAfter)
    {
        var clock = new FakeClock(CollectorTest.Now);
        var policy = new RetryPolicy(now: clock.Read, random: () => 0.0);

        Assert.Null(policy.DelayBeforeRetry(failedAttempt: 1, retryAfter));
    }

    [Fact]
    public void T33_Retry_After_exactly_at_the_limit_is_still_waited()
    {
        var policy = new RetryPolicy(random: () => 0.0);

        Assert.Equal(TimeSpan.FromSeconds(30), policy.DelayBeforeRetry(1, "30"));
    }

    [Fact]
    public void ParseRetryAfter_returns_null_for_absent_and_a_value_for_a_number_of_seconds()
    {
        var policy = new RetryPolicy();

        Assert.Null(policy.ParseRetryAfter(null));
        Assert.Equal(TimeSpan.Zero, policy.ParseRetryAfter("0"));
        Assert.Equal(TimeSpan.FromSeconds(120), policy.ParseRetryAfter("120"));
    }

    // ---- Валидация ----

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Attempts_must_be_at_least_one(int maxAttempts)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy(maxAttempts));

    [Fact]
    public void Delays_cannot_be_negative()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy(initialDelay: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy(maxDelay: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy(maxRetryAfter: TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Max_delay_cannot_be_below_the_initial_delay()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new RetryPolicy(initialDelay: TimeSpan.FromSeconds(10), maxDelay: TimeSpan.FromSeconds(5)));

    // ---- Ожидание отзывается токеном ----

    [Fact]
    public async Task Wait_passes_the_delay_and_the_token_to_the_injected_wait()
    {
        var seen = default((TimeSpan Delay, CancellationToken Token));
        var policy = new RetryPolicy(delay: (delay, token) =>
        {
            seen = (delay, token);
            return Task.CompletedTask;
        });
        using var cancellation = new CancellationTokenSource();

        await policy.WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token);

        Assert.Equal((TimeSpan.FromSeconds(2), cancellation.Token), seen);
    }

    [Fact]
    public async Task T39_Cancellation_during_the_wait_ends_with_OperationCanceledException()
    {
        var delay = new FakeDelay { BlockUntilCancelled = true };
        var policy = new RetryPolicy(delay: delay.Wait);
        using var cancellation = new CancellationTokenSource();
        var waiting = policy.WaitAsync(TimeSpan.FromSeconds(1), cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal([TimeSpan.FromSeconds(1)], delay.Delays);
    }

    [Fact]
    public async Task Wait_rejects_a_negative_delay()
        => await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new RetryPolicy().WaitAsync(TimeSpan.FromSeconds(-1), CancellationToken.None));
}
