using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using MMCA.Common.API.Authentication;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using Moq;
using AspNetAuthenticationService = Microsoft.AspNetCore.Authentication.IAuthenticationService;
using IAuthenticationService = MMCA.Common.Application.Auth.IAuthenticationService;

namespace MMCA.Common.API.Tests.Controllers.Auth;

/// <summary>
/// Proof key (RFC 7636, S256) on the external sign-in code exchange of <see cref="OAuthControllerBase"/>.
/// Each test drives the whole server round trip: the challenge request (with or without
/// <c>code_challenge</c>), the completion that mints the single-use code, and the exchange. The
/// shared store is an in-memory dictionary, so the exchange redeems exactly what the completion stored.
/// </summary>
public sealed class OAuthControllerBaseProofKeyTests
{
    private const string UIBaseUrl = "https://ui.example.com";
    private const string NativeReturnUrl = "myapp://oauth-complete";

    // RFC 7636 Appendix B: the published verifier and its S256 challenge.
    private const string RfcVerifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string RfcChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    // A well-formed verifier (43 unreserved characters) that is not the one the challenge was made from.
    private const string OtherVerifier = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public void RfcTestVector_ChallengeIsTheS256OfTheVerifier() =>
        S256(RfcVerifier).Should().Be(RfcChallenge, "the test vector itself must hold for the tests below to mean anything");

    [Fact]
    public async Task ChallengeFlow_WithTheMatchingVerifier_ReturnsTheTokenPair()
    {
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: RfcChallenge);

