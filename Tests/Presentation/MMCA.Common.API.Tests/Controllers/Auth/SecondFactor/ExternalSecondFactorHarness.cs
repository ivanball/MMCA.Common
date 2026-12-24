using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.API.Authentication;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.Http;
using Moq;
using AspNetAuthenticationService = Microsoft.AspNetCore.Authentication.IAuthenticationService;
using IAuthenticationService = MMCA.Common.Application.Auth.IAuthenticationService;

namespace MMCA.Common.API.Tests.Controllers.Auth.SecondFactor;

/// <summary>What <c>ExternalLoginAsync</c> was asked.</summary>
internal sealed record ExternalLoginCall(
    string Provider,
    string ProviderKey,
    string Email,
    string FirstName,
    string LastName,
    bool EmailVerified,
    string? TwoFactorCode)
{
    public string? IpAddress { get; init; }

    public string? UserAgent { get; init; }
}

/// <summary>An exchange answer as a client reads it: the status, the raw body and the parsed result.</summary>
internal sealed record ExchangeAnswer(int Status, string Body, Result<AuthenticationResponse> Result);

/// <summary>
/// Drives <see cref="OAuthControllerBase"/> end to end (challenge, completion, exchange) for an account with
/// a second factor. Every call runs on its own controller instance, over one shared store and one movable
/// clock, which the request services also carry. <see cref="Answer"/> is the account: by default it asks for
/// a code, refuses a wrong one and signs in with <see cref="RightCode"/>.
/// </summary>
internal sealed class ExternalSecondFactorHarness : IDisposable
{
    public const string RightCode = "123456";
    public const string WrongCode = "000000";
    public const string Email = "ada.lovelace@example.com";
    public const string ProviderKey = "provider-key-1815";
    public const string UIBaseUrl = "https://ui.example.com";
    public const string NativeReturnUrl = "myapp://oauth-complete";

    // RFC 7636 Appendix B: the published verifier and its S256 challenge.
    public const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    public const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
    public const string OtherVerifier = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private readonly Mock<IAuthenticationService> _authService = new();
    private readonly Mock<AspNetAuthenticationService> _httpAuth = new();
    private readonly ServiceProvider _services;
    private readonly IConfiguration _configuration;

