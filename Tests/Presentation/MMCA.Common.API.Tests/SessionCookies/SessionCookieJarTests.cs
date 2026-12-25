using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.Infrastructure.Auth;
using Moq;
using HeaderSameSiteMode = Microsoft.Net.Http.Headers.SameSiteMode;
using SameSiteMode = Microsoft.AspNetCore.Http.SameSiteMode;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// Verifies <see cref="SessionCookieJar"/> writes both auth cookies with the exact hardening
/// attributes (HttpOnly, Secure outside Development, SameSite=Lax, Path=/, 7-day Max-Age)
/// and expires them symmetrically on deletion.
/// </summary>
public sealed class SessionCookieJarTests
{
    private static readonly TimeSpan ExpectedLifetime = TimeSpan.FromDays(7);

    private static readonly IDataProtector AccessProtector =
        SessionCookieJar.CreateAccessTokenProtector(TestCookieProtection.Provider);

    // ── Append ──
    [Fact]
    public void Append_WritesBothTokenCookies_TheAccessTokenProtected()
    {
        var context = new DefaultHttpContext();

        SessionCookieJar.Append(context, AccessProtector, "access-value", "refresh-value", CreateEnvironment(Environments.Production), SameSiteMode.Lax);

        var cookies = ParseSetCookies(context);
        cookies.Should().HaveCount(2);
        var access = cookies.Should().ContainSingle(c => c.Name == SessionCookieEndpoints.AccessTokenCookieName).Subject;
        access.Value.ToString().Should().NotBe("access-value", "the access token is written DataProtection-protected");
        TestCookieProtection.Unprotect(access.Value.ToString()).Should().Be("access-value");
        cookies.Should().ContainSingle(c =>
            c.Name == SessionCookieEndpoints.RefreshTokenCookieName && c.Value == "refresh-value",
            "the refresh cookie stays as issued: opaque and validated server-side");
    }