        var result = await harness.ExchangeAsync(code, RfcVerifier);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(harness.TokenPair);
    }

    [Fact]
    public async Task ChallengeFlow_WithAFreshRandomVerifier_ReturnsTheTokenPair()
    {
        var verifier = Base64UrlNoPadding(RandomNumberGenerator.GetBytes(32));
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: S256(verifier));

        var result = await harness.ExchangeAsync(code, verifier);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(harness.TokenPair);
    }

    [Fact]
    public async Task ChallengeFlow_WithAWrongVerifier_IsRefusedWith400()
    {
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: RfcChallenge);

        var result = await harness.ExchangeAsync(code, OtherVerifier);

        AssertInvalidCode(result);
    }

    [Fact]
    public async Task ChallengeFlow_WithAMalformedVerifier_IsRefusedWith400()
    {
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: RfcChallenge);

        // Too short for RFC 7636 (43..128 characters).
        var result = await harness.ExchangeAsync(code, "short");

        AssertInvalidCode(result);
    }

    [Fact]
    public async Task ChallengeFlow_WithoutAVerifier_IsRefusedWith400_AndCannotFallBackToTheUnboundPath()
    {
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: RfcChallenge);

        var withNull = await harness.ExchangeAsync(code, codeVerifier: null);
        var withEmpty = await harness.ExchangeAsync(code, codeVerifier: string.Empty);

        AssertInvalidCode(withNull);
        AssertInvalidCode(withEmpty);
        harness.Removed.Should().BeEmpty("a refused exchange redeems nothing");
    }

    [Fact]
    public async Task ChallengeFlow_TheCodeIsSingleUse_EvenWithTheMatchingVerifier()
    {
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: RfcChallenge);

        var first = await harness.ExchangeAsync(code, RfcVerifier);
        var second = await harness.ExchangeAsync(code, RfcVerifier);

        first.Should().BeOfType<OkObjectResult>();
        AssertInvalidCode(second);
    }

    // STRIDE-S-008 (RFC 8252 section 8.1): another app registered for the custom scheme could capture
    // a native redirect, so a native flow without a challenge is refused before any code is minted.
    [Fact]
    public async Task NoChallengeFlow_NativeReturnUrl_IsRefusedBeforeAnyCodeIsMinted()
    {
        var harness = new Harness();

        var redirect = await harness.CompleteAsync(codeChallenge: null);

        redirect.Should().StartWith(NativeReturnUrl).And.EndWith("?error=code_challenge_required").And.NotContain("code=");
        harness.Stored.Should().BeEmpty("a code nobody but the right app may redeem is never minted without the binding");
    }

    [Fact]
    public async Task NoChallengeFlow_WebReturnUrl_WithoutAVerifier_ReturnsTheTokenPairAsBefore()
    {
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: null, returnUrl: "https://app.example.com/dashboard");

        var result = await harness.ExchangeAsync(code, codeVerifier: null);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(harness.TokenPair);
    }

    // The spec does not name this case. The implementation refuses it, which matches OAuth 2.1
    // (a code_verifier for a code issued without a code_challenge is rejected).
    [Fact]
    public async Task NoChallengeFlow_WithAVerifierPresented_IsRefusedWith400()
    {
        var harness = new Harness();
        var code = await harness.SignInAsync(codeChallenge: null, returnUrl: "https://app.example.com/dashboard");

        var result = await harness.ExchangeAsync(code, RfcVerifier);

        AssertInvalidCode(result);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData(null)]
    public async Task ChallengeRequest_WithAMethodOtherThanS256_MintsNoCode(string? method)
    {
        var harness = new Harness();

        var redirect = await harness.CompleteAsync(codeChallenge: RfcChallenge, codeChallengeMethod: method);

        redirect.Should().NotContain("code=");
        redirect.Should().Contain("error=");
        harness.Stored.Should().BeEmpty("no token pair is minted for a flow nobody could redeem");
    }

    [Fact]
    public async Task ChallengeRequest_WithAMalformedChallenge_MintsNoCode()
    {
        var harness = new Harness();

        var redirect = await harness.CompleteAsync(codeChallenge: "not-a-challenge", codeChallengeMethod: "S256");

        redirect.Should().NotContain("code=");
        redirect.Should().Contain("error=");
        harness.Stored.Should().BeEmpty();
    }

    private static void AssertInvalidCode(IActionResult result) =>
        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Status.Should().Be(StatusCodes.Status400BadRequest);

    private static string S256(string verifier) =>
        Base64UrlNoPadding(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64UrlNoPadding(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>One controller over an in-memory shared store, a mocked provider sign-in and an allow-listed native scheme.</summary>
    private sealed class Harness
    {
        private readonly Dictionary<string, AuthenticationResponse> _store = new(StringComparer.Ordinal);
        private readonly Mock<AspNetAuthenticationService> _httpAuth = new();
        private readonly TestOAuthController _sut;
        private readonly DefaultHttpContext _httpContext;

        public Harness()
        {
            var cache = new Mock<ICacheService>();
            cache
                .Setup(x => x.SetAsync(It.IsAny<string>(), It.IsAny<AuthenticationResponse>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback((string key, AuthenticationResponse value, TimeSpan? _, CancellationToken _) =>
                {
                    _store[key] = value;
                    Stored.Add(key);
                })
                .Returns(Task.CompletedTask);
            cache
                .Setup(x => x.GetFromSharedStoreAsync<AuthenticationResponse>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string key, CancellationToken _) => _store.TryGetValue(key, out var value) ? value : default);
            cache
                .Setup(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string key, CancellationToken _) =>
                {
                    _store.Remove(key);
                    Removed.Add(key);
                })
                .Returns(Task.CompletedTask);

            var authService = new Mock<IAuthenticationService>();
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
                .ReturnsAsync(Result.Success(TokenPair));

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["OAuth:UIBaseUrl"] = UIBaseUrl,
                    ["OAuth:AllowedReturnUrlSchemes:0"] = "myapp",
                })
                .Build();

            _httpContext = new DefaultHttpContext { RequestServices = new SingleServiceProvider(_httpAuth.Object) };
            _sut = new TestOAuthController(authService.Object, cache.Object, configuration)
            {
                ControllerContext = new ControllerContext { HttpContext = _httpContext },
            };
        }

        public AuthenticationResponse TokenPair { get; } = new("the-access-token", "the-refresh-token", DateTime.UtcNow.AddHours(1));

        public List<string> Stored { get; } = [];

        public List<string> Removed { get; } = [];

        /// <summary>Runs the challenge and the completion, and returns the completion redirect URL.</summary>
        public async Task<string> CompleteAsync(string? codeChallenge, string? codeChallengeMethod = "S256", string returnUrl = NativeReturnUrl)
        {
            var query = new List<string>();
            if (codeChallenge is not null)
            {
                query.Add("code_challenge=" + Uri.EscapeDataString(codeChallenge));
            }

            if (codeChallengeMethod is not null && codeChallenge is not null)
            {
                query.Add("code_challenge_method=" + Uri.EscapeDataString(codeChallengeMethod));
            }

            _httpContext.Request.QueryString = query.Count == 0 ? QueryString.Empty : new QueryString("?" + string.Join('&', query));

            // The provider round trip hands the challenge properties back through the framework's own
            // serializer (the state parameter, then the external cookie), never as the same instance.
            var challenge = _sut.GoogleLogin(new Uri(returnUrl), state: "client-state");
            var properties = PropertiesSerializer.Default.Deserialize(PropertiesSerializer.Default.Serialize(challenge.Properties!));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "provider-key-1"), new Claim(ClaimTypes.Email, "user@example.com")],
                "Google"));
            _httpAuth
                .Setup(x => x.AuthenticateAsync(It.IsAny<HttpContext>(), ExternalAuthExtensions.ExternalLoginScheme))
                .ReturnsAsync(AuthenticateResult.Success(
                    new AuthenticationTicket(principal, properties, ExternalAuthExtensions.ExternalLoginScheme)));

            _httpContext.Request.QueryString = QueryString.Empty;
            var result = await _sut.CompleteAsync();
            return result.Should().BeOfType<RedirectResult>().Which.Url;
        }

        /// <summary>Runs the challenge and the completion, and returns the single-use code from the redirect.</summary>
        public async Task<string> SignInAsync(string? codeChallenge, string returnUrl = NativeReturnUrl)
        {
            var redirect = await CompleteAsync(codeChallenge, returnUrl: returnUrl);
            var query = new Uri(redirect).Query.TrimStart('?');
            var code = query.Split('&').Select(static p => p.Split('=', 2)).Where(static p => p[0] == "code").Select(static p => p[1]).SingleOrDefault();
            code.Should().NotBeNull($"the completion should redirect with a code, got '{redirect}'").And.MatchRegex("^[0-9A-F]{64}$");
            return code;
        }

        public Task<IActionResult> ExchangeAsync(string code, string? codeVerifier) =>
            _sut.ExchangeAsync(new OAuthCodeExchangeRequest(code) { CodeVerifier = codeVerifier }, CancellationToken.None);
    }

    private sealed class SingleServiceProvider(AspNetAuthenticationService authenticationService) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(AspNetAuthenticationService) ? authenticationService : null;
    }
}
