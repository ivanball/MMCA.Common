using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.UI.Web.SameOriginProxy;

namespace MMCA.Common.UI.Web.Tests.SameOriginProxy;

/// <summary>
/// The sign-in, refresh and sign-out flows through the proxy, plus the Blazor Server circuit's
/// handoff endpoints: a token pair from the gateway lands only in the HttpOnly cookies and the browser
/// gets a body with the credentials stripped; a refresh is answered from the refresh cookie; a
/// sign-out forwards the bearer and clears the cookies; the circuit trades only protected handoffs.
/// </summary>
public sealed class SameOriginApiProxyAuthFlowTests : IAsyncLifetime
{
    private FakeGateway _gateway = null!;

    public async ValueTask InitializeAsync() => _gateway = await FakeGateway.StartAsync();

    public async ValueTask DisposeAsync() => await _gateway.DisposeAsync();

    [Fact]
    public async Task Login_MovesTheTokenPairIntoStrictHttpOnlyCookies_AndStripsItFromTheBody()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/api/auth/login", csrf: true);
        request.Content = JsonContent.Create(new LoginRequest("ada@example.com", "secret"));

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().NotContain(_gateway.LoginAccessToken).And.NotContain(FakeGateway.LoginRefreshToken);

        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("refreshToken").GetString().Should().BeEmpty();
        var claimsOnly = new JwtSecurityTokenHandler().ReadJwtToken(json.RootElement.GetProperty("accessToken").GetString());
        claimsOnly.Header.Alg.Should().Be("none", "the browser only gets an unsigned claims copy");
        claimsOnly.Subject.Should().Be("login-user");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();