    public ExternalSecondFactorHarness()
    {
        Clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
        Store = new ClockedSharedStore(Clock);
        Answer = code => Task.FromResult(DefaultAnswer(code));
        _authService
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
            .Returns((string provider, string key, string email, string first, string last, bool verified, string? code, string? ip, string? agent, CancellationToken _) =>
            {
                Calls.Enqueue(new ExternalLoginCall(provider, key, email, first, last, verified, code) { IpAddress = ip, UserAgent = agent });
                return Answer(code);
            });

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["OAuth:UIBaseUrl"] = UIBaseUrl,
                ["OAuth:AllowedReturnUrlSchemes:0"] = "myapp",
            })
            .Build();
        _services = new ServiceCollection()
            .AddSingleton(_httpAuth.Object)
            .AddSingleton<TimeProvider>(Clock)
            .BuildServiceProvider();
    }

    public FakeTimeProvider Clock { get; }

    public ClockedSharedStore Store { get; }

    public KeyedLock Lock { get; } = new();

    public AuthenticationResponse TokenPair { get; } =
        new("the-access-token", "the-refresh-token", new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc));

    /// <summary>How the account answers <c>ExternalLoginAsync</c>, given the code it was called with.</summary>
    public Func<string?, Task<Result<AuthenticationResponse>>> Answer { get; set; }

    /// <summary>The address the next calls come from.</summary>
    public IPAddress ClientAddress { get; set; } = IPAddress.Parse("192.0.2.1");

    /// <summary>The user agent the next calls are made with.</summary>
    public string ClientUserAgent { get; set; } = "test-agent";

    public ConcurrentQueue<ExternalLoginCall> Calls { get; } = [];

    /// <summary>The sign-ins attempted with a second-factor code.</summary>
    public IEnumerable<ExternalLoginCall> CallsWithACode => Calls.Where(c => !string.IsNullOrWhiteSpace(c.TwoFactorCode));

    public Result<AuthenticationResponse> DefaultAnswer(string? code) => code switch
    {
        _ when string.IsNullOrWhiteSpace(code) => Result.Failure<AuthenticationResponse>(TwoFactorErrors.TwoFactorRequired("IssueTokensAsync")),
        RightCode => Result.Success(TokenPair),
        _ => Result.Failure<AuthenticationResponse>(TwoFactorErrors.TwoFactorInvalid("IssueTokensAsync")),
    };

    /// <summary>Runs the challenge and the completion, and returns the completion redirect URL.</summary>
    public async Task<string> CompleteAsync(string returnUrl = "/orders", string? codeChallenge = null)
    {
        var sut = CreateController();
        sut.Request.QueryString = codeChallenge is null
            ? QueryString.Empty
            : new QueryString($"?code_challenge={codeChallenge}&code_challenge_method=S256");

        // The provider round trip hands the properties back through the framework's own serializer.
        var challenge = sut.GoogleLogin(new Uri(returnUrl, UriKind.RelativeOrAbsolute), state: "client-state");
        var properties = PropertiesSerializer.Default.Deserialize(PropertiesSerializer.Default.Serialize(challenge.Properties!));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, ProviderKey),
                new Claim(ClaimTypes.Email, Email),
                new Claim(ClaimTypes.GivenName, "Ada"),
                new Claim(ClaimTypes.Surname, "Lovelace"),
                new Claim(OidcClaimNormalizer.EmailVerifiedClaimType, "true"),
            ],
            "Google"));
        _httpAuth
            .Setup(x => x.AuthenticateAsync(It.IsAny<HttpContext>(), ExternalAuthExtensions.ExternalLoginScheme))
            .ReturnsAsync(AuthenticateResult.Success(new AuthenticationTicket(principal, properties, ExternalAuthExtensions.ExternalLoginScheme)));

        sut.Request.QueryString = QueryString.Empty;
        return (await sut.CompleteAsync()).Should().BeOfType<RedirectResult>().Which.Url;
    }

    /// <summary>Runs the challenge and the completion, and returns the single-use code from the redirect.</summary>
    public async Task<string> StartAsync(string returnUrl = "/orders", string? codeChallenge = null)
    {
        var redirect = await CompleteAsync(returnUrl, codeChallenge);
        QueryOf(redirect).Should().ContainKey("code", "the completion redirects with a single-use code, but went to '{0}'", redirect);
        return QueryOf(redirect)["code"];
    }

    /// <summary>One exchange call, on a controller of its own.</summary>
    public async Task<ExchangeAnswer> ExchangeAsync(
        string code,
        string? twoFactorCode = null,
        string? codeVerifier = null,
        CancellationToken requestAborted = default)
    {
        var action = await CreateController().ExchangeAsync(
            new OAuthCodeExchangeRequest(code) { CodeVerifier = codeVerifier, TwoFactorCode = twoFactorCode },
            requestAborted);

        // Read back with the client's own reader, so an answer counts only if the UI can act on it.
        var answer = action.Should().BeAssignableTo<ObjectResult>().Which;
        var status = answer.StatusCode ?? StatusCodes.Status200OK;
        var body = JsonSerializer.Serialize(answer.Value, JsonSerializerOptions.Web);
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, status == StatusCodes.Status200OK ? "application/json" : "application/problem+json"),
        };
        return new ExchangeAnswer(status, body, await ProblemDetailsResultReader.ReadAsync<AuthenticationResponse>(response, cancellationToken: CancellationToken.None));
    }

    public void VerifyTheExternalCookieWasCleared() =>
        _httpAuth.Verify(
            x => x.SignOutAsync(It.IsAny<HttpContext>(), ExternalAuthExtensions.ExternalLoginScheme, It.IsAny<AuthenticationProperties?>()),
            Times.Once);

    public static Dictionary<string, string> QueryOf(string url)
    {
        var start = url.IndexOf('?', StringComparison.Ordinal);
        return start < 0
            ? []
            : url[(start + 1)..].Split('&').Select(static p => p.Split('=', 2)).ToDictionary(static p => p[0], static p => p[1], StringComparer.Ordinal);
    }

    public void Dispose()
    {
        Lock.Dispose();
        _services.Dispose();
    }

    private LockingTestOAuthController CreateController()
    {
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Connection.RemoteIpAddress = ClientAddress;
        context.Request.Headers.UserAgent = ClientUserAgent;
        return new LockingTestOAuthController(_authService.Object, Store, _configuration, Lock)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }
}
