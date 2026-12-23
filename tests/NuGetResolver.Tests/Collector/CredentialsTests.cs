using NuGetResolver.Collector;
using Xunit;

namespace NuGetResolver.Tests.Collector;

/// <summary>
/// Единая пара учётных данных (ТЗ §4.4; задача 4, этап 2): запись по значению, которая не раскрывает ни имя,
/// ни пароль; значение заголовка строится только для доверенного https-origin.
/// </summary>
public sealed class CredentialsTests
{
    [Fact]
    public void ToString_does_not_reveal_the_username_or_the_password()
    {
        var credentials = CollectorTest.Credentials();

        CollectorTest.AssertNoSecrets(credentials.ToString());
        Assert.Contains("Password = ***", credentials.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Credentials_are_a_record_equal_by_value()
    {
        var left = CollectorTest.Credentials();
        var right = CollectorTest.Credentials();

        Assert.Equal(left, right);
        Assert.NotEqual(left, new Credentials(CollectorTest.CanaryUser, "another"));
        Assert.NotEqual(left, new Credentials("another", CollectorTest.CanaryPassword));
    }

    [Theory]
    [InlineData("")]
    [InlineData("user:name")]
    public void An_empty_username_or_one_with_a_colon_is_rejected(string username)
        => Assert.Throws<ArgumentException>(() => new Credentials(username, CollectorTest.CanaryPassword));

    [Fact]
    public void A_null_username_or_password_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new Credentials(null!, "x"));
        Assert.Throws<ArgumentNullException>(() => new Credentials("user", null!));
    }

    [Fact]
    public void An_empty_password_is_allowed_as_a_token_may_be_the_username()
        => Assert.Equal(string.Empty, new Credentials("token", "").Password);

    [Fact]
    public void Authorization_value_is_Basic_base64_of_username_colon_password()
    {
        var authenticator = CollectorTest.Authenticator(CollectorTest.Credentials(), feedA: true);
        var request = new HttpRequest(CollectorTest.FeedA, HttpMethod.Get);

        var applied = authenticator.Apply(request);

        Assert.Equal("Basic " + CollectorTest.BasicToken, applied.Header("Authorization"));
    }

    [Fact]
    public void Password_with_non_ascii_characters_is_encoded_as_utf8()
    {
        var credentials = new Credentials("user", "пароль-пароль");
        var authenticator = new RequestAuthenticator(credentials, [CollectorTest.FeedA], [CollectorTest.FeedA]);

        var applied = authenticator.Apply(new HttpRequest(CollectorTest.FeedA, HttpMethod.Get));

        Assert.Equal(
            "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("user:пароль-пароль")),
            applied.Header("Authorization"));
    }
}
