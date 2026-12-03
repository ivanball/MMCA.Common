using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace MMCA.Common.UI.Web.Tests.Hosting;

/// <summary>
/// UI-503: <c>UseMmcaBlazorWebPipeline</c> runs antiforgery AFTER authentication and authorization, the
/// order ASP.NET Core documents. An antiforgery token is bound to the signed-in user, so validating it
/// before authentication compares it against an anonymous principal and refuses every form a signed-in
/// user posts. Pinned by a post that carries a token issued to that user: it validates only when the
/// principal is already established.
/// </summary>
public sealed class AntiforgeryOrderTests
{
    private const string TestScheme = "AntiforgeryOrderTest";
    private const string TokenPath = "/antiforgery-order/token";
    private const string FormPath = "/antiforgery-order/form";

    [Fact]
    public async Task AFormPostedBySignedInUser_ValidatesAgainstThatUser()
    {
        var builder = BlazorWebHostHarness.CreateBuilder();
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, SignedInUserHandler>(TestScheme, _ => { });
        builder.Services.PostConfigure<AuthenticationOptions>(options =>
        {
            options.DefaultScheme = TestScheme;
            options.DefaultAuthenticateScheme = TestScheme;
        });
        await using var app = await BlazorWebHostHarness.StartAsync(
            builder,
            afterPipeline: web =>
            {
                web.MapGet(TokenPath, (HttpContext context, IAntiforgery antiforgery) =>
                    Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken));
                web.MapPost(FormPath, (HttpContext context) =>
                    Results.Text(context.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: true } ? "valid" : "invalid"))
                    .WithMetadata(new RequireAntiforgeryTokenAttribute());
            });
        using var client = app.GetTestClient();

        using var tokenResponse = await client.GetAsync(new Uri(TokenPath, UriKind.Relative), TestContext.Current.CancellationToken);
        var requestToken = await tokenResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var cookie = SetCookieHeaderValue.ParseList([.. tokenResponse.Headers.GetValues(HeaderNames.SetCookie)])
            .Single(value => value.Name.Value!.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(FormPath, UriKind.Relative))
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("__RequestVerificationToken", requestToken)]),
        };
        post.Headers.Add(HeaderNames.Cookie, $"{cookie.Name}={cookie.Value}");

        using var response = await client.SendAsync(post, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be(
            "valid",
            "the token was issued to the signed-in user, so antiforgery must see that user, not an anonymous one");
    }

    /// <summary>Authenticates every request as one fixed user.</summary>
    private sealed class SignedInUserHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "user-42"), new Claim(ClaimTypes.Name, "signed-in@example.com")],
                TestScheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), TestScheme)));
        }
    }
}
