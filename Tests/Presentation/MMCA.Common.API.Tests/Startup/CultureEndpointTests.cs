using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using MMCA.Common.API.Startup;

namespace MMCA.Common.API.Tests.Startup;

/// <summary>
/// In-memory host tests for <c>MapCultureEndpoint</c> (ADR-027): the parameterless overload keeps
/// the culture cookie readable by script (the WASM client reads it on startup), the
/// <c>httpOnly</c> overload lets a Server-only host keep it out of script reach, and an unsupported
/// culture writes no cookie at all.
/// </summary>
public sealed class CultureEndpointTests
{
    private const string CultureCookieName = ".AspNetCore.Culture";

    [Fact]
    public async Task MapCultureEndpoint_ByDefault_WritesANonHttpOnlyCookieAndRedirects()
    {
        await using var app = await StartAsync(static app => app.MapCultureEndpoint());
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(
            new Uri("/culture/set?culture=es&redirectUri=%2Fsessions", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/sessions");
        var cookie = CultureCookie(response);
        cookie.Should().Contain("c%3Des%7Cuic%3Des");
        cookie.Should().NotContainEquivalentOf("httponly");
        cookie.Should().ContainEquivalentOf("secure");
    }

    [Fact]
    public async Task MapCultureEndpoint_WithHttpOnly_WritesAnHttpOnlyCookie()
    {
        await using var app = await StartAsync(static app => app.MapCultureEndpoint(httpOnly: true));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(
            new Uri("/culture/set?culture=es", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/");
        CultureCookie(response).Should().ContainEquivalentOf("httponly");
    }

    [Fact]
    public async Task MapCultureEndpoint_WithAnUnsupportedCulture_WritesNoCookie()
    {
        await using var app = await StartAsync(static app => app.MapCultureEndpoint(httpOnly: true));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(
            new Uri("/culture/set?culture=xx-YY", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.TryGetValues("Set-Cookie", out _).Should().BeFalse();
    }

    // UI-210: another site's link must not pin the visitor's language for a year. The cookie is
    // skipped, the redirect still happens, and a same-origin or user-typed switch is unaffected.
    [Fact]
    public async Task MapCultureEndpoint_OnACrossSiteRequest_RedirectsWithoutWritingTheCookie()
    {
        await using var app = await StartAsync(static app => app.MapCultureEndpoint());
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/culture/set?culture=es&redirectUri=%2Fsessions", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/sessions");
        response.Headers.TryGetValues("Set-Cookie", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("same-origin")]
    [InlineData("same-site")]
    [InlineData("none")]
    public async Task MapCultureEndpoint_OnANonCrossSiteRequest_WritesTheCookie(string fetchSite)
    {
        await using var app = await StartAsync(static app => app.MapCultureEndpoint());
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/culture/set?culture=es", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", fetchSite);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        CultureCookie(response).Should().Contain("c%3Des%7Cuic%3Des");
    }

    // L63: a non-local redirectUri falls back to the root instead of throwing a 500.
    [Theory]
    [InlineData("https%3A%2F%2Fevil.example")]
    [InlineData("%2F%2Fevil.example")]
    [InlineData("%2F%5Cevil.example")]
    [InlineData("%2F%0A")] // L128: a control character LocalRedirect would reject at execution.
    [InlineData("%2Fsessions%0D%0ASet-Cookie%3A+x%3Dy")]
    public async Task MapCultureEndpoint_WithANonLocalRedirectUri_RedirectsToTheRootAndStillWritesTheCookie(string redirectUri)
    {
        await using var app = await StartAsync(static app => app.MapCultureEndpoint());
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(
            new Uri($"/culture/set?culture=es&redirectUri={redirectUri}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/");
        CultureCookie(response).Should().Contain("c%3Des%7Cuic%3Des");
    }

    // Store run 6 O13: on https://localhost (a Development host) the cookie went out without Secure,
    // because Secure followed the environment alone. It now follows the SessionCookieJar rule: always
    // outside Development, and in Development whenever the request itself is HTTPS.
    [Fact]
    public async Task MapCultureEndpoint_InDevelopmentOverHttps_WritesASecureCookie()
    {
        await using var app = await StartAsync(static app => app.MapCultureEndpoint(), Environments.Development);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost/");

        using var response = await client.GetAsync(
            new Uri("/culture/set?culture=es", UriKind.Relative),
            TestContext.Current.CancellationToken);

        var cookie = CultureCookie(response);
        cookie.Should().ContainEquivalentOf("secure");
        cookie.Should().ContainEquivalentOf("samesite=lax");
    }

    [Fact]
    public async Task MapCultureEndpoint_InDevelopmentOverPlainHttp_LeavesSecureOff()
    {
        // A browser drops a Secure cookie set over plain HTTP, so an http-only dev host would never
        // keep the user's language.
        await using var app = await StartAsync(static app => app.MapCultureEndpoint(), Environments.Development);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(
            new Uri("/culture/set?culture=es", UriKind.Relative),
            TestContext.Current.CancellationToken);

        CultureCookie(response).Should().NotContainEquivalentOf("secure");
    }

    private static string CultureCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(CultureCookieName, StringComparison.Ordinal));

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, string environment = "Production")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        map(app);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
