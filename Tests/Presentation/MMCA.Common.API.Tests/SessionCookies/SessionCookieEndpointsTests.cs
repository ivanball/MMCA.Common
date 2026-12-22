using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.API.SessionCookies;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// In-memory TestServer smoke tests over the mapped session-cookie routes:
/// <c>DELETE /auth/session-cookie</c> clears the HttpOnly cookies behind the Sec-Fetch-Site
/// cross-site guard, and <c>POST /auth/session/token</c> enforces the same guard, returns 401
/// JSON with no session, and never serializes the refresh token to the browser.
/// </summary>
public sealed class SessionCookieEndpointsTests
{
    // ── DELETE /auth/session-cookie ──
    [Fact]
    public async Task DeleteSessionCookie_CrossSiteRequest_Returns403AndClearsNothing()
    {
        using var host = await CreateHostAsync(new StubRefresher(result: null));
        using HttpClient client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/auth/session-cookie");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "another site must not be able to sign the user out");
        GetSetCookies(response).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteSessionCookie_SameOriginRequest_IsNotBlockedByCrossSiteGuard()
    {
        using var host = await CreateHostAsync(new StubRefresher(result: null));
        using HttpClient client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/auth/session-cookie");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        GetSetCookies(response).Should().HaveCount(2);
    }

    [Fact]
    public async Task DeleteSessionCookie_ExpiresBothCookies_AndReturns204()
    {
        using var host = await CreateHostAsync(new StubRefresher(result: null));
        using HttpClient client = host.GetTestClient();

        using var response = await client.DeleteAsync(new Uri("/auth/session-cookie", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var setCookies = GetSetCookies(response);
        setCookies.Should().HaveCount(2);
        setCookies.Should().OnlyContain(
            c => c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase),
            "deletion is expressed as an epoch expiry");
    }

    // UI-502: a sign-out that reaches only this endpoint (the Blazor Server circuit's) must end a
    // view-as overlay too; left behind, it would still win for prerender, session/token and the token
    // handoff after the staff user signs in again.
    [Fact]
    public async Task DeleteSessionCookie_WithAViewAsOverlay_ExpiresTheOverlayToo()
    {
        using var host = await CreateHostAsync(new StubRefresher(result: null));
        using HttpClient client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/auth/session-cookie");
        request.Headers.Add("Cookie", $"{ViewAsOverlayCookie.Name}=protected-overlay");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var setCookies = GetSetCookies(response);
        setCookies.Should().HaveCount(3);
        setCookies.Should().ContainSingle(c => c.StartsWith(ViewAsOverlayCookie.Name + "=;", StringComparison.Ordinal))
            .Which.Should().ContainEquivalentOf("expires=Thu, 01 Jan 1970");
    }

    // ── POST /auth/session/token ──
    [Fact]
    public async Task PostSessionToken_CrossSiteRequest_Returns403()
    {
        using var host = await CreateHostAsync(new StubRefresher(
            new SessionTokenResult("valid-access", DateTime.UtcNow.AddMinutes(10))));
        using HttpClient client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/session/token");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "a browser-flagged cross-site POST must be rejected even when a session exists");
    }

    [Fact]
    public async Task PostSessionToken_SameOriginRequest_IsNotBlockedByCrossSiteGuard()
    {
        using var host = await CreateHostAsync(new StubRefresher(result: null));
        using HttpClient client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/session/token");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "same-origin passes the guard and falls through to the no-session 401");
    }

    [Fact]
    public async Task PostSessionToken_NoSession_Returns401WithErrorJson()
    {
        using var host = await CreateHostAsync(new StubRefresher(result: null));
        using HttpClient client = host.GetTestClient();

        using var response = await client.PostAsync(new Uri("/auth/session/token", UriKind.Relative), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        string body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("no_session");
    }

    // An identity outage says nothing about the session, so it must not read as "no session": the
    // browser client signs the user out on a 401 and keeps the session on anything else.
    [Fact]
    public async Task PostSessionToken_RefreshUnavailable_Answers503WithTheDefaultRetryAfterAndErrorJson()
    {
        using var host = await CreateHostAsync(new OutcomeRefresher(SessionRefreshOutcome.Unavailable()));
        using HttpClient client = host.GetTestClient();

        using var response = await client.PostAsync(new Uri("/auth/session/token", UriKind.Relative), content: null, TestContext.Current.CancellationToken);

        await AssertUnavailableAsync(response, TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(17_000, 17)]
    [InlineData(1_200, 2)]
    public async Task PostSessionToken_RefreshUnavailable_PassesOnTheUpstreamRetryAfterInWholeSeconds(int upstreamMilliseconds, int expectedSeconds)
    {
        using var host = await CreateHostAsync(new OutcomeRefresher(
            SessionRefreshOutcome.Unavailable(TimeSpan.FromMilliseconds(upstreamMilliseconds))));
        using HttpClient client = host.GetTestClient();

        using var response = await client.PostAsync(new Uri("/auth/session/token", UriKind.Relative), content: null, TestContext.Current.CancellationToken);

        await AssertUnavailableAsync(response, TimeSpan.FromSeconds(expectedSeconds));
    }

    // A Blazor Web host re-executes a bodiless error status as its /not-found page; the 503 has to
    // reach the browser as the JSON it was sent as.
    [Fact]
    public async Task PostSessionToken_RefreshUnavailable_OnAHostWithStatusCodeReExecution_StillAnswers503Json()
    {
        using var host = await CreateHostAsync(new OutcomeRefresher(SessionRefreshOutcome.Unavailable()), reExecuteStatusPages: true);
        using HttpClient client = host.GetTestClient();

        using var response = await client.PostAsync(new Uri("/auth/session/token", UriKind.Relative), content: null, TestContext.Current.CancellationToken);

        await AssertUnavailableAsync(response, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PostSessionToken_ValidSession_ReturnsClaimsOnlyTokenButNeverTheRefreshToken()
    {
        var expiry = new DateTime(2026, 7, 5, 12, 30, 0, DateTimeKind.Utc);
        var accessToken = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(
            new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(claims: [new System.Security.Claims.Claim("sub", "7")]));
        using var host = await CreateHostAsync(new StubRefresher(new SessionTokenResult(accessToken, expiry)));
        using HttpClient client = host.GetTestClient();

        using var response = await client.PostAsync(new Uri("/auth/session/token", UriKind.Relative), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        SessionTokenResponse? payload = await response.Content.ReadFromJsonAsync<SessionTokenResponse>();
        payload.Should().NotBeNull();
        payload!.AccessToken.Should().Be(SessionClaimsToken.Create(accessToken), "the browser gets the claims, never the credential");
        payload.AccessTokenExpiry.Should().Be(expiry);

        string raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContainAny(
            ["refreshToken", "RefreshToken", "refresh_token"],
            "the refresh token must live only in the HttpOnly cookie, never in a browser-readable body");
    }

    // -- POST /auth/session/token under a view-as overlay (ADR-137) --
    [Fact]
    public async Task PostSessionToken_LiveProtectedOverlay_AnswersTheOverlayClaims()
    {
        var viewAs = TestCookieProtection.Jwt("viewed-user", DateTime.UtcNow.AddMinutes(10));
        using var host = await CreateHostAsync(new StubRefresher(SessionFor("staff-user")));
        using HttpClient client = host.GetTestClient();

        var payload = await PostSessionTokenAsync(client, TestCookieProtection.ProtectViewAs(viewAs));

        payload.AccessToken.Should().Be(SessionClaimsToken.Create(viewAs));
    }

    [Fact]
    public async Task PostSessionToken_ForgedRawOverlay_IsIgnored_AndTheSessionAnswers()
    {
        var forged = TestCookieProtection.Jwt("forged-user", DateTime.UtcNow.AddMinutes(10));
        var session = SessionFor("staff-user");
        using var host = await CreateHostAsync(new StubRefresher(session));
        using HttpClient client = host.GetTestClient();

        var payload = await PostSessionTokenAsync(client, forged);

        payload.AccessToken.Should().Be(SessionClaimsToken.Create(session.AccessToken), "a raw overlay value was never written by the server");
    }

    [Fact]
    public async Task PostSessionToken_OverlayProtectedUnderTheAccessCookiePurpose_IsIgnored_AndTheSessionAnswers()
    {
        var other = TestCookieProtection.Jwt("other-user", DateTime.UtcNow.AddMinutes(10));
        var session = SessionFor("staff-user");
        using var host = await CreateHostAsync(new StubRefresher(session));
        using HttpClient client = host.GetTestClient();

        var payload = await PostSessionTokenAsync(client, TestCookieProtection.Protect(other));

        payload.AccessToken.Should().Be(SessionClaimsToken.Create(session.AccessToken));
    }

    [Fact]
    public async Task PostSessionToken_ExpiredProtectedOverlay_FallsThroughToTheSession()
    {
        var expired = TestCookieProtection.Jwt("viewed-user", DateTime.UtcNow.AddMinutes(-1));
        var session = SessionFor("staff-user");
        using var host = await CreateHostAsync(new StubRefresher(session));
        using HttpClient client = host.GetTestClient();

        var payload = await PostSessionTokenAsync(client, TestCookieProtection.ProtectViewAs(expired));

        payload.AccessToken.Should().Be(SessionClaimsToken.Create(session.AccessToken));
    }

    // ── Helpers ──
    private static async Task AssertUnavailableAsync(HttpResponseMessage response, TimeSpan retryAfter)
    {
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "a refresh nobody could decide is not a signed-out session");
        response.Headers.RetryAfter.Should().NotBeNull();
        response.Headers.RetryAfter.Delta.Should().Be(retryAfter);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>(TestContext.Current.CancellationToken);
        body.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("error", "session_refresh_unavailable"));
        GetSetCookies(response).Should().BeEmpty("the cookies may still hold a live session");
    }

    private static SessionTokenResult SessionFor(string subject) =>
        new(TestCookieProtection.Jwt(subject, DateTime.UtcNow.AddMinutes(10)), DateTime.UtcNow.AddMinutes(10));

    private static async Task<SessionTokenResponse> PostSessionTokenAsync(HttpClient client, string overlayCookieValue)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/session/token");
        request.Headers.Add("Cookie", $"{ViewAsOverlayCookie.Name}={overlayCookieValue}");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<SessionTokenResponse>(TestContext.Current.CancellationToken);
        payload.Should().NotBeNull();
        return payload;
    }

    // Run 22 X-20 (D10): a Blazor Web host re-executes a bodiless error status as its /not-found page
    // (UseStatusCodePagesWithReExecute). The re-executed DELETE fell to the challenging fallback (302 to
    // /login) and the POST to the antiforgery-guarded component endpoint (400), so the refusal never
    // reached the browser as 403. Here /not-found answers 302 for any method, standing in for both.
    [Theory]
    [InlineData("DELETE", "/auth/session-cookie")]
    [InlineData("POST", "/auth/session/token")]
    public async Task CrossSiteRequest_OnAHostWithStatusCodeReExecution_StillAnswers403(string method, string path)
    {
        using var host = await CreateHostAsync(new StubRefresher(result: null), reExecuteStatusPages: true);
        using HttpClient client = host.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the refusal must not be re-executed as the host's status page");
        GetSetCookies(response).Should().BeEmpty();
    }

    private static Task<IHost> CreateHostAsync(ICookieSessionRefresher refresher, bool reExecuteStatusPages = false) =>
        new HostBuilder()
            .ConfigureWebHost(webBuilder => webBuilder
                .UseTestServer()
                .UseEnvironment(Environments.Production)
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton(refresher);
                    services.AddSingleton(TestCookieProtection.Provider);
                    services.AddSingleton(TimeProvider.System);
                })
                .Configure(app =>
                {
                    if (reExecuteStatusPages)
                    {
                        app.UseStatusCodePagesWithReExecute("/not-found");
                    }

                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapSessionCookieEndpoints();
                        endpoints.Map("/not-found", () => Results.Redirect("/login?returnUrl=%2Fnot-found"));
                    });
                }))
            .StartAsync();

    private static List<string> GetSetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values) ? [.. values] : [];

    /// <summary>A refresher that always ends the way the test says, through every member of the contract.</summary>
    private sealed class OutcomeRefresher(SessionRefreshOutcome outcome) : ICookieSessionRefresher
    {
        public Task<SessionTokenResult?> GetOrRefreshAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(outcome.Session);

        public Task<SessionRefreshOutcome> ValidateOrRefreshAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(outcome);

        public Task<SessionRefreshOutcome> RefreshAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(outcome);
    }

    private sealed class StubRefresher(SessionTokenResult? result) : ICookieSessionRefresher
    {
        public Task<SessionTokenResult?> GetOrRefreshAsync(
            HttpContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(result);

        public Task<SessionRefreshOutcome> ValidateOrRefreshAsync(
            HttpContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Outcome());

        public Task<SessionRefreshOutcome> RefreshAsync(
            HttpContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Outcome());

        private SessionRefreshOutcome Outcome() =>
            result is { } session ? SessionRefreshOutcome.Refreshed(session) : SessionRefreshOutcome.Rejected();
    }
}
