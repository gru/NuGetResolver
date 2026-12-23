using NuGetResolver.Collector;
using NuGetResolver.Domain;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Классификация HTTP-ответов по типу endpoint (ТЗ §9.5; задача 4, этап 2, таблица): каждая строка таблицы —
/// отдельный случай; вердикты — чистые значения, итог обмена (<see cref="HttpFailure"/>) не раскрывает секретов.
/// </summary>
public sealed class HttpClassifierTests
{
    /// <summary>
    /// Прочие ответы, которые таблица относит к «прочие 4xx/5xx, некорректный ответ»: другие 2xx, все 3xx (redirect
    /// до классификации обрабатывается вручную и окончательным вердиктом бывает только как ProtocolError), прочие
    /// 4xx/5xx, информационные 1xx и коды вне диапазона — для каждого типа endpoint.
    /// </summary>
    public static TheoryData<HttpEndpointKind, int> UnexpectedResponses()
    {
        var data = new TheoryData<HttpEndpointKind, int>();
        int[] statuses =
        [
            0, 99, 100, 101, 201, 202, 203, 204, 226,
            300, 301, 302, 303, 304, 305, 306, 307, 308,
            400, 402, 406, 407, 409, 412, 413, 415, 418, 422, 428, 431, 451,
            501, 505, 506, 507, 508, 510, 511, 600, 999,
        ];
        foreach (var endpoint in new[] { HttpEndpointKind.ServiceIndex, HttpEndpointKind.PackageMetadata, HttpEndpointKind.PackageContent })
        {
            foreach (var status in statuses)
            {
                data.Add(endpoint, status);
            }
        }

        return data;
    }

    // ---- Таблица классификации: каждая строка — отдельный случай ----

    [Theory]
    [InlineData(HttpEndpointKind.ServiceIndex, 200, "Ok")]
    [InlineData(HttpEndpointKind.ServiceIndex, 206, "Ok")]
    [InlineData(HttpEndpointKind.PackageMetadata, 200, "Ok")]
    [InlineData(HttpEndpointKind.PackageMetadata, 206, "Ok")]
    [InlineData(HttpEndpointKind.PackageContent, 200, "Ok")]
    [InlineData(HttpEndpointKind.PackageContent, 206, "Ok")]
    [InlineData(HttpEndpointKind.ServiceIndex, 401, "AuthenticationFailed")]
    [InlineData(HttpEndpointKind.PackageMetadata, 401, "AuthenticationFailed")]
    [InlineData(HttpEndpointKind.PackageContent, 401, "AuthenticationFailed")]
    [InlineData(HttpEndpointKind.ServiceIndex, 403, "SourceUnavailable:SourceAccessDenied")]
    [InlineData(HttpEndpointKind.PackageMetadata, 403, "Unavailable:Forbidden")]
    [InlineData(HttpEndpointKind.PackageContent, 403, "Unavailable:Forbidden")]
    [InlineData(HttpEndpointKind.ServiceIndex, 404, "SourceUnavailable:SourceError")]
    [InlineData(HttpEndpointKind.ServiceIndex, 410, "SourceUnavailable:SourceError")]
    [InlineData(HttpEndpointKind.PackageMetadata, 404, "Unavailable:NotFound")]
    [InlineData(HttpEndpointKind.PackageMetadata, 410, "Unavailable:Gone")]
    [InlineData(HttpEndpointKind.PackageContent, 404, "Unavailable:NotFound")]
    [InlineData(HttpEndpointKind.PackageContent, 410, "Unavailable:Gone")]
    [InlineData(HttpEndpointKind.ServiceIndex, 416, "ProtocolError")]
    [InlineData(HttpEndpointKind.ServiceIndex, 405, "ProtocolError")]
    [InlineData(HttpEndpointKind.PackageMetadata, 416, "ProtocolError")]
    [InlineData(HttpEndpointKind.PackageMetadata, 405, "ProtocolError")]
    [InlineData(HttpEndpointKind.PackageContent, 416, "RetryPlainGet")]
    [InlineData(HttpEndpointKind.PackageContent, 405, "RetryPlainGet")]
    [InlineData(HttpEndpointKind.ServiceIndex, 408, "Retry")]
    [InlineData(HttpEndpointKind.ServiceIndex, 429, "Retry")]
    [InlineData(HttpEndpointKind.ServiceIndex, 500, "Retry")]
    [InlineData(HttpEndpointKind.ServiceIndex, 502, "Retry")]
    [InlineData(HttpEndpointKind.ServiceIndex, 503, "Retry")]
    [InlineData(HttpEndpointKind.ServiceIndex, 504, "Retry")]
    [InlineData(HttpEndpointKind.PackageMetadata, 408, "Retry")]
    [InlineData(HttpEndpointKind.PackageMetadata, 429, "Retry")]
    [InlineData(HttpEndpointKind.PackageMetadata, 500, "Retry")]
    [InlineData(HttpEndpointKind.PackageMetadata, 502, "Retry")]
    [InlineData(HttpEndpointKind.PackageMetadata, 503, "Retry")]
    [InlineData(HttpEndpointKind.PackageMetadata, 504, "Retry")]
    [InlineData(HttpEndpointKind.PackageContent, 408, "Retry")]
    [InlineData(HttpEndpointKind.PackageContent, 429, "Retry")]
    [InlineData(HttpEndpointKind.PackageContent, 500, "Retry")]
    [InlineData(HttpEndpointKind.PackageContent, 502, "Retry")]
    [InlineData(HttpEndpointKind.PackageContent, 503, "Retry")]
    [InlineData(HttpEndpointKind.PackageContent, 504, "Retry")]
    public void Classification_table_maps_each_status_to_the_verdict_of_its_endpoint(HttpEndpointKind endpoint, int statusCode, string expected)
        => Assert.Equal(Expected(expected), HttpClassifier.Classify(endpoint, statusCode));

