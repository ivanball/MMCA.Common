using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.API.SessionCookies;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// The session-cookie endpoints are claims-only toward the browser on every host: the token endpoint
/// hands script a claims-only token instead of the credential, no endpoint accepts tokens from
/// script (the server is the only writer of the cookies), and the cookies carry the configured
/// SameSite. The routes themselves are pinned by <see cref="SessionCookieEndpointsTests"/>.
/// </summary>
public sealed class ClaimsOnlySessionCookieEndpointsTests
{
    [Fact]
    public async Task PostSessionToken_ReturnsAnUnsignedClaimsCopy_NeverTheCredential()
    {
        var accessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            claims: [new Claim("sub", "42")],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("claims-only-endpoint-tests-key-long-enough-for-hs256")),
                SecurityAlgorithms.HmacSha256)));
        using var host = await CreateHostAsync(new SessionTokenResult(accessToken, DateTime.UtcNow.AddMinutes(10)));
        using HttpClient client = host.GetTestClient();

        using var response = await client.PostAsync(new Uri("/auth/session/token", UriKind.Relative), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<SessionTokenResponse>(TestContext.Current.CancellationToken);
        payload!.AccessToken.Should().NotBe(accessToken).And.EndWith(".");
        new JwtSecurityTokenHandler().ReadJwtToken(payload.AccessToken).Subject.Should().Be("42");
    }

    [Fact]
    public async Task PostSessionCookie_IsNotMapped_SoScriptCannotSeedTheCookies()
    {
        using var host = await CreateHostAsync(result: null);
        using HttpClient client = host.GetTestClient();
        using var content = new StringContent(
            """{"accessToken":"forged-access","refreshToken":"forged-refresh"}""",
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync(
            new Uri("/auth/session-cookie", UriKind.Relative),
            content,
            TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.Should().BeFalse("the server is the only writer of the session cookies");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task DeleteSessionCookie_UsesTheConfiguredSameSite()
    {
        using var host = await CreateHostAsync(result: null);
        using HttpClient client = host.GetTestClient();

        using var response = await client.DeleteAsync(new Uri("/auth/session-cookie", UriKind.Relative), TestContext.Current.CancellationToken);

        response.Headers.GetValues("Set-Cookie").Should().OnlyContain(c => c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<IHost> CreateHostAsync(SessionTokenResult? result) =>
        new HostBuilder()
            .ConfigureWebHost(webBuilder => webBuilder
                .UseTestServer()
                .UseEnvironment(Environments.Production)
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<ICookieSessionRefresher>(new StubRefresher(result));
                    services.AddSingleton(TestCookieProtection.Provider);
                    services.AddSingleton(TimeProvider.System);
                    services.Configure<SessionCookieSettings>(settings => settings.SameSite = SameSiteMode.Strict);
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapSessionCookieEndpoints());
                }))
            .StartAsync();

    private sealed class StubRefresher(SessionTokenResult? result) : ICookieSessionRefresher
    {
        public Task<SessionTokenResult?> GetOrRefreshAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);

        public Task<SessionRefreshOutcome> ValidateOrRefreshAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(Outcome());

        public Task<SessionRefreshOutcome> RefreshAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(Outcome());

        private SessionRefreshOutcome Outcome() =>
            result is { } session ? SessionRefreshOutcome.Refreshed(session) : SessionRefreshOutcome.Rejected();
    }
}
