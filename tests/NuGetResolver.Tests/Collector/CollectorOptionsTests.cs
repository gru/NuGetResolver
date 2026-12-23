using NuGetResolver.Collector;
using NuGetResolver.Domain;
using NuGetResolver.Solver;
using NuGetResolver.Storage;
using NuGetResolver.Tests.Storage;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Настройки сбора (задача 4, этап 3; ТЗ §9.4 п. 7, §9.6, §12): умолчания, проверка аргументов до любого обращения к
/// сети и кешу, правило контекста доступа — идентификатор не выводится из секрета — и его связь с политикой чтения
/// offline-режима.
/// </summary>
public sealed class CollectorOptionsTests
{
    private static readonly SourceConfig Public = new("public", new Uri("https://feeds.example.com/public/v3/index.json"), Authenticated: false);

    private static readonly SourceConfig Closed = new("closed", new Uri("https://feeds.example.com/closed/v3/index.json"), Authenticated: true);

    private static Credentials Pair() => new(CollectorTest.CanaryUser, CollectorTest.CanaryPassword);

    // ---- Умолчания ----

    [Fact]
    public void Defaults_follow_the_spec()
    {
        var options = new CollectorOptions("cache", [Public], new FakeTransport());

        Assert.Equal(4, options.MaxParallelism);
        Assert.Equal(CollectorOptions.DefaultMaxParallelism, options.MaxParallelism);
        Assert.Equal(10, options.MaxRounds);
        Assert.Equal(TimeSpan.FromHours(24), options.AvailabilityTtl);
        Assert.Equal(TimeSpan.FromMinutes(10), options.OverallTimeout);
        Assert.Equal(AccessContext.Anonymous, options.AccessContext);
        Assert.Equal(SourcePriorityPolicy.ExplicitPriority, options.SourcePriority);
        Assert.Equal(RetryPolicy.DefaultMaxAttempts, options.RetryPolicy.MaxAttempts);
        Assert.Equal(RetryPolicy.DefaultInitialDelay, options.RetryPolicy.InitialDelay);
        Assert.Equal(RetryPolicy.DefaultMaxDelay, options.RetryPolicy.MaxDelay);
        Assert.Equal(RetryPolicy.DefaultMaxRetryAfter, options.RetryPolicy.MaxRetryAfter);
        Assert.Null(options.SearchOptions);
        Assert.Null(options.Credentials);
        Assert.Equal([Public], options.Sources);
        Assert.Equal("cache", options.CachePath);
        Assert.Equal(CollectorOptions.DefaultMetadataTtl, options.MetadataTtl);
        Assert.Equal(TimeSpan.FromHours(24), options.MetadataTtl);
        Assert.Null(options.LogSink);
    }

    [Fact]
    public void The_metadata_lifetime_is_configurable_zero_and_infinite_are_valid_and_negative_is_refused()
    {
        Assert.Equal(TimeSpan.Zero, new CollectorOptions("cache", [Public], new FakeTransport(), metadataTtl: TimeSpan.Zero).MetadataTtl);
        Assert.Equal(Timeout.InfiniteTimeSpan, new CollectorOptions("cache", [Public], new FakeTransport(), metadataTtl: Timeout.InfiniteTimeSpan).MetadataTtl);
        Assert.Equal(TimeSpan.FromHours(3), new CollectorOptions("cache", [Public], new FakeTransport(), metadataTtl: TimeSpan.FromHours(3)).MetadataTtl);

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => new CollectorOptions("cache", [Public], new FakeTransport(), metadataTtl: TimeSpan.FromSeconds(-1)));