    [Theory]
    [MemberData(nameof(UnexpectedResponses))]
    public void Other_statuses_are_ProtocolError_and_never_mean_absence(HttpEndpointKind endpoint, int statusCode)
        => Assert.Equal(new HttpVerdict.ProtocolError(), HttpClassifier.Classify(endpoint, statusCode));

    [Theory]
    [InlineData(HttpEndpointKind.ServiceIndex, 501)]
    [InlineData(HttpEndpointKind.PackageMetadata, 400)]
    [InlineData(HttpEndpointKind.PackageContent, 407)]
    public void ProtocolError_carries_no_availability_reason(HttpEndpointKind endpoint, int statusCode)
    {
        // Ошибка запроса, прокси или протокола не приравнивается к отсутствию пакета: вердикт — не Unavailable.
        var verdict = HttpClassifier.Classify(endpoint, statusCode);

        Assert.False(verdict is HttpVerdict.Unavailable or HttpVerdict.SourceUnavailable);
    }

    [Fact]
    public void Classify_is_a_pure_function_of_endpoint_and_status()
    {
        var first = HttpClassifier.Classify(HttpEndpointKind.ServiceIndex, 403);
        _ = HttpClassifier.Classify(HttpEndpointKind.ServiceIndex, 401);
        _ = HttpClassifier.Classify(HttpEndpointKind.PackageContent, 403);

        var second = HttpClassifier.Classify(HttpEndpointKind.ServiceIndex, 403);

        Assert.Equal(first, second);
        Assert.Equal(new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceAccessDenied), second);
        Assert.NotSame(first, second);
    }

    [Fact]
    public void Classify_rejects_an_unknown_endpoint()
        => Assert.Throws<ArgumentOutOfRangeException>(() => HttpClassifier.Classify((HttpEndpointKind)42, 200));

    [Fact]
    public void T27_403_on_a_package_resource_is_package_unavailability_not_a_source_auth_failure()
    {
        // ТЗ §9.5: 403 на конкретный пакет — не ошибка авторизации всего источника.
        var content = HttpClassifier.Classify(HttpEndpointKind.PackageContent, 403);
        var metadata = HttpClassifier.Classify(HttpEndpointKind.PackageMetadata, 403);

        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.Forbidden), content);
        Assert.Equal(new HttpVerdict.Unavailable(AvailabilityReason.Forbidden), metadata);
    }

    [Fact]
    public void T30_403_on_the_service_index_is_SourceAccessDenied()
        => Assert.Equal(
            new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceAccessDenied),
            HttpClassifier.Classify(HttpEndpointKind.ServiceIndex, 403));

    [Fact]
    public void T29_401_is_never_a_missing_version()
    {
        foreach (var endpoint in new[] { HttpEndpointKind.ServiceIndex, HttpEndpointKind.PackageMetadata, HttpEndpointKind.PackageContent })
        {
            var verdict = HttpClassifier.Classify(endpoint, 401);

            Assert.Equal(new HttpVerdict.AuthenticationFailed(), verdict);
            Assert.False(verdict is HttpVerdict.Unavailable);
        }
    }

    [Theory]
    [InlineData(HttpEndpointKind.ServiceIndex, 404)]
    [InlineData(HttpEndpointKind.ServiceIndex, 410)]
    public void T30_404_and_410_on_the_service_index_are_source_errors_not_empty_feeds(HttpEndpointKind endpoint, int statusCode)
    {
        // «На service index или общем endpoint — ошибка источника, не отсутствие пакетов.»
        var verdict = HttpClassifier.Classify(endpoint, statusCode);

        Assert.Equal(new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceError), verdict);
        Assert.False(verdict is HttpVerdict.Unavailable);
    }

    // ---- Вердикты: значения согласованы с причинами домена ----

    [Theory]
    [InlineData(AvailabilityReason.Confirmed)]
    [InlineData(AvailabilityReason.AuthenticationFailed)]
    [InlineData(AvailabilityReason.SourceAccessDenied)]
    [InlineData(AvailabilityReason.TemporaryFailure)]
    [InlineData(AvailabilityReason.ProtocolError)]
    [InlineData(AvailabilityReason.NotChecked)]
    [InlineData(AvailabilityReason.Expired)]
    [InlineData(AvailabilityReason.AccessContextMismatch)]
    [InlineData(AvailabilityReason.Corrupted)]
    public void Unavailable_verdict_accepts_only_package_level_reasons(AvailabilityReason reason)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new HttpVerdict.Unavailable(reason));

    [Theory]
    [InlineData(AvailabilityReason.Forbidden)]
    [InlineData(AvailabilityReason.NotFound)]
    [InlineData(AvailabilityReason.Gone)]
    public void Unavailable_verdict_keeps_the_reason(AvailabilityReason reason)
        => Assert.Equal(reason, new HttpVerdict.Unavailable(reason).Reason);

    [Theory]
    [InlineData(MetadataUnavailableReason.NotCollected)]
    [InlineData(MetadataUnavailableReason.Corrupted)]
    [InlineData(MetadataUnavailableReason.Expired)]
    public void SourceUnavailable_verdict_rejects_reasons_that_are_not_failed_attempts(MetadataUnavailableReason reason)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new HttpVerdict.SourceUnavailable(reason));

    [Theory]
    [InlineData(MetadataUnavailableReason.SourceAccessDenied)]
    [InlineData(MetadataUnavailableReason.AuthenticationFailed)]
    [InlineData(MetadataUnavailableReason.TemporaryFailure)]
    [InlineData(MetadataUnavailableReason.SourceError)]
    public void SourceUnavailable_verdict_accepts_failed_attempt_reasons(MetadataUnavailableReason reason)
        => Assert.Equal(reason, new HttpVerdict.SourceUnavailable(reason).Reason);

    [Theory]
    [InlineData("SourceUnavailable:SourceAccessDenied", MetadataUnavailableReason.SourceAccessDenied)]
    [InlineData("SourceUnavailable:SourceError", MetadataUnavailableReason.SourceError)]
    [InlineData("AuthenticationFailed", MetadataUnavailableReason.AuthenticationFailed)]
    [InlineData("Retry", MetadataUnavailableReason.TemporaryFailure)]
    [InlineData("ProtocolError", MetadataUnavailableReason.SourceError)]
    [InlineData("Unavailable:NotFound", MetadataUnavailableReason.SourceError)]
    public void Metadata_reason_follows_the_verdict(string code, MetadataUnavailableReason reason)
        => Assert.Equal(reason, HttpClassifier.MetadataReasonOf(Expected(code)));

    // ---- Итог обмена ----

    [Theory]
    [InlineData("Ok")]
    [InlineData("RetryPlainGet")]
    public void HttpFailure_rejects_intermediate_verdicts(string code)
        => Assert.Throws<ArgumentException>(() => Failure(Expected(code), attempts: 1));

    [Fact]
    public void HttpFailure_rejects_an_exchange_without_a_single_attempt()
        => Assert.Throws<ArgumentException>(() => Failure(new HttpVerdict.AuthenticationFailed(), attempts: 0));

    [Fact]
    public void HttpFailure_describes_the_exchange_without_query_userinfo_or_headers()
    {
        var failure = new HttpFailure(
            new HttpVerdict.Unavailable(AvailabilityReason.Forbidden),
            HttpEndpointKind.PackageContent,
            new Uri("https://CANARY_USER:CANARY_PASSWORD@feed.example:8443/pkg/a/1.0.0/a.nupkg?sig=QUERY-SECRET#frag"),
            attempts: 2,
            httpStatus: 403,
            detail: "деталь");

        var text = failure.Describe();

        Assert.Contains("PackageContent", text, StringComparison.Ordinal);
        Assert.Contains("HTTP 403", text, StringComparison.Ordinal);
        Assert.Contains("попыток: 2", text, StringComparison.Ordinal);
        Assert.Contains("https://feed.example:8443/pkg/a/1.0.0/a.nupkg", text, StringComparison.Ordinal);
        Assert.DoesNotContain("QUERY-SECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("frag", text, StringComparison.Ordinal);
        Assert.Equal(text, failure.ToString());
        CollectorTest.AssertNoSecrets(failure.ToString(), failure.Detail);
    }

    [Fact]
    public void HttpFailure_turns_into_the_unavailable_source_state()
    {
        var failure = Failure(new HttpVerdict.SourceUnavailable(MetadataUnavailableReason.SourceAccessDenied), attempts: 1, status: 403);

        var state = Assert.IsType<SourceState.Unavailable>(failure.ToSourceState());

        Assert.Equal(MetadataUnavailableReason.SourceAccessDenied, state.Reason);
        Assert.Equal(failure.Describe(), state.Detail);
    }

    [Fact]
    public void Exhausted_retries_turn_into_TemporaryFailure_of_the_source()
    {
        var failure = Failure(new HttpVerdict.Retry(), attempts: 3);

        Assert.Equal(MetadataUnavailableReason.TemporaryFailure, failure.MetadataReason);
        Assert.Equal(MetadataUnavailableReason.TemporaryFailure, failure.ToSourceState().Reason);
    }

    internal static HttpVerdict Expected(string code) => code switch
    {
        "Ok" => new HttpVerdict.Ok(),
        "Retry" => new HttpVerdict.Retry(),
        "RetryPlainGet" => new HttpVerdict.RetryPlainGet(),
        "AuthenticationFailed" => new HttpVerdict.AuthenticationFailed(),
        "ProtocolError" => new HttpVerdict.ProtocolError(),
        _ when code.StartsWith("Unavailable:", StringComparison.Ordinal) =>
            new HttpVerdict.Unavailable(Enum.Parse<AvailabilityReason>(code["Unavailable:".Length..])),
        _ when code.StartsWith("SourceUnavailable:", StringComparison.Ordinal) =>
            new HttpVerdict.SourceUnavailable(Enum.Parse<MetadataUnavailableReason>(code["SourceUnavailable:".Length..])),
        _ => throw new ArgumentException($"Неизвестный код вердикта «{code}».", nameof(code)),
    };

    internal static HttpFailure Failure(HttpVerdict verdict, int attempts, int? status = null, string? detail = null) =>
        new(verdict, HttpEndpointKind.ServiceIndex, new Uri("https://feed.example/v3/index.json"), attempts, status, detail);
}
