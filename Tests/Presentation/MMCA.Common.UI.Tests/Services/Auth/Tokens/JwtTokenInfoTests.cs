using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Tests.Services.Auth.Tokens;

/// <summary>
/// UI-203 and UI-305: <see cref="JwtTokenInfo.IsFresh"/> reads the expiry straight from the payload (no
/// token handler per call) and answers exactly as the token handler's <c>ValidTo</c> did, and the one
/// <see cref="JwtTokenInfo.DefaultExpirySkew"/> is the 30 second margin every storage applies.
/// </summary>
public sealed class JwtTokenInfoTests
{
    private static readonly JwtSecurityTokenHandler Handler = new();

    [Fact]
    public void DefaultExpirySkew_IsThirtySeconds() =>
        JwtTokenInfo.DefaultExpirySkew.Should().Be(TimeSpan.FromSeconds(30));

    [Fact]
    public void IsFresh_ATokenExpiringAfterTheSkew_IsFresh() =>
        JwtTokenInfo.IsFresh(Token(DateTime.UtcNow.AddMinutes(10)), JwtTokenInfo.DefaultExpirySkew, TimeProvider.System).Should().BeTrue();

    [Fact]
    public void IsFresh_ATokenInsideTheSkew_IsStale() =>
        JwtTokenInfo.IsFresh(Token(DateTime.UtcNow.AddSeconds(10)), JwtTokenInfo.DefaultExpirySkew, TimeProvider.System).Should().BeFalse();

    [Fact]
    public void IsFresh_AnExpiredToken_IsStale() =>
        JwtTokenInfo.IsFresh(Token(DateTime.UtcNow.AddMinutes(-1)), TimeSpan.Zero, TimeProvider.System).Should().BeFalse();

    // The given clock decides, not the machine's: one start lies years behind it and one years ahead.
    [Theory]
    [InlineData(2020)]
    [InlineData(2060)]
    public void IsFresh_FollowsTheGivenClock_PastTheExpiry(int year)
    {
        var start = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(start);
        var token = Token(start.UtcDateTime.AddMinutes(10));

        JwtTokenInfo.IsFresh(token, TimeSpan.Zero, clock).Should().BeTrue();

        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        JwtTokenInfo.IsFresh(token, TimeSpan.Zero, clock).Should().BeTrue("one second is left");
        JwtTokenInfo.IsFresh(token, JwtTokenInfo.DefaultExpirySkew, clock).Should().BeFalse("the margin is measured on the same clock");

        clock.Advance(TimeSpan.FromSeconds(1));
        JwtTokenInfo.IsFresh(token, TimeSpan.Zero, clock).Should().BeFalse("a token is over at its expiry, not after it");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-jwt")]
    [InlineData("only.two")]
    [InlineData("a.b.c.d")]
    [InlineData("a.b.c.d.e")]
    [InlineData(".eyJleHAiOjk5OTk5OTk5OTl9.sig")]
    [InlineData("eyJhbGciOiJub25lIn0..sig")]
    [InlineData("eyJhbGciOiJub25lIn0.!!!.sig")]
    public void IsFresh_AnUnreadableToken_IsStale(string? token) =>
        JwtTokenInfo.IsFresh(token, TimeSpan.Zero, TimeProvider.System).Should().BeFalse();

    [Theory]
    [InlineData("""{"sub":"u"}""")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"exp":true}""")]
    [InlineData("""{"exp":"soon"}""")]
    [InlineData("""{"exp":-5}""")]
    [InlineData("not json")]
    public void IsFresh_APayloadWithoutAUsableExp_IsStale(string payload) =>
        JwtTokenInfo.IsFresh(Compose(payload), TimeSpan.Zero, TimeProvider.System).Should().BeFalse();

    [Fact]
    public void IsFresh_ANumericStringExp_IsRead()
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        JwtTokenInfo.IsFresh(Compose($$"""{"exp":"{{exp}}"}"""), TimeSpan.Zero, TimeProvider.System).Should().BeTrue();
    }

    [Fact]
    public void IsFresh_ReadsExpAfterNestedClaims()
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        JwtTokenInfo.IsFresh(Compose($$"""{"roles":["a","b"],"ctx":{"exp":1},"exp":{{exp}}}"""), TimeSpan.Zero, TimeProvider.System)
            .Should().BeTrue("only the top-level exp counts");
    }

    [Fact]
    public void TryReadExpiry_MatchesTheTokenHandlersValidTo()
    {
        var token = Token(DateTime.UtcNow.AddMinutes(15));

        JwtTokenInfo.TryReadExpiry(token, out var expiresAt).Should().BeTrue();

        expiresAt.Should().Be(Handler.ReadJwtToken(token).ValidTo);
    }

    [Fact]
    public void TryReadExpiry_ALargePayload_IsReadThroughThePooledBuffer()
    {
        var claims = Enumerable.Range(0, 200).Select(i => new Claim("role", string.Create(CultureInfo.InvariantCulture, $"role-{i}"))).ToList();
        var token = Token(DateTime.UtcNow.AddMinutes(15), claims);

        token.Length.Should().BeGreaterThan(2048);
        JwtTokenInfo.TryReadExpiry(token, out var expiresAt).Should().BeTrue();
        expiresAt.Should().Be(Handler.ReadJwtToken(token).ValidTo);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-token")]
    [InlineData("e30.bm90LWpzb24.")]
    public void UserClaimsDiffer_WithATokenThatCannotBeRead_IsFalseInBothDirections(string? unreadable)
    {
        var readable = Token(DateTime.UtcNow.AddMinutes(15));

        JwtTokenInfo.UserClaimsDiffer(unreadable, readable).Should().BeFalse();
        JwtTokenInfo.UserClaimsDiffer(readable, unreadable ?? string.Empty).Should().BeFalse();
    }

    private static string Token(DateTime expires, IEnumerable<Claim>? claims = null) =>
        Handler.WriteToken(new JwtSecurityToken(
            claims: claims ?? [new Claim("sub", "user-1")],
            notBefore: expires.AddMinutes(-30),
            expires: expires));

    private static string Compose(string payloadJson) =>
        $"{Base64Url("""{"alg":"none"}""")}.{Base64Url(payloadJson)}.";

    private static string Base64Url(string json) =>
        System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
}
