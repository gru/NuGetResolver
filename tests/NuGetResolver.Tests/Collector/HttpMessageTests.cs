using NuGetResolver.Collector;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Сообщения транспорта (задача 4, этап 2): заголовки запроса — имена в нижнем регистре, без повторов и без
/// переводов строки в значениях; заголовки ответа — в нижнем регистре; адрес и значения заголовков не раскрываются
/// в тексте сообщения и в сообщении ошибки.
/// </summary>
public sealed class HttpMessageTests
{
    private static readonly System.Uri Address = new("https://feed.example/download/a.nupkg");

    [Fact]
    public void Request_header_names_are_lower_cased_and_keep_their_order()
    {
        var request = new HttpRequest(Address, HttpMethod.Get, [new("Range", "bytes=0-16383"), new("ACCEPT", "application/json")]);

        Assert.Equal(
            new[] { new KeyValuePair<string, string>("range", "bytes=0-16383"), new KeyValuePair<string, string>("accept", "application/json") },
            request.Headers);
        Assert.Equal("bytes=0-16383", request.Header("RANGE"));
        Assert.False(request.HasHeader("authorization"));
        Assert.Null(request.Header("authorization"));
    }

    [Fact]
    public void A_repeated_header_name_is_rejected_whatever_its_case()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new HttpRequest(Address, HttpMethod.Get, [new("Range", "a"), new("range", "b")]));

        Assert.Contains("range", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("value\r\nX-Injected: 1")]
    [InlineData("value\n")]
    public void A_header_value_with_a_line_break_is_rejected_without_the_value_in_the_message(string value)
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new HttpRequest(Address, HttpMethod.Get, [new("Authorization", value)]));

        Assert.Contains("authorization", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("value", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Injected", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_null_header_value_or_an_empty_name_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new HttpRequest(Address, HttpMethod.Get, [new("", "x")]));
        Assert.Throws<ArgumentException>(() => new HttpRequest(Address, HttpMethod.Get, [new(" ", "x")]));
        Assert.Throws<ArgumentException>(() => new HttpRequest(Address, HttpMethod.Get, [new KeyValuePair<string, string>("x", null!)]));
    }

    [Fact]
    public void WithoutHeader_removes_the_header_case_insensitively_and_keeps_the_rest()
    {
        var request = new HttpRequest(Address, HttpMethod.Get, [new("Range", "bytes=0-16383"), new("accept-encoding", "identity")]);

        var plain = request.WithoutHeader("RANGE");

        Assert.Equal([new KeyValuePair<string, string>("accept-encoding", "identity")], plain.Headers);
        Assert.Equal(2, request.Headers.Count);
        Assert.Same(plain, plain.WithoutHeader("range"));
    }

    [Fact]
    public void Response_headers_are_lower_cased_and_looked_up_case_insensitively()
    {
        var response = new HttpResponse(206, new Dictionary<string, string> { ["Content-Range"] = "bytes 0-99/100" }, Stream.Null);

        Assert.Equal(["content-range"], response.Headers.Keys);
        Assert.Equal("bytes 0-99/100", response.Header("CONTENT-RANGE"));
        Assert.Null(response.Header("retry-after"));
    }

    [Fact]
    public void A_response_with_two_headers_of_one_name_after_lower_casing_is_rejected()
        => Assert.Throws<ArgumentException>(
            () => new HttpResponse(200, new Dictionary<string, string> { ["Set-Cookie"] = "a", ["set-cookie"] = "b" }, Stream.Null));

    [Theory]
    [InlineData(99)]
    [InlineData(1000)]
    public void A_status_outside_the_HTTP_range_is_rejected(int status)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new HttpResponse(status, new Dictionary<string, string>(), Stream.Null));

    [Fact]
    public void A_null_response_stream_or_header_value_is_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => new HttpResponse(200, new Dictionary<string, string>(), null!));
        Assert.Throws<ArgumentException>(() => new HttpResponse(200, new Dictionary<string, string> { ["x"] = null! }, Stream.Null));
    }

    [Fact]
    public void TransportException_rejects_an_unknown_failure_and_keeps_the_inner_exception()
    {
        var inner = new IOException("io");

        var exception = new TransportException("текст", TransportFailure.TlsFailed, inner);

        Assert.Equal(TransportFailure.TlsFailed, exception.Failure);
        Assert.Same(inner, exception.InnerException);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TransportException("текст", (TransportFailure)42));
    }

    [Theory]
    [InlineData("https://CANARY_USER:CANARY_PASSWORD@Feed.Example:8443/p/a%20b/x.nupkg?sig=QUERY-SECRET#frag", "https://feed.example:8443/p/a%20b/x.nupkg")]
    [InlineData("/rel/a b?q=QUERY-SECRET", "/rel/a b")]
    [InlineData("http://feed.example/x?token=QUERY-SECRET#frag", "http://feed.example/x")]
    public void The_request_text_drops_userinfo_query_and_fragment_but_keeps_scheme_host_port_and_path(string address, string expected)
    {
        var text = new HttpRequest(new System.Uri(address, UriKind.RelativeOrAbsolute), HttpMethod.Get).ToString();

        Assert.Equal("GET " + expected + " []", text);
        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        CollectorTest.AssertNoSecrets(text);
    }
}