    // -- ReadAccessToken --
    [Fact]
    public void ReadAccessToken_RoundTripsAProtectedCookie()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieEndpoints.AccessTokenCookieName}={TestCookieProtection.Protect("the-token")}";

        SessionCookieJar.ReadAccessToken(context.Request, AccessProtector).Should().Be("the-token");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-protected-at-all")]
    [InlineData("eyJhbGciOiJub25lIn0.eyJzdWIiOiIxIn0.")]
    [InlineData("!!!not*base64url!!!")]
    public void ReadAccessToken_WhenTheValueDoesNotUnprotect_ReadsAsNoCookie(string value)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieEndpoints.AccessTokenCookieName}={value}";

        SessionCookieJar.ReadAccessToken(context.Request, AccessProtector).Should().BeNull();
    }

    [Fact]
    public void Append_InProduction_SetsEveryHardeningAttribute()
    {
        var context = new DefaultHttpContext();

        SessionCookieJar.Append(context, AccessProtector, "access-value", "refresh-value", CreateEnvironment(Environments.Production), SameSiteMode.Lax);

        foreach (SetCookieHeaderValue cookie in ParseSetCookies(context))
        {
            cookie.HttpOnly.Should().BeTrue("the browser JS must never read the auth cookies");
            cookie.Secure.Should().BeTrue("outside Development the cookies are TLS-only");
            cookie.SameSite.Should().Be(HeaderSameSiteMode.Lax);
            cookie.Path.ToString().Should().Be("/");
            cookie.MaxAge.Should().Be(ExpectedLifetime, "the cookie must not outlive the refresh token it carries");
        }
    }

    // L126: the cookies must not outlive (or undershoot) a refresh token whose lifetime the host
    // configured away from the 7-day default.
    [Fact]
    public void Append_TakesItsLifetimeFromTheRefreshTokenSetting()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(Options.Create(new JwtSettings { RefreshTokenExpirationDays = 30, Issuer = "issuer", Audience = "audience" }))
                .BuildServiceProvider(),
        };

        SessionCookieJar.Append(context, AccessProtector, "access-value", "refresh-value", CreateEnvironment(Environments.Production), SameSiteMode.Lax);

        foreach (SetCookieHeaderValue cookie in ParseSetCookies(context))
        {
            cookie.MaxAge.Should().Be(TimeSpan.FromDays(30));
        }
    }

    [Fact]
    public void Append_AnExplicitCookieLifetime_WinsOverTheRefreshTokenSetting()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(Options.Create(new JwtSettings { RefreshTokenExpirationDays = 30, Issuer = "issuer", Audience = "audience" }))
                .AddSingleton(Options.Create(new SessionCookieSettings { Lifetime = TimeSpan.FromDays(2) }))
                .BuildServiceProvider(),
        };

        SessionCookieJar.Append(context, AccessProtector, "access-value", "refresh-value", CreateEnvironment(Environments.Production), SameSiteMode.Lax);

        foreach (SetCookieHeaderValue cookie in ParseSetCookies(context))
        {
            cookie.MaxAge.Should().Be(TimeSpan.FromDays(2));
        }
    }

    [Fact]
    public void Append_InDevelopment_OmitsSecureButKeepsHttpOnly()
    {
        var context = new DefaultHttpContext();

        SessionCookieJar.Append(context, AccessProtector, "access-value", "refresh-value", CreateEnvironment(Environments.Development), SameSiteMode.Lax);

        foreach (SetCookieHeaderValue cookie in ParseSetCookies(context))
        {
            cookie.Secure.Should().BeFalse("local http://localhost development has no TLS");
            cookie.HttpOnly.Should().BeTrue();
            cookie.SameSite.Should().Be(HeaderSameSiteMode.Lax);
        }
    }

    [Fact]
    public void Append_InDevelopmentOverHttps_SetsSecure()
    {
        // The local stack runs on HTTPS: a request that arrived over TLS gets TLS-only cookies even in
        // Development, so only a plain http://localhost run goes without the flag.
        var context = new DefaultHttpContext();
        context.Request.IsHttps = true;

        SessionCookieJar.Append(context, AccessProtector, "access-value", "refresh-value", CreateEnvironment(Environments.Development), SameSiteMode.Lax);

        foreach (SetCookieHeaderValue cookie in ParseSetCookies(context))
        {
            cookie.Secure.Should().BeTrue("a request that arrived over TLS gets TLS-only cookies");
            cookie.HttpOnly.Should().BeTrue();
        }
    }

    [Fact]
    public void Delete_InDevelopmentOverHttps_MatchesTheSecureFlagOfAppend()
    {
        var context = new DefaultHttpContext();
        context.Request.IsHttps = true;

        SessionCookieJar.Delete(context, CreateEnvironment(Environments.Development), SameSiteMode.Lax);

        foreach (SetCookieHeaderValue cookie in ParseSetCookies(context))
        {
            cookie.Secure.Should().BeTrue();
        }
    }

    // ── Delete ──
    [Fact]
    public void Delete_ExpiresBothCookies()
    {
        var context = new DefaultHttpContext();

        SessionCookieJar.Delete(context, CreateEnvironment(Environments.Production), SameSiteMode.Lax);

        var cookies = ParseSetCookies(context);
        cookies.Should().HaveCount(2);
        cookies.Select(c => c.Name.ToString()).Should().BeEquivalentTo(
            SessionCookieEndpoints.AccessTokenCookieName,
            SessionCookieEndpoints.RefreshTokenCookieName);
        foreach (SetCookieHeaderValue cookie in cookies)
        {
            cookie.Value.ToString().Should().BeEmpty();
            cookie.Expires.Should().Be(DateTimeOffset.UnixEpoch, "an epoch expiry tells the browser to drop the cookie");
            cookie.MaxAge.Should().BeNull("a zero lifetime must not emit a Max-Age attribute");
        }
    }

    [Fact]
    public void Delete_UsesSameScopeAttributesAsAppend()
    {
        // The deletion cookie must match the original cookie's Path (and flags) or the
        // browser treats it as a different cookie and keeps the original.
        var context = new DefaultHttpContext();

        SessionCookieJar.Delete(context, CreateEnvironment(Environments.Production), SameSiteMode.Lax);

        foreach (SetCookieHeaderValue cookie in ParseSetCookies(context))
        {
            cookie.Path.ToString().Should().Be("/");
            cookie.HttpOnly.Should().BeTrue();
            cookie.Secure.Should().BeTrue();
            cookie.SameSite.Should().Be(HeaderSameSiteMode.Lax);
        }
    }

    // ── Helpers ──
    private static IWebHostEnvironment CreateEnvironment(string environmentName)
    {
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(x => x.EnvironmentName).Returns(environmentName);
        return environment.Object;
    }

    private static IList<SetCookieHeaderValue> ParseSetCookies(HttpContext context) =>
        SetCookieHeaderValue.ParseList(context.Response.Headers.SetCookie.OfType<string>().ToList());
}