        var cookies = ProxyHost.SetCookies(response);
        TestCookieProtection.ReadAccessCookie(cookies).Should().Be(_gateway.LoginAccessToken, "the server writes the access cookie DataProtection-protected");
        cookies.Should().Contain(c => c.StartsWith($"{SessionCookieEndpoints.RefreshTokenCookieName}={FakeGateway.LoginRefreshToken}", StringComparison.Ordinal));
        cookies.Should().OnlyContain(c => c.Contains("httponly", StringComparison.OrdinalIgnoreCase) && c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignInLinkRedeem_IsTokenIssuingByDefault_SoTheBrowserLandsSignedIn()
    {
        // No AdditionalTokenIssuingPaths configured: the default list alone must cover the redeem, or
        // a redeemed sign-in link authenticates the API and leaves the browser signed out (ADC #315).
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/api/auth/sign-in-link/redeem", csrf: true);
        request.Content = JsonContent.Create(new RedeemSignInLinkRequest("ada@example.com", "link-token", AcceptedTerms: false));

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().NotContain(_gateway.LoginAccessToken).And.NotContain(FakeGateway.LoginRefreshToken);
        var cookies = ProxyHost.SetCookies(response);
        TestCookieProtection.ReadAccessCookie(cookies).Should().Be(_gateway.LoginAccessToken, "the server writes the access cookie DataProtection-protected");
        cookies.Should().Contain(c => c.StartsWith($"{SessionCookieEndpoints.RefreshTokenCookieName}={FakeGateway.LoginRefreshToken}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PasskeySignIn_IsTokenIssuingByDefault_SoTheBrowserLandsSignedIn()
    {
        // The default list alone must cover the passkey sign-in (ADR-139), or the API signs the user
        // in while the browser keeps no session cookie.
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/api/auth/passkeys/signin", csrf: true);
        request.Content = JsonContent.Create(new { flowId = "flow", credential = new { id = "x" } });

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().NotContain(_gateway.LoginAccessToken).And.NotContain(FakeGateway.LoginRefreshToken);
        var cookies = ProxyHost.SetCookies(response);
        TestCookieProtection.ReadAccessCookie(cookies).Should().Be(_gateway.LoginAccessToken, "the server writes the access cookie DataProtection-protected");
        cookies.Should().Contain(c => c.StartsWith($"{SessionCookieEndpoints.RefreshTokenCookieName}={FakeGateway.LoginRefreshToken}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_IsAnsweredByTheProxy_FromTheRefreshCookie()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/api/auth/refresh", Jwt.Create(DateTime.UtcNow.AddMinutes(10)), "refresh-1", csrf: true);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _gateway.RefreshCalls.Should().Be(1);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().NotContain(_gateway.RotatedAccessToken).And.NotContain(FakeGateway.RotatedRefreshToken);
        ProxyHost.SetCookies(response).Should().Contain(c => c.Contains(FakeGateway.RotatedRefreshToken, StringComparison.Ordinal));
    }

    // Both sign-outs end this browser's session: the everyday Logout (auth/revoke/current, this device
    // only) and the sign-out everywhere (auth/revoke). A this-device Logout that left the cookies in
    // place would keep the browser signed in after the user signed out.
    [Theory]
    [InlineData("/api/auth/revoke")]
    [InlineData("/api/auth/revoke/current")]
    public async Task Revoke_ForwardsTheBearer_ThenClearsTheCookies(string path)
    {
        var access = Jwt.Create(DateTime.UtcNow.AddMinutes(10));
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, path, access, "refresh-1", csrf: true);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _gateway.Seen.Should().ContainSingle().Which.Authorization.Should().Be($"Bearer {access}");
        ProxyHost.SetCookies(response).Should().HaveCount(2).And.OnlyContain(c => c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SessionTokenEndpoint_HandsScriptAClaimsCopy_NeverTheAccessToken()
    {
        var access = Jwt.Create(DateTime.UtcNow.AddMinutes(10));
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session/token", access, "refresh-1");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        var payload = await response.Content.ReadFromJsonAsync<SessionTokenResponse>(TestContext.Current.CancellationToken);
        payload!.AccessToken.Should().NotBe(access);
        new JwtSecurityTokenHandler().ReadJwtToken(payload.AccessToken).Header.Alg.Should().Be("none");
    }

    [Fact]
    public async Task TokenHandoff_ReturnsCiphertextOnlyTheServerCanOpen()
    {
        var access = Jwt.Create(DateTime.UtcNow.AddMinutes(10));
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session/handoff", access, "refresh-1", csrf: true);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().NotContain(access);
        var handoff = JsonElement.Parse(body).GetProperty("handoff").GetString();
        var protector = host.Services.GetRequiredService<SessionHandoffProtector>();
        protector.UnprotectAccessToken(handoff).Should().Be(access);
        protector.UnprotectTokenPair(handoff).Should().BeNull("an access-token handoff cannot be replayed as a cookie write");
    }

    [Fact]
    public async Task TokenHandoff_WithAnUnexpiredAccessCookie_DoesNotCallTheIdentityEndpoint()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session/handoff", Jwt.Create(DateTime.UtcNow.AddMinutes(10)), "refresh-1", csrf: true);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _gateway.RefreshCalls.Should().Be(0);
    }

    [Fact]
    public async Task TokenHandoff_ForcedRefresh_RefreshesEvenWithAnUnexpiredAccessCookie()
    {
        // Run 23 O-53: the circuit renews a token an API refused, and the cookie still holds it.
        var refused = Jwt.Create(DateTime.UtcNow.AddMinutes(10));
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session/handoff?refresh=1", refused, "refresh-1", csrf: true);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _gateway.RefreshCalls.Should().Be(1);
        var handoff = JsonElement.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).GetProperty("handoff").GetString();
        host.Services.GetRequiredService<SessionHandoffProtector>().UnprotectAccessToken(handoff)
            .Should().Be(_gateway.RotatedAccessToken, "the refused token must never come back");
    }

    [Fact]
    public async Task TokenHandoff_ForcedRefreshRefused_Is401_SoTheCircuitSignsOut()
    {
        // A locked account: the identity endpoint refuses the refresh token.
        _gateway.FailRefresh = true;
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session/handoff?refresh=1", Jwt.Create(DateTime.UtcNow.AddMinutes(10)), "refresh-1", csrf: true);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("no_session");
    }

    [Theory]
    [InlineData("/auth/session/handoff?refresh=1", true)]
    [InlineData("/auth/session/handoff", false)]
    public async Task TokenHandoff_RefreshUnavailable_Is503WithRetryAfter_NotASignOut(string path, bool unexpiredAccessCookie)
    {
        _gateway.RefreshFailureStatus = HttpStatusCode.ServiceUnavailable;
        _gateway.RefreshRetryAfter = "17";
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        var access = unexpiredAccessCookie ? Jwt.Create(DateTime.UtcNow.AddMinutes(10)) : null;
        using var request = ProxyHost.Request(HttpMethod.Post, path, access, "refresh-1", csrf: true);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "a blip at the identity endpoint is not a sign-out");
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(17));
        ProxyHost.SetCookies(response).Should().BeEmpty("the session cookies must survive a transient refresh failure");
    }

    [Fact]
    public async Task TokenHandoff_WithoutTheCsrfHeader_Is403()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session/handoff", Jwt.Create(DateTime.UtcNow.AddMinutes(10)), "refresh-1");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CookieHandoff_WritesTheCookiesFromAProtectedPair_AndRefusesAnythingElse()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        var protector = host.Services.GetRequiredService<SessionHandoffProtector>();
        var access = Jwt.Create(DateTime.UtcNow.AddMinutes(10));

        using var good = ProxyHost.Request(HttpMethod.Post, "/auth/session-cookie/handoff", csrf: true);
        good.Content = JsonContent.Create(new { handoff = protector.ProtectTokenPair(access, "refresh-9") });
        using var goodResponse = await client.SendAsync(good, TestContext.Current.CancellationToken);

        using var forged = ProxyHost.Request(HttpMethod.Post, "/auth/session-cookie/handoff", csrf: true);
        forged.Content = JsonContent.Create(new { handoff = protector.ProtectAccessToken(access) });
        using var forgedResponse = await client.SendAsync(forged, TestContext.Current.CancellationToken);

        goodResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        ProxyHost.SetCookies(goodResponse).Should().Contain(c => c.StartsWith($"{SessionCookieEndpoints.RefreshTokenCookieName}=refresh-9", StringComparison.Ordinal));
        forgedResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        ProxyHost.SetCookies(forgedResponse).Should().BeEmpty();
    }

    // UI-502: a circuit sign-in writes a new session through the handoff; a view-as overlay left from
    // the previous session would otherwise open the new one on the viewed account.
    [Fact]
    public async Task CookieHandoff_UnderAViewAsOverlay_ExpiresTheOverlay()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        var protector = host.Services.GetRequiredService<SessionHandoffProtector>();
        var access = Jwt.Create(DateTime.UtcNow.AddMinutes(10));
        using var request = ProxyHost.Request(
            HttpMethod.Post,
            "/auth/session-cookie/handoff",
            csrf: true,
            viewAsToken: Jwt.Create(DateTime.UtcNow.AddMinutes(10), "viewed-user"));
        request.Content = JsonContent.Create(new { handoff = protector.ProtectTokenPair(access, "refresh-9") });

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var cookies = ProxyHost.SetCookies(response);
        cookies.Should().Contain(c => c.StartsWith($"{SessionCookieEndpoints.RefreshTokenCookieName}=refresh-9", StringComparison.Ordinal));
        cookies.Should().ContainSingle(c => c.StartsWith(ViewAsOverlayCookie.Name + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CookieHandoff_WithNoOverlay_WritesNoOverlayCookie()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        var protector = host.Services.GetRequiredService<SessionHandoffProtector>();
        using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session-cookie/handoff", csrf: true);
        request.Content = JsonContent.Create(new { handoff = protector.ProtectTokenPair(Jwt.Create(DateTime.UtcNow.AddMinutes(10)), "refresh-9") });

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        ProxyHost.SetCookies(response).Should().NotContain(c => c.StartsWith(ViewAsOverlayCookie.Name, StringComparison.Ordinal));
    }

    // UI-502: the circuit's sign-out reaches the session-cookie DELETE through script; it ends the
    // view-as overlay as well as the session.
    [Fact]
    public async Task SessionCookieDelete_UnderAViewAsOverlay_ExpiresTheSessionAndTheOverlay()
    {
        using var host = await ProxyHost.StartAsync(_gateway);
        using var client = host.GetTestClient();
        using var request = ProxyHost.Request(
            HttpMethod.Delete,
            "/auth/session-cookie",
            Jwt.Create(DateTime.UtcNow.AddMinutes(10), "admin"),
            "refresh-1",
            viewAsToken: Jwt.Create(DateTime.UtcNow.AddMinutes(10), "viewed-user"));

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var cookies = ProxyHost.SetCookies(response);
        cookies.Should().Contain(c => c.StartsWith(SessionCookieEndpoints.AccessTokenCookieName + "=;", StringComparison.Ordinal));
        cookies.Should().ContainSingle(c => c.StartsWith(ViewAsOverlayCookie.Name + "=;", StringComparison.Ordinal));
    }
}
