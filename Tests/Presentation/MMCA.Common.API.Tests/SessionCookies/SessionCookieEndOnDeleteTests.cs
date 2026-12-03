using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.API.SessionCookies;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// UI-502: on a host with <c>AddServerAuthSessionCookie</c> (the Blazor web head),
/// <c>DELETE /auth/session-cookie</c> ends the refresh session behind the refresh cookie at the
/// identity endpoint's <c>auth/session/end</c> before deleting the cookies. The call is best effort:
/// whatever it answers, the cookies are deleted and the browser gets 204.
/// </summary>
public sealed class SessionCookieEndOnDeleteTests
{
    private const string RefreshToken = "refresh-live-1";

    [Fact]
    public async Task Delete_WithARefreshCookie_EndsThatSessionAtTheIdentityEndpoint_AndDeletesTheCookies()
    {
        var identity = new RecordingIdentity(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var host = await CreateHostAsync(identity);

        using var response = await SendDeleteAsync(host, $"{SessionCookieEndpoints.RefreshTokenCookieName}={RefreshToken}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var call = identity.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be("/auth/session/end");
        var body = JsonElement.Parse(call.Body);
        body.EnumerateObject().Select(property => property.Name).Should().Equal(
            ["refreshToken"],
            "the published contract asks only for what the endpoint reads");
        body.GetProperty("refreshToken").GetString().Should().Be(RefreshToken);
        AssertCookiesDeleted(response);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Delete_WhenTheIdentityEndpointRefuses_StillDeletesTheCookiesAndAnswers204(HttpStatusCode status)
    {
        var identity = new RecordingIdentity(_ => new HttpResponseMessage(status));
        using var host = await CreateHostAsync(identity);

        using var response = await SendDeleteAsync(host, $"{SessionCookieEndpoints.RefreshTokenCookieName}={RefreshToken}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        identity.Calls.Should().ContainSingle();
        AssertCookiesDeleted(response);
    }

    [Fact]
    public async Task Delete_WhenTheIdentityEndpointIsUnreachable_StillDeletesTheCookiesAndAnswers204()
    {
        var identity = new RecordingIdentity(_ => throw new HttpRequestException("Connection refused"));
        using var host = await CreateHostAsync(identity);

        using var response = await SendDeleteAsync(host, $"{SessionCookieEndpoints.RefreshTokenCookieName}={RefreshToken}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertCookiesDeleted(response);
    }

    [Fact]
    public async Task Delete_WithNoRefreshCookie_CallsNothing_AndDeletesTheCookies()
    {
        var identity = new RecordingIdentity(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var host = await CreateHostAsync(identity);

        using var response = await SendDeleteAsync(host, cookie: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        identity.Calls.Should().BeEmpty();
        AssertCookiesDeleted(response);
    }

    [Fact]
    public async Task Delete_CrossSite_IsRefused403_AndEndsNothing()
    {
        var identity = new RecordingIdentity(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var host = await CreateHostAsync(identity);

        using var response = await SendDeleteAsync(host, $"{SessionCookieEndpoints.RefreshTokenCookieName}={RefreshToken}", crossSite: true);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        identity.Calls.Should().BeEmpty("another site must not be able to end the user's session either");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task EndAsync_WhenTheIdentityEndpointHangs_GivesUpAtItsTimeout()
    {
        var identity = new RecordingIdentity(_ => new HttpResponseMessage(HttpStatusCode.NoContent), hang: true);
        using var client = new HttpClient(identity) { BaseAddress = new Uri("http://identity/") };
        var sut = new CookieSessionEnder(new SingleClientFactory(client), NullLogger<CookieSessionEnder>.Instance)
        {
            Timeout = TimeSpan.FromMilliseconds(100),
        };
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieEndpoints.RefreshTokenCookieName}={RefreshToken}";

        var end = sut.EndAsync(context);

        await end.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        end.IsCompletedSuccessfully.Should().BeTrue("a hung identity call is abandoned, never surfaced to the sign-out");
    }

    private static void AssertCookiesDeleted(HttpResponseMessage response)
    {
        var setCookies = response.Headers.GetValues("Set-Cookie").ToList();
        setCookies.Should().Contain(c => c.StartsWith(SessionCookieEndpoints.AccessTokenCookieName + "=;", StringComparison.Ordinal));
        setCookies.Should().Contain(c => c.StartsWith(SessionCookieEndpoints.RefreshTokenCookieName + "=;", StringComparison.Ordinal));
    }

    private static async Task<HttpResponseMessage> SendDeleteAsync(IHost host, string? cookie, bool crossSite = false)
    {
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/auth/session-cookie");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (crossSite)
        {
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static Task<IHost> CreateHostAsync(RecordingIdentity identity) =>
        new HostBuilder()
            .ConfigureWebHost(webBuilder => webBuilder
                .UseTestServer()
                .UseEnvironment(Environments.Production)
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddLogging();
                    services.AddServerAuthSessionCookie("http://identity/");
                    services.AddHttpClient(CookieSessionRefresher.RefreshClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => identity);
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapSessionCookieEndpoints());
                }))
            .StartAsync();

    private sealed record IdentityCall(HttpMethod Method, string Path, string Body);

    /// <summary>The identity endpoint: records each call and answers, throws or hangs as told.</summary>
    private sealed class RecordingIdentity(Func<HttpRequestMessage, HttpResponseMessage> respond, bool hang = false) : HttpMessageHandler
    {
        public List<IdentityCall> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add(new IdentityCall(request.Method, request.RequestUri!.AbsolutePath, body));
            if (hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return respond(request);
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
