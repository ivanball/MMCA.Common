using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.UI.Web.ApiPassThrough;
using MMCA.Common.UI.Web.Tests.SameOriginProxy;

namespace MMCA.Common.UI.Web.Tests.ApiPassThrough;

/// <summary>
/// <c>MapSignInCallback</c>: the browser's return from an external sign-in reaches the hidden API with
/// its query and its cookies, except the framework's own session, and with the website named as the
/// host. The API's redirect and its cookies come back as the API wrote them.
/// </summary>
public sealed class SignInCallbackTests
{
    private const string CallbackPath = "/signin-google";
    private const string Query = "?code=4%2F0AbC%2Bd&state=x%20y%3Dz&scope=email+profile";
    private const string Correlation = ".AspNetCore.Correlation.k3y=N";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheQueryAndTheOtherCookies_GoAlong_WhateverForwardApiRequestsSays(bool forward)
    {
        await using var site = await PassThroughSite.StartAsync(MapCallback, PassThroughSite.Forwarding(forward));
        using var request = Callback(CallbackPath + Query, $"theme=dark; {Correlation}");

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Method.Should().Be("GET");
        received.Path.Should().Be(CallbackPath, "with no API path the API is asked at the same path");
        received.Query.Should().Be(Query);
        received.Cookies().Should().BeEquivalentTo("theme=dark", Correlation);
    }

    [Fact]
    public async Task AnApiPath_IsWhereTheCallbackGoes()
    {
        await using var site = await PassThroughSite.StartAsync(
            endpoints => endpoints.MapSignInCallback(CallbackPath, "/auth/external/google"));
        using var request = Callback(CallbackPath + Query);

        using var response = await site.SendAsync(request);

        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Path.Should().Be("/auth/external/google");
        received.Query.Should().Be(Query);
    }

    // An expired session: the same-origin proxy would refresh it and attach a bearer. This mapping does neither.
    [Fact]
    public async Task TheFrameworksSessionCookies_AreHeldBack_AndTheSessionIsLeftAlone()
    {
        await using var site = await PassThroughSite.StartAsync(MapCallback);
        using var request = ProxyHost.Request(
            HttpMethod.Get,
            PassThroughSite.Origin + CallbackPath,
            accessToken: Jwt.Create(DateTime.UtcNow.AddMinutes(-5)),
            refreshToken: "refresh-1",
            viewAsToken: Jwt.CreateViewAs(DateTime.UtcNow.AddMinutes(10), "viewed-user"));

        using var response = await site.SendAsync(request);

        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Cookies().Should().Equal("theme=dark");
        received.Header("Authorization").Should().BeNull();
        site.Sessions.RefreshCalls.Should().Be(0);
        ProxyHost.SetCookies(response).Should().BeEmpty();
    }

    [Fact]
    public async Task WithOnlySessionCookies_NoCookieGoesAlong()
    {
        await using var site = await PassThroughSite.StartAsync(MapCallback);
        using var request = Callback(
            CallbackPath,
            $"{SessionCookieEndpoints.AccessTokenCookieName}=a; {SessionCookieEndpoints.RefreshTokenCookieName}=b; {ViewAsOverlayCookie.Name}=c");

        using var response = await site.SendAsync(request);

        site.Api.Received.Should().ContainSingle().Which.Cookies().Should().BeEmpty();
    }

    [Fact]
    public async Task TheAuthorizationHeader_DoesNotGoAlong()
    {
        await using var site = await PassThroughSite.StartAsync(MapCallback);
        using var request = Callback(CallbackPath);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer planted");

        using var response = await site.SendAsync(request);

        site.Api.Received.Should().ContainSingle().Which.Header("Authorization").Should().BeNull();
    }

    [Fact]
    public async Task ForwardedHostAndProto_NameTheWebsite_NeverWhatTheCallerWrote()
    {
        await using var site = await PassThroughSite.StartAsync(MapCallback);
        using var request = Callback(CallbackPath);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "http");

        using var response = await site.SendAsync(request);

        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Header("X-Forwarded-Host").Should().Be("shop.example.com");
        received.Header("X-Forwarded-Proto").Should().Be("https");
    }

    // The contract states X-Forwarded-For for the notice. Read here: the API counts the visitor of a
    // callback by the same header, so the entry it trusts (the rightmost) is the visitor's address.
    [Fact]
    public async Task ForwardedFor_EndsWithTheVisitorsAddress()
    {
        await using var site = await PassThroughSite.StartAsync(MapCallback);
        using var request = Callback(CallbackPath);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.66");

        using var response = await site.SendAsync(request);

        site.Api.Received.Should().ContainSingle().Which.Header("X-Forwarded-For")!
            .Split(',')[^1].Trim().Should().Be(PassThroughSite.VisitorAddress);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    public async Task ARedirectAndItsCookies_ComeBackUntouched_AndTheWebsiteFollowsNothing(int status)
    {
        const string location = "https://shop.example.com/auth/complete?ticket=a%2Fb#done";
        string[] cookies =
        [
            "mmca_external=abc%3D; expires=Fri, 01 Jan 2027 00:00:00 GMT; path=/auth; secure; samesite=none; httponly",
            ".AspNetCore.Correlation.k3y=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/signin-google; secure; samesite=none; httponly",
        ];
        await using var site = await PassThroughSite.StartAsync(MapCallback);
        site.Api.Answer = context =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.Location = location;
            foreach (var cookie in cookies)
            {
                context.Response.Headers.Append("Set-Cookie", cookie);
            }

            return Task.CompletedTask;
        };
        using var request = Callback(CallbackPath + Query);

        using var response = await site.SendAsync(request);

        ((int)response.StatusCode).Should().Be(status);
        response.Headers.Location!.OriginalString.Should().Be(location);
        ProxyHost.SetCookies(response).Should().Equal(cookies);
        site.Api.Received.Should().ContainSingle("the browser follows the redirect, not the website");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("HEAD")]
    public async Task AnotherMethod_Is405_WithoutCallingTheApi(string method)
    {
        await using var site = await PassThroughSite.StartAsync(MapCallback);
        using var request = PassThroughSite.Request(new HttpMethod(method), CallbackPath);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        site.Api.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task TheCallback_GoesToTheGatewayAddress()
    {
        await using var site = await PassThroughSite.StartAsync(
            MapCallback,
            new Dictionary<string, string?> { ["SameOriginApiProxy:GatewayAddress"] = "http://hidden-api:8080" });
        using var request = Callback(CallbackPath);

        using var response = await site.SendAsync(request);

        site.Api.Received.Should().ContainSingle().Which.Header("Host").Should().Be("hidden-api:8080");
    }

    private static void MapCallback(IEndpointRouteBuilder endpoints) => endpoints.MapSignInCallback(CallbackPath);

    private static HttpRequestMessage Callback(string pathAndQuery, string? cookies = null)
    {
        var request = PassThroughSite.Request(HttpMethod.Get, pathAndQuery);
        if (cookies is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        return request;
    }
}