        Assert.Equal("metadataTtl", exception.ParamName);
    }

    [Fact]
    public void The_log_sink_is_kept_as_given()
    {
        Action<CollectLogEntry> sink = static _ => { };

        Assert.Equal(sink, new CollectorOptions("cache", [Public], new FakeTransport(), logSink: sink).LogSink);
    }

    [Fact]
    public void The_default_retry_policy_shares_the_injected_clock()
    {
        var clock = new FakeClock(CollectorScenario.Started);

        var options = new CollectorOptions("cache", [Public], new FakeTransport(), now: clock.Read);

        Assert.Equal(CollectorScenario.Started, options.Now());
        Assert.Equal(CollectorScenario.Started, options.RetryPolicy.Now());
    }

    [Fact]
    public void Sources_are_copied_and_ordered_by_declaration()
    {
        var sources = new List<SourceConfig> { Closed, Public };

        var options = new CollectorOptions("cache", sources, new FakeTransport());
        sources.Clear();

        Assert.Equal([Closed, Public], options.Sources);
        Assert.Equal([Closed.ToSource(), Public.ToSource()], options.Sources.Select(static source => source.ToSource()).ToArray());
    }

    // ---- Контекст доступа ----

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, "anonymous", true)]
    [InlineData(false, "user:alice", false)]
    [InlineData(true, null, false)]
    [InlineData(true, "anonymous", false)]
    [InlineData(true, "user:alice", true)]
    public void The_access_context_is_anonymous_without_credentials_and_an_explicit_identifier_with_them(bool withCredentials, string? contextId, bool accepted)
    {
        var transport = new FakeTransport();
        var context = contextId is null ? null : AccessContext.Create(contextId);
        Credentials? credentials = withCredentials ? Pair() : null;

        if (!accepted)
        {
            var exception = Assert.Throws<ArgumentException>(() => new CollectorOptions("cache", [Public], transport, credentials, context));
            CollectorTest.AssertNoSecrets(exception.ToString());
            Assert.Empty(transport.Requests);
            return;
        }

        var options = new CollectorOptions("cache", [Public], transport, credentials, context);
        Assert.Equal(contextId is null or "anonymous" ? AccessContext.Anonymous : context, options.AccessContext);
        Assert.Equal(credentials, options.Credentials);
    }

    [Fact]
    public void Credentials_without_an_identifier_are_refused_and_the_message_names_neither_the_secret_nor_its_parts()
    {
        var exception = Assert.Throws<ArgumentException>(() => new CollectorOptions("cache", [Public], new FakeTransport(), Pair(), accessContext: null));

        Assert.Equal("accessContext", exception.ParamName);
        Assert.Contains("явный идентификатор контекста доступа", exception.Message, StringComparison.Ordinal);
        Assert.Contains("не выводится из секрета", exception.Message, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(exception.ToString());
    }

    [Fact]
    public void The_identifier_is_never_derived_from_the_secret()
    {
        // Одинаково заданная пара даёт тот же идентификатор, что и явно указанный вызывающим кодом: Collector его не
        // строит — ни хешем, ни из имени пользователя.
        var explicitOptions = new CollectorOptions("cache", [Public], new FakeTransport(), Pair(), AccessContext.Create("team:ci-7"));

        Assert.Equal(AccessContext.Create("team:ci-7"), explicitOptions.AccessContext);
        Assert.NotEqual(CollectorTest.CanaryUser, explicitOptions.AccessContext.Id);
    }

    // ---- Источники ----

    [Theory]
    [InlineData("empty")]
    [InlineData("null-element")]
    [InlineData("relative")]
    [InlineData("ftp")]
    [InlineData("userinfo")]
    [InlineData("query")]
    [InlineData("fragment")]
    [InlineData("duplicate")]
    [InlineData("case-variant")]
    [InlineData("blank-name")]
    public void Invalid_sources_are_refused_before_any_request(string invalid)
    {
        var transport = new FakeTransport();
        List<SourceConfig> sources = invalid switch
        {
            "empty" => [],
            "null-element" => [null!],
            "relative" => [new SourceConfig("feed", new Uri("/v3/index.json", UriKind.Relative), false)],
            "ftp" => [new SourceConfig("feed", new Uri($"ftp://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feeds.example.com/v3/index.json?token={CollectorTest.CanaryPassword}"), false)],
            "userinfo" => [new SourceConfig("feed", new Uri($"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feeds.example.com/v3/index.json"), false)],
            "query" => [new SourceConfig("feed", new Uri($"https://feeds.example.com/v3/index.json?token={CollectorTest.CanaryPassword}"), false)],
            "fragment" => [new SourceConfig("feed", new Uri($"https://feeds.example.com/v3/index.json#{CollectorTest.CanaryPassword}"), false)],
            "duplicate" => [Public, Public],
            "case-variant" => [Public, Public with { Name = "PUBLIC" }],
            _ => [Public with { Name = " " }],
        };

        var exception = Assert.ThrowsAny<ArgumentException>(() => new CollectorOptions("cache", sources, transport));

        Assert.Equal("sources", exception.ParamName);
        CollectorTest.AssertNoSecrets(exception.ToString());
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public void An_authenticated_feed_over_http_is_refused_with_credentials_and_allowed_without_them()
    {
        var http = new SourceConfig("closed", new Uri("http://feeds.example.com/closed/v3/index.json"), Authenticated: true);

        var exception = Assert.Throws<ArgumentException>(() => new CollectorOptions("cache", [http], new FakeTransport(), Pair(), AccessContext.Create("user:alice")));
        Assert.Contains("https", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("user:alice", exception.Message, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(exception.ToString());

        var allowed = new CollectorOptions("cache", [http], new FakeTransport());
        Assert.True(Assert.Single(allowed.Sources).Authenticated);
    }

    // ---- Числовые пределы ----

    [Theory]
    [InlineData("availabilityTtl", -1)]
    [InlineData("maxParallelism", 0)]
    [InlineData("maxParallelism", -1)]
    [InlineData("overallTimeout", 0)]
    [InlineData("overallTimeout", -1)]
    [InlineData("maxRounds", -1)]
    public void Non_positive_limits_are_refused(string parameter, int value)
    {
        var exception = Assert.ThrowsAny<ArgumentOutOfRangeException>(() => new CollectorOptions(
            "cache",
            [Public],
            new FakeTransport(),
            availabilityTtl: parameter == "availabilityTtl" ? TimeSpan.FromSeconds(value) : null,
            maxParallelism: parameter == "maxParallelism" ? value : CollectorOptions.DefaultMaxParallelism,
            overallTimeout: parameter == "overallTimeout" ? TimeSpan.FromSeconds(value) : null,
            maxRounds: parameter == "maxRounds" ? value : CollectorOptions.DefaultMaxRounds));

        Assert.Equal(parameter, exception.ParamName);
    }

    [Fact]
    public void Zero_rounds_zero_ttl_and_an_infinite_timeout_are_valid_limits()
    {
        var options = new CollectorOptions("cache", [Public], new FakeTransport(), availabilityTtl: TimeSpan.Zero, maxRounds: 0, overallTimeout: Timeout.InfiniteTimeSpan);

        Assert.Equal(TimeSpan.Zero, options.AvailabilityTtl);
        Assert.Equal(0, options.MaxRounds);
        Assert.Equal(Timeout.InfiniteTimeSpan, options.OverallTimeout);
    }

    [Fact]
    public void A_blank_cache_path_and_null_arguments_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new CollectorOptions(" ", [Public], new FakeTransport()));
        Assert.Throws<ArgumentNullException>(() => new CollectorOptions("cache", null!, new FakeTransport()));
        Assert.Throws<ArgumentNullException>(() => new CollectorOptions("cache", [Public], null!));
    }

    // ---- nuget.org и политика чтения ----

    [Fact]
    public void The_public_nuget_org_feed_is_available_as_a_single_source_without_duplicating_its_address()
    {
        var source = SourceConfig.NuGetOrg;

        Assert.Equal("nuget.org", source.Name);
        Assert.Equal(new Uri("https://api.nuget.org/v3/index.json"), source.Url);
        Assert.False(source.Authenticated);
        Assert.Equal(CacheTestWrite.NuGetOrg, source.ToSource());
        Assert.Equal("nuget.org (https://api.nuget.org/v3/index.json)", source.ToString());
    }

    [Fact]
    public void SourceConfig_prints_a_safe_address()
    {
        var source = new SourceConfig("feed", new Uri($"https://{CollectorTest.CanaryUser}:{CollectorTest.CanaryPassword}@feeds.example.com/v3/index.json?token={CollectorTest.CanaryPassword}#frag"), false);

        Assert.Equal("feed (https://feeds.example.com/v3/index.json)", source.ToString());
        CollectorTest.AssertNoSecrets(source.ToString());
    }

    [Fact]
    public void The_snapshot_policy_carries_the_context_the_ttl_and_the_explicit_priority()
    {
        var clock = new FakeClock(CollectorScenario.Started);
        var options = new CollectorOptions("cache", [Closed, Public], new FakeTransport(), Pair(), AccessContext.Create("user:alice"), availabilityTtl: TimeSpan.FromHours(3), now: clock.Read);

        var policy = options.CreateSnapshotPolicy();

        Assert.Equal(new SnapshotPolicy(AccessContext.Create("user:alice"), TimeSpan.FromHours(3), CollectorScenario.Started, SourcePriorityPolicy.ExplicitPriority), policy);
    }
}
