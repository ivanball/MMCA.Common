using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.JSInterop;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Web.Tests.SameOriginProxy;
using Moq;

namespace MMCA.Common.UI.Web.Tests.Services;

/// <summary>
/// The WebAssembly session end to end: the real client storage and auth state over the real
/// <c>POST /auth/session/token</c> endpoint and server-side refresher, with a fake identity endpoint
/// behind them. A signed-in user whose access token has expired stays signed in while the identity
/// endpoint is down, and is signed out only when the session is over.
/// </summary>
public sealed class WasmSessionOutageTests : IAsyncLifetime
{
    private FakeGateway _gateway = null!;

    public async ValueTask InitializeAsync() => _gateway = await FakeGateway.StartAsync();

    public async ValueTask DisposeAsync() => await _gateway.DisposeAsync();

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task IdentityOutage_KeepsTheUserSignedIn_AndTheNextReadRecovers(HttpStatusCode outage)
    {
        using var host = await ProxyHost.StartAsync(_gateway, optIn: false);
        using var browser = await SignedInBrowser.StartAsync(host, refreshToken: "refresh-1");
        _gateway.RefreshFailureStatus = outage;

        (await browser.Storage.GetAccessTokenAsync()).Should().BeNull("no usable token can be had while the identity endpoint is down");
        browser.SignOuts.Should().Be(0, "an outage says nothing about the session, so the user stays signed in");

        _gateway.RefreshFailureStatus = null;

        (await browser.Storage.GetAccessTokenAsync()).Should().NotBeNull("the refresh cookie survived the outage, so the next read refreshes");
        browser.SignOuts.Should().Be(0);
    }

    [Theory]
    [InlineData("refresh-1")]
    [InlineData(null)]
    public async Task SessionThatIsOver_SignsTheUserOutOnce(string? refreshToken)
    {
        using var host = await ProxyHost.StartAsync(_gateway, optIn: false);
        using var browser = await SignedInBrowser.StartAsync(host, refreshToken);
        _gateway.RefreshFailureStatus = HttpStatusCode.Unauthorized;

        (await browser.Storage.GetAccessTokenAsync()).Should().BeNull();

        browser.LastStatus.Should().Be(HttpStatusCode.Unauthorized, "a refused refresh token and a missing one both mean no session");
        browser.SignOuts.Should().Be(1);
    }

    /// <summary>
    /// A WebAssembly client signed in with an expired access token. Its JS runtime stands in for
    /// <c>mmcaAuthSession.getToken</c> (mmca-auth-cookie.js): it posts to the token endpoint with the
    /// session cookies, answers null for a 401 and throws for any other failure.
    /// </summary>
    private sealed class SignedInBrowser : IDisposable
    {
        private readonly HttpClient _client;
        private readonly string? _refreshToken;

        // The user the gateway's rotated token names: a renewal keeps the account.
        private readonly string _expired = Jwt.Create(DateTime.UtcNow.AddMinutes(-5), "rotated-user");

        private SignedInBrowser(IHost host, string? refreshToken)
        {
            _client = host.GetTestClient();
            _refreshToken = refreshToken;

            var js = new Mock<IJSRuntime>();
            js.Setup(j => j.InvokeAsync<string?>("mmcaAuthSession.getToken", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
                .Returns(() => new ValueTask<string?>(GetTokenAsync()));
            var cookieSync = new Mock<ISessionCookieSync>();
            cookieSync.Setup(c => c.SyncAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

            Storage = new WasmTokenStorageService(cookieSync.Object, new SameOriginProxyTokenRefresher(js.Object), timeProvider: null);
            new JwtAuthenticationStateProvider(Storage).AuthenticationStateChanged += _ => SignOuts++;
        }

        public WasmTokenStorageService Storage { get; }

        public int SignOuts { get; private set; }

        public HttpStatusCode? LastStatus { get; private set; }

        public static async Task<SignedInBrowser> StartAsync(IHost host, string? refreshToken)
        {
            var browser = new SignedInBrowser(host, refreshToken);
            await browser.Storage.SetTokensAsync(browser._expired, string.Empty);
            return browser;
        }

        public void Dispose() => _client.Dispose();

        private async Task<string?> GetTokenAsync()
        {
            using var request = ProxyHost.Request(HttpMethod.Post, "/auth/session/token", _expired, _refreshToken);
            using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
            LastStatus = response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new JSException($"mmcaAuthSession.getToken: HTTP {response.StatusCode}");
            }

            var body = await response.Content.ReadFromJsonAsync<API.SessionCookies.SessionTokenResponse>(TestContext.Current.CancellationToken);
            return body?.AccessToken;
        }
    }
}
