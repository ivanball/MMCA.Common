using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using MMCA.Common.API.SessionCookies;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// Verifies <see cref="ViewAsOverlayCookie"/> (ADR-137) writes its token protected under
/// <see cref="ViewAsOverlayCookie.ProtectionPurpose"/> and reads back only a value it wrote: a raw JWT,
/// a value protected under the access-token cookie's purpose or another key ring, and garbage all read
/// as no overlay, never an exception, and an expired protected token reads as no overlay too.
/// </summary>
public sealed class ViewAsOverlayCookieTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void ProtectionPurpose_DiffersFromTheAccessTokenCookiePurpose() =>
        ViewAsOverlayCookie.ProtectionPurpose.Should().NotBe(SessionCookieEndpoints.AccessTokenCookieProtectionPurpose);

    [Fact]
    public void Write_StoresTheTokenProtected_NeverRaw()
    {
        var token = TestCookieProtection.Jwt("viewed-user", DateTime.UtcNow.AddMinutes(10));
        var context = new DefaultHttpContext();

        ViewAsOverlayCookie.Write(context, TestCookieProtection.Provider, token, DateTime.UtcNow.AddMinutes(10), SameSiteMode.Strict, DateTimeOffset.UtcNow);

        var value = ReadSetCookieValue(context);
        value.Should().NotBe(token);
        TestCookieProtection.UnprotectViewAs(value).Should().Be(token);
    }

    // AUTH-110: the cookie's lifetime is measured from the caller's clock, not the system clock.
    [Fact]
    public void Write_MeasuresTheLifetimeFromTheGivenInstant()
    {
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var expires = now.UtcDateTime.AddMinutes(10);
        var token = TestCookieProtection.Jwt("viewed-user", expires);
        var written = new DefaultHttpContext();
        var expired = new DefaultHttpContext();

        ViewAsOverlayCookie.Write(written, TestCookieProtection.Provider, token, expires, SameSiteMode.Strict, now);
        ViewAsOverlayCookie.Write(expired, TestCookieProtection.Provider, token, expires, SameSiteMode.Strict, now.AddMinutes(11));

        written.Response.Headers.SetCookie.ToString().Should().Contain("max-age=600");
        expired.Response.Headers.SetCookie.ToString().Should().BeEmpty("an instant past the expiry writes nothing");
    }

    [Fact]
    public void TryRead_RoundTripsWhatWriteStored()
    {
        var expires = DateTime.UtcNow.AddMinutes(10);
        var token = TestCookieProtection.Jwt("viewed-user", expires);
        var written = new DefaultHttpContext();
        ViewAsOverlayCookie.Write(written, TestCookieProtection.Provider, token, expires, SameSiteMode.Strict, DateTimeOffset.UtcNow);
        var request = RequestWithOverlay(ReadSetCookieValue(written));

        var read = ViewAsOverlayCookie.TryRead(request, TestCookieProtection.Provider, Now, out var readToken, out var expiresAt);

        read.Should().BeTrue();
        readToken.Should().Be(token);
        expiresAt.Should().BeCloseTo(expires, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void TryRead_ARawJwt_IsNoOverlay()
    {
        var forged = TestCookieProtection.Jwt("forged-user", DateTime.UtcNow.AddMinutes(10));

        var read = ViewAsOverlayCookie.TryRead(RequestWithOverlay(forged), TestCookieProtection.Provider, Now, out var token, out _);

        read.Should().BeFalse("a value the server did not protect was planted by the browser");
        token.Should().BeNull();
    }

    [Fact]
    public void TryRead_AValueProtectedUnderTheAccessTokenCookiePurpose_IsNoOverlay()
    {
        var other = TestCookieProtection.Jwt("other-user", DateTime.UtcNow.AddMinutes(10));

        var read = ViewAsOverlayCookie.TryRead(RequestWithOverlay(TestCookieProtection.Protect(other)), TestCookieProtection.Provider, Now, out _, out _);

        read.Should().BeFalse("an access-token cookie value must not unprotect as an overlay");
    }

    [Fact]
    public void TryRead_AValueProtectedByAnotherKeyRing_IsNoOverlay()
    {
        var token = TestCookieProtection.Jwt("viewed-user", DateTime.UtcNow.AddMinutes(10));
        var otherRing = new EphemeralDataProtectionProvider().CreateProtector(ViewAsOverlayCookie.ProtectionPurpose).Protect(token);

        ViewAsOverlayCookie.TryRead(RequestWithOverlay(otherRing), TestCookieProtection.Provider, Now, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("not-base64-!!!")]
    [InlineData("CfDJ8AAAAAAAAAAAAAAAAAAAAAA")]
    public void TryRead_Garbage_IsNoOverlay_NeverAnException(string value) =>
        ViewAsOverlayCookie.TryRead(RequestWithOverlay(value), TestCookieProtection.Provider, Now, out _, out _).Should().BeFalse();

    [Fact]
    public void TryRead_AProtectedValueThatIsNotAJwt_IsNoOverlay() =>
        ViewAsOverlayCookie.TryRead(RequestWithOverlay(TestCookieProtection.ProtectViewAs("not-a-jwt")), TestCookieProtection.Provider, Now, out _, out _)
            .Should().BeFalse();

    [Fact]
    public void TryRead_AnExpiredProtectedToken_IsNoOverlay()
    {
        var expired = TestCookieProtection.Jwt("viewed-user", DateTime.UtcNow.AddMinutes(-1));

        ViewAsOverlayCookie.TryRead(RequestWithOverlay(TestCookieProtection.ProtectViewAs(expired)), TestCookieProtection.Provider, Now, out _, out _)
            .Should().BeFalse();
    }

    [Fact]
    public void IsPresent_IsAPlainPresenceCheck_WhateverTheValue()
    {
        ViewAsOverlayCookie.IsPresent(RequestWithOverlay("anything")).Should().BeTrue();
        ViewAsOverlayCookie.IsPresent(new DefaultHttpContext().Request).Should().BeFalse();
    }

    private static HttpRequest RequestWithOverlay(string value)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{ViewAsOverlayCookie.Name}={value}";
        return context.Request;
    }

    private static string ReadSetCookieValue(HttpContext context)
    {
        var header = context.Response.Headers.SetCookie.ToString();
        var prefix = ViewAsOverlayCookie.Name + "=";
        header.Should().StartWith(prefix);
        var end = header.IndexOf(';', StringComparison.Ordinal);
        return header[prefix.Length..(end < 0 ? header.Length : end)];
    }
}
