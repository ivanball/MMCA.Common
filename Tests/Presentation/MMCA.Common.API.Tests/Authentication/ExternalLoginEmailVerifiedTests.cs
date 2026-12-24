using System.Security.Claims;
using System.Text.Json;
using AspNet.Security.OAuth.Apple;
using AspNet.Security.OAuth.GitHub;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Authentication;
using MMCA.Common.API.Tests.Controllers.Auth;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;
using Moq;
using AspNetAuthenticationService = Microsoft.AspNetCore.Authentication.IAuthenticationService;
using IAuthenticationService = MMCA.Common.Application.Auth.IAuthenticationService;

namespace MMCA.Common.API.Tests.Authentication;

/// <summary>
/// Security fix 2026-12-03 item A3, the part that lives in Common: the provider's email-verified
/// assertion reaches <c>IAuthenticationService.ExternalLoginAsync</c> as its <c>emailVerified</c>
/// argument. Each case runs the built-in provider's real claim mapping (the options
/// <c>AddExternalAuthProviders</c> registers) over the provider's own payload shape, then the OAuth
/// completion endpoint over the resulting principal, and reads the flag the sign-in service received:
/// true only when the provider asserts it, false when it is absent, false or unparseable.
/// </summary>
public sealed class ExternalLoginEmailVerifiedTests
{
    [Theory]
    [InlineData("""{"id":"g-1","sub":"g-1","email":"user@example.com","email_verified":true}""", true)]
    [InlineData("""{"id":"g-1","sub":"g-1","email":"user@example.com","verified_email":true}""", true)]
    [InlineData("""{"id":"g-1","sub":"g-1","email":"user@example.com","email_verified":false}""", false)]
    [InlineData("""{"id":"g-1","sub":"g-1","email":"user@example.com"}""", false)]
    public async Task Google_TheUserinfoAssertionReachesTheSignInService(string userinfo, bool expected)
    {
        var principal = await MapAsync<GoogleOptions>(GoogleDefaults.AuthenticationScheme, GoogleConfig(), userinfo);

        (await CompleteAndCaptureAsync(principal)).Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"email_verified":"true"}""", true)]
    [InlineData("""{"email_verified":true}""", true)]
    [InlineData("""{"email_verified":"false"}""", false)]
    [InlineData("{}", false)]
    public async Task Apple_TheIdTokenAssertionReachesTheSignInService(string payload, bool expected)
    {
        var principal = await MapAsync<AppleAuthenticationOptions>(
            AppleAuthenticationDefaults.AuthenticationScheme,
            AppleConfig(),
            payload,
            new Claim(ClaimTypes.NameIdentifier, "apple-subject"),
            new Claim(ClaimTypes.Email, "user@example.com"));

        (await CompleteAndCaptureAsync(principal)).Should().Be(expected);
    }

    [Fact]
    public async Task GitHub_AssertsNothing_SoTheSignInServiceReceivesFalse()
    {
        var principal = await MapAsync<GitHubAuthenticationOptions>(
            GitHubAuthenticationDefaults.AuthenticationScheme,
            GitHubConfig(),
            """{"id":583231,"login":"octocat","name":"The Octocat","email":"octocat@github.com"}""");

        (await CompleteAndCaptureAsync(principal)).Should().BeFalse("GitHub's profile carries no verification signal");
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("")]
    [InlineData("1")]
    public async Task AnUnparseableAssertion_ReadsAsUnverified(string value)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "k-1"),
                new Claim(ClaimTypes.Email, "user@example.com"),
                new Claim("email_verified", value),
            ],
            "Google"));

        (await CompleteAndCaptureAsync(principal)).Should().BeFalse();
    }

    // -- Helpers --
    private static Dictionary<string, string?> GoogleConfig() => new(StringComparer.Ordinal)
    {
        ["OAuth:Google:ClientId"] = "google-client-id",
        ["OAuth:Google:ClientSecret"] = "google-client-secret",
    };

    private static Dictionary<string, string?> GitHubConfig() => new(StringComparer.Ordinal)
    {
        ["OAuth:GitHub:ClientId"] = "github-client-id",
        ["OAuth:GitHub:ClientSecret"] = "github-client-secret",
    };

    private static Dictionary<string, string?> AppleConfig() => new(StringComparer.Ordinal)
    {
        ["OAuth:Apple:ClientId"] = "com.example.app.signin",
        ["OAuth:Apple:TeamId"] = "TEAM123456",
        ["OAuth:Apple:KeyId"] = "KEY1234567",
        ["OAuth:Apple:PrivateKeyPem"] = "-----BEGIN PRIVATE KEY-----\nnot-a-real-key\n-----END PRIVATE KEY-----",
    };

    /// <summary>Runs the registered provider's claim actions over <paramref name="payload"/>.</summary>
    private static async Task<ClaimsPrincipal> MapAsync<TOptions>(
        string scheme,
        Dictionary<string, string?> configuration,
        string payload,
        params Claim[] seed)
        where TOptions : OAuthOptions
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddExternalAuthProviders(new ConfigurationBuilder().AddInMemoryCollection(configuration).Build());
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<TOptions>>().Get(scheme);

        var identity = new ClaimsIdentity(seed, scheme);
        using var document = JsonDocument.Parse(payload);
        foreach (var action in options.ClaimActions)
        {
            action.Run(document.RootElement, identity, scheme);
        }

        return new ClaimsPrincipal(identity);
    }

    /// <summary>Completes the OAuth callback over <paramref name="principal"/> and returns the flag passed on.</summary>
    private static async Task<bool?> CompleteAndCaptureAsync(ClaimsPrincipal principal)
    {
        var authService = new Mock<IAuthenticationService>();
        bool? captured = null;
        authService
            .Setup(x => x.ExternalLoginAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, string, bool, string?, string?, string?, CancellationToken>(
                (_, _, _, _, _, emailVerified, _, _, _, _) => captured = emailVerified)
            .ReturnsAsync(Result.Failure<AuthenticationResponse>(Error.Validation("Test.Stop", "stop here")));

        var httpAuth = new Mock<AspNetAuthenticationService>();
        var properties = new AuthenticationProperties { Items = { ["returnUrl"] = "/" } };
        httpAuth
            .Setup(x => x.AuthenticateAsync(It.IsAny<HttpContext>(), ExternalAuthExtensions.ExternalLoginScheme))
            .ReturnsAsync(AuthenticateResult.Success(
                new AuthenticationTicket(principal, properties, ExternalAuthExtensions.ExternalLoginScheme)));

        var services = new ServiceCollection();
        services.AddSingleton(httpAuth.Object);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["OAuth:UIBaseUrl"] = "https://ui.example.com" })
            .Build();
        var sut = new TestOAuthController(authService.Object, Mock.Of<ICacheService>(), configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() },
            },
        };

        await sut.CompleteAsync();

        captured.Should().NotBeNull("the completion must reach the sign-in service for the flag to be read");
        return captured;
    }
}
