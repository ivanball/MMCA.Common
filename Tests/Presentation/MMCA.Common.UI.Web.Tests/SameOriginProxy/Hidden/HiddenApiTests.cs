using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.UI.Web.SameOriginProxy;
using MMCA.Common.UI.Web.Tests.ApiPassThrough;

namespace MMCA.Common.UI.Web.Tests.SameOriginProxy.Hidden;

/// <summary>
/// <c>SameOriginApiProxy:ForwardApiRequests</c> false: whatever is asked under the proxy's prefix is
/// answered 404 with an empty body and never reaches the API, while the circuit's two session handoffs
/// keep working and the client configuration stops naming the prefix. True, the default, changes nothing.
/// </summary>
public sealed class HiddenApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void ForwardApiRequests_IsTrueByDefault() =>
        new SameOriginApiProxySettings().ForwardApiRequests.Should().BeTrue();

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("PROPFIND")]
    public async Task EveryMethod_Is404WithAnEmptyBody_AndTheApiIsNotCalled(string method)
    {
        await using var site = await HiddenAsync();
        using var request = PassThroughSite.Request(new HttpMethod(method), "/api/orders/5?expand=lines");
        request.Headers.Add("X-CSRF", "1");

        await AssertHiddenAsync(site, request);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api/")]
    [InlineData("/API")]
    [InlineData("/Api/Orders")]
    [InlineData("/api/auth/login")]
    [InlineData("/api/auth/refresh")]
    [InlineData("/api/auth/revoke")]
    [InlineData("/api/hubs/notifications/negotiate")]
    public async Task ThePrefixItselfAndEveryPathUnderIt_InAnyCase_AreHidden(string path)
    {
        await using var site = await HiddenAsync();
        using var request = PassThroughSite.Request(HttpMethod.Post, path, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        request.Headers.Add("X-CSRF", "1");

        await AssertHiddenAsync(site, request);
    }

    // Each of these gets another answer from the forwarding proxy: 403 without the CSRF header or from
    // another origin, 204 for a preflight, an upgrade to a socket.
    [Theory]
    [InlineData("Origin", "https://evil.example.com")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Access-Control-Request-Method", "POST")]
    [InlineData("Authorization", "Bearer something")]
    [InlineData("X-Internal-Caller-Key", "0123456789abcdef0123456789abcdef")]
    public async Task NoHeader_ChangesTheAnswer(string name, string value)
    {
        await using var site = await HiddenAsync();
        using var request = PassThroughSite.Request(HttpMethod.Post, "/api/orders");
        request.Headers.TryAddWithoutValidation(name, value);

        await AssertHiddenAsync(site, request);
    }

    [Fact]
    public async Task AWebSocketUpgrade_IsHiddenToo()
    {
        await using var site = await HiddenAsync();
        using var request = PassThroughSite.Request(HttpMethod.Get, "/api/hubs/notifications");
        request.Headers.Add("Origin", PassThroughSite.Origin);
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
        request.Headers.Add("Sec-WebSocket-Version", "13");
        request.Headers.Add("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");

        await AssertHiddenAsync(site, request);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-5)]
    public async Task ASignedInVisitor_GetsTheSameAnswer_AndTheSessionIsNeitherRefreshedNorChanged(int accessTokenMinutes)
    {
        await using var site = await HiddenAsync();
        using var request = ProxyHost.Request(
            HttpMethod.Get,
            PassThroughSite.Origin + "/api/orders",
            Jwt.Create(DateTime.UtcNow.AddMinutes(accessTokenMinutes)),
            "refresh-1",
            csrf: true);

        await AssertHiddenAsync(site, request);
    }

    [Fact]
    public async Task AnotherConfiguredPrefix_IsTheOneThatIsHidden()
    {
        var configuration = PassThroughSite.Forwarding(false);
        configuration["SameOriginApiProxy:PathPrefix"] = "/bff";
        await using var site = await PassThroughSite.StartAsync(
            endpoints => endpoints.MapGet("/api/orders", () => "the website's own page"), configuration);
        using var hidden = PassThroughSite.Request(HttpMethod.Get, "/BFF/orders");
        using var own = PassThroughSite.Request(HttpMethod.Get, "/api/orders");

        await AssertHiddenAsync(site, hidden);
        using var ownResponse = await site.SendAsync(own);
        (await ownResponse.Content.ReadAsStringAsync(Ct)).Should().Be("the website's own page");
    }

    [Theory]
    [InlineData("/apiary")]
    [InlineData("/apiary/orders")]
    public async Task APathThatOnlyStartsWithTheSameLetters_IsNotHidden(string path)
    {
        await using var site = await HiddenAsync(endpoints => endpoints.MapGet("/apiary/{**rest}", static (string? rest) => Results.Text("beehives", rest is null ? null : "text/plain")));
        using var request = PassThroughSite.Request(HttpMethod.Get, path);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be("beehives");
    }

    [Fact]
    public Task TheEmpty404_IsNotReplacedByAStatusCodePage() =>
        AssertNoStatusCodePageAsync(app => app.UseStatusCodePages("text/plain", "page {0}"), "page 404");

    [Fact]
    public Task TheEmpty404_IsNotReplacedByAReExecutedPage() =>
        AssertNoStatusCodePageAsync(
            app => app.UseStatusCodePagesWithReExecute("/not-found-page"), "the website's not-found page");

    [Fact]
    public async Task TheTokenHandoff_WorksAsBefore()
    {
        var access = Jwt.Create(DateTime.UtcNow.AddMinutes(10));
        await using var site = await HiddenAsync();
        using var request = ProxyHost.Request(HttpMethod.Post, PassThroughSite.Origin + "/auth/session/handoff", access, "refresh-1", csrf: true);
        using var withoutCsrf = ProxyHost.Request(HttpMethod.Post, PassThroughSite.Origin + "/auth/session/handoff", access, "refresh-1");

        using var response = await site.SendAsync(request);
        using var refused = await site.SendAsync(withoutCsrf);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var handoff = JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("handoff").GetString();
        site.Host.Services.GetRequiredService<SessionHandoffProtector>().UnprotectAccessToken(handoff).Should().Be(access);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TheForcedTokenHandoff_StillRefreshesTheSession()
    {
        await using var site = await HiddenAsync();
        using var request = ProxyHost.Request(
            HttpMethod.Post,
            PassThroughSite.Origin + "/auth/session/handoff?refresh=1",
            Jwt.Create(DateTime.UtcNow.AddMinutes(10)),
            "refresh-1",
            csrf: true);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        site.Sessions.RefreshCalls.Should().Be(1);
    }

    [Fact]
    public async Task TheCookieHandoff_WorksAsBefore()
    {
        await using var site = await HiddenAsync();
        var protector = site.Host.Services.GetRequiredService<SessionHandoffProtector>();
        using var request = ProxyHost.Request(HttpMethod.Post, PassThroughSite.Origin + "/auth/session-cookie/handoff", csrf: true);
        request.Content = JsonContent.Create(new { handoff = protector.ProtectTokenPair(Jwt.Create(DateTime.UtcNow.AddMinutes(10)), "refresh-9") });

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        ProxyHost.SetCookies(response).Should().Contain(
            cookie => cookie.StartsWith($"{SessionCookieEndpoints.RefreshTokenCookieName}=refresh-9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheClientConfiguration_LeavesTheSameOriginEndpointOut()
    {
        await using var site = await HiddenAsync();

        (await ClientConfigAsync(site)).Should().Be("{\"api\":{\"apiEndpoint\":\"" + ProxyHost.WasmApiEndpoint + "\"},\"modules\":{}}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Forwarding_SetOrLeftOut_ChangesNothing(bool set)
    {
        await using var site = await PassThroughSite.StartAsync(configuration: set ? PassThroughSite.Forwarding(true) : null);
        using var request = PassThroughSite.Request(HttpMethod.Get, "/api/orders/5?expand=lines");

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var received = site.Api.Received.Should().ContainSingle().Subject;
        (received.Path + received.Query).Should().Be("/orders/5?expand=lines");
        (await ClientConfigAsync(site)).Should().Contain("\"sameOriginApiEndpoint\":\"/api/\"");
    }

    private static Task<PassThroughSite> HiddenAsync(
        Action<IEndpointRouteBuilder>? map = null,
        Action<IApplicationBuilder>? beforeRouting = null) =>
        PassThroughSite.StartAsync(map, PassThroughSite.Forwarding(false), beforeRouting: beforeRouting);

    private static async Task AssertHiddenAsync(PassThroughSite site, HttpRequestMessage request)
    {
        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();
        ProxyHost.SetCookies(response).Should().BeEmpty();
        site.Api.Received.Should().BeEmpty();
        site.Sessions.Seen.Should().BeEmpty();
        site.Sessions.RefreshCalls.Should().Be(0);
    }

    /// <summary>A missing page of the website gets <paramref name="page"/>; a hidden API path does not.</summary>
    private static async Task AssertNoStatusCodePageAsync(Action<IApplicationBuilder> statusCodePages, string page)
    {
        await using var site = await HiddenAsync(
            endpoints => endpoints.Map("/not-found-page", () => "the website's not-found page"),
            statusCodePages);
        using var missing = PassThroughSite.Request(HttpMethod.Get, "/no-such-page");
        using var hidden = PassThroughSite.Request(HttpMethod.Get, "/api/orders");

        using var missingResponse = await site.SendAsync(missing);
        (await missingResponse.Content.ReadAsStringAsync(Ct)).Should().Be(page, "the pages are on in this host");

        await AssertHiddenAsync(site, hidden);
    }

    private static async Task<string> ClientConfigAsync(PassThroughSite site)
    {
        using var request = PassThroughSite.Request(HttpMethod.Get, "/client-config");
        using var response = await site.SendAsync(request);
        return await response.Content.ReadAsStringAsync(Ct);
    }
}
