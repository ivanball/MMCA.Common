using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using AspNet.Security.OAuth.Apple;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.Authentication;
using MMCA.Common.API.Idempotency;
using MMCA.Common.API.Startup;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.ExternalProviders;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using IAuthenticationService = MMCA.Common.Application.Auth.IAuthenticationService;

namespace MMCA.Common.API.Controllers;

/// <summary>
/// OAuth2 authentication flow for external providers (Google, GitHub, Apple, and any configured
/// generic OIDC provider).
/// <para>
/// Flow: challenge endpoint → provider login page → middleware handles callback at
/// <c>/auth/callback/{provider}</c> (code exchange + state validation + cookie sign-in) →
/// redirects to <see cref="CompleteAsync"/> which reads the cookie, issues a local JWT pair via
/// <see cref="IAuthenticationService.ExternalLoginAsync"/>, stashes it under a single-use code, and
/// redirects to the UI with only that code. The UI then calls <see cref="ExchangeAsync"/> out-of-band
/// to swap the code for the tokens — so tokens are never carried in the redirect URL.
/// </para>
/// Pair with <see cref="ExternalAuthExtensions"/> (scheme registration) and an
/// <c>IAuthenticationService</c> that implements <c>ExternalLoginAsync</c>. The sealed app subclass
/// carries the class-level routing/versioning attributes (not reliably inherited):
/// <c>[ApiController][Route("auth/oauth")][ApiVersion("1.0")]</c>.
/// <para>
/// The subclass passes an <see cref="IDistributedLock"/> (<c>AddCaching</c> always registers one:
/// Redis-backed when an <c>IConnectionMultiplexer</c> is present). <see cref="ExchangeAsync"/> reads and
/// burns the single-use code inside that lock, so two replicas redeeming the same code at the same
/// instant cannot both mint the token pair.
/// </para>
/// </summary>
/// <param name="authenticationService">Issues the local token pair for an external sign-in.</param>
/// <param name="cacheService">Holds the single-use exchange codes.</param>
/// <param name="configuration">Supplies the <c>OAuth</c> settings (UI base URL, allowed return schemes).</param>
/// <param name="distributedLock">The lock that makes the code exchange atomic across replicas.</param>
public abstract class OAuthControllerBase(
    IAuthenticationService authenticationService,
    ICacheService cacheService,
    IConfiguration configuration,
    IDistributedLock distributedLock) : ControllerBase
{
    /// <summary>
    /// The configuration key that holds the UI base URL the OAuth completion redirects to (the
    /// AppHost sets it through <c>WithUiLinks</c> as <c>OAuth__UIBaseUrl</c>).
    /// </summary>
    public const string UIBaseUrlConfigKey = "OAuth:UIBaseUrl";

    private const string ExternalLoginScheme = ExternalAuthExtensions.ExternalLoginScheme;

    // Single-use OAuth completion codes: the redirect carries only this opaque code, while the
    // token pair waits server-side in the cache for the UI's out-of-band exchange call. Short TTL
    // because the round trip is a single redirect → page load → POST.
    private const string OAuthExchangeCodePrefix = "oauth-exchange:";

    // Authentication-properties key the client's opaque per-attempt state rides in. Not "state":
    // that name belongs to the OAuth handler's own protocol value.
    private const string ClientStateItemKey = "clientState";

    // Proof key for the code exchange (RFC 7636, S256 only): the challenge a client sends with the
    // challenge request rides through the provider round trip in this authentication-properties item,
    // and the token pair is then stashed under a key that only the matching code_verifier reproduces.
    private const string CodeChallengeItemKey = "codeChallenge";
    private const string CodeChallengeQueryKey = "code_challenge";
    private const string CodeChallengeMethodQueryKey = "code_challenge_method";
    private const string CodeChallengeMethodS256 = "S256";
    private const string ProofKeyExchangeCodePrefix = "oauth-exchange-pkce:";
    private const string InvalidCodeChallengeErrorCode = "invalid_code_challenge";

    // Stands in for a challenge that was sent but is not a well-formed S256 challenge. It can never
    // equal a computed challenge, so such a flow fails closed instead of losing its binding.
    private const string InvalidCodeChallengeMarker = "!";

    // A base64url SHA-256 digest without padding, the only challenge shape S256 produces.
    private const int CodeChallengeLength = 43;

    // RFC 7636 section 4.1 verifier length bounds.
    private const int MinCodeVerifierLength = 43;
    private const int MaxCodeVerifierLength = 128;

    // The GitHub handler maps ClaimTypes.Name to the login handle and the profile display name here.
    private const string GitHubDisplayNameClaimType = "urn:github:name";

    // Stand-ins for a name the provider did not supply. Never empty: user invariants reject an
    // empty first or last name, so an empty value fails the first external sign-up outright.
    private const string PlaceholderFirstName = "User";
    private const string PlaceholderLastName = "User";

    private static readonly TimeSpan OAuthExchangeCodeLifetime = TimeSpan.FromMinutes(2);

    // Lease and wait for the exchange-code redeem lock, matching PasswordResetTokenService: the
    // critical section is one cache read and one remove, so ten seconds is far past its length, and a
    // caller that cannot get the lock within five is answered as an invalid code.
    private static readonly TimeSpan RedeemLockTimeToLive = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RedeemLockWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Initiates the Google OAuth2 login flow by redirecting to Google's consent screen.
    /// </summary>
    /// <param name="returnUrl">The URL to redirect to after successful authentication.</param>
    /// <param name="state">Opaque per-attempt value the client round-trips to bind the completion to the flow it started.</param>
    [HttpGet("google")]
    [AllowAnonymous]
    public ChallengeResult GoogleLogin([FromQuery] Uri? returnUrl = null, [FromQuery] string? state = null) =>
        ChallengeProvider(GoogleDefaults.AuthenticationScheme, returnUrl, state);

    /// <summary>
    /// Initiates the GitHub OAuth login flow by redirecting to GitHub's authorization page.
    /// </summary>
    /// <param name="returnUrl">The URL to redirect to after successful authentication.</param>
    /// <param name="state">Opaque per-attempt value the client round-trips to bind the completion to the flow it started.</param>
    [HttpGet("github")]
    [AllowAnonymous]
    public ChallengeResult GitHubLogin([FromQuery] Uri? returnUrl = null, [FromQuery] string? state = null) =>
        ChallengeProvider(GitHubAuthenticationDefaults.AuthenticationScheme, returnUrl, state);

    /// <summary>
    /// Initiates the Sign in with Apple flow by redirecting to Apple's authorization page.
    /// Apple returns the callback as a cross-site form POST (response_mode=form_post is forced
    /// by the name/email scopes), which the middleware handles at <c>/auth/callback/apple</c>
    /// like any other provider callback.
    /// </summary>
    /// <param name="returnUrl">The URL to redirect to after successful authentication.</param>
    /// <param name="state">Opaque per-attempt value the client round-trips to bind the completion to the flow it started.</param>
    [HttpGet("apple")]
    [AllowAnonymous]
    public ChallengeResult AppleLogin([FromQuery] Uri? returnUrl = null, [FromQuery] string? state = null) =>
        ChallengeProvider(AppleAuthenticationDefaults.AuthenticationScheme, returnUrl, state);

    /// <summary>
    /// Initiates the sign-in flow of a configured generic OIDC provider (<c>OAuth:Oidc:&lt;Name&gt;</c>,
    /// registered by <see cref="ExternalAuthExtensions.AddExternalAuthProviders"/>), matched by name
    /// ignoring case. The literal google, github, apple, complete, exchange and discover routes take precedence over this one, and
    /// those names are reserved, so an OIDC provider can never shadow them. MAUI heads reach it through
    /// the same <c>auth/oauth/{provider}</c> URL the external auth broker already builds.
    /// </summary>
    /// <param name="provider">The provider name from the route.</param>
    /// <param name="returnUrl">The URL to redirect to after successful authentication.</param>
    /// <param name="state">Opaque per-attempt value the client round-trips to bind the completion to the flow it started.</param>
    /// <returns>The challenge, or 404 when no OIDC provider has that name.</returns>
    [HttpGet("{provider}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult OidcLogin(string provider, [FromQuery] Uri? returnUrl = null, [FromQuery] string? state = null)
    {
        var oidcProvider = OidcProviders?.Find(provider);
        return oidcProvider is null ? NotFound() : ChallengeProvider(oidcProvider.Name, returnUrl, state);
    }

    /// <summary>
    /// Home-realm discovery: maps the domain of <paramref name="email"/> to the OIDC provider whose
    /// <c>Domains</c> list claims it, so the sign-in page can offer one "Sign in with your
    /// organization" step instead of a button per identity provider. Anonymous because the caller is
    /// signing in, and throttled per client IP by the same policy as the other anonymous auth
    /// endpoints. The answer reveals only which configured provider owns a domain, never whether an
    /// account exists.
    /// </summary>
    /// <param name="email">The address the user typed.</param>
    /// <returns>The provider name and display name, or 404 when no provider claims the domain.</returns>
    [HttpGet("discover")]
    [AllowAnonymous]
    [EnableRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyAuthIp)]
    [ProducesResponseType<OidcDiscoveryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<OidcDiscoveryResponse> DiscoverOidcProvider([FromQuery] string? email)
    {
        var oidcProvider = OidcProviders?.FindByEmail(email);
        return oidcProvider is null
            ? NotFound()
            : Ok(new OidcDiscoveryResponse(oidcProvider.Name, oidcProvider.DisplayName));
    }

    // Registered by AddExternalAuthProviders only when at least one OIDC provider is configured.
    private OidcProviderRegistry? OidcProviders => HttpContext.RequestServices?.GetService<OidcProviderRegistry>();

    /// <summary>
    /// Completes the OAuth flow after the middleware has processed the provider callback.
    /// Reads external claims from the <c>ExternalLogin</c> cookie, finds or creates a local
    /// user account, issues a JWT token pair, and redirects to the UI.
    /// <para>
    /// Native heads (ADR-043): when the stashed <c>returnUrl</c> uses a custom scheme listed in
    /// <c>OAuth:AllowedReturnUrlSchemes</c> (e.g. <c>myapp://oauth-complete</c>), the redirect
    /// targets that URL instead of <c>OAuth:UIBaseUrl</c>, so the system-browser
    /// <c>WebAuthenticator</c> window captures the single-use code and closes. Both redirects carry
    /// the single-use <c>code</c> and, when the challenge stashed one, the client's opaque
    /// <c>state</c> value echoed back, so the client can bind the completion to the attempt it
    /// started. With an empty allowlist (the default) every completion redirects to <c>OAuth:UIBaseUrl</c>.
    /// A native completion needs an S256 <c>code_challenge</c> on its challenge (RFC 8252 section 8.1).
    /// </para>
    /// </summary>
    [HttpGet("complete")]
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> CompleteAsync()
    {
        var uiBaseUrl = configuration[UIBaseUrlConfigKey]?.TrimEnd('/') ?? string.Empty;
        var authenticateResult = await HttpContext.AuthenticateAsync(ExternalLoginScheme).ConfigureAwait(false);

        if (!authenticateResult.Succeeded || authenticateResult.Principal is null)
        {
            // No authentication properties survive this failure, so the stashed returnUrl is
            // unavailable — the web login page is the only possible destination.
            return Redirect(OAuthReturnUrls.ErrorRedirectUrl(uiBaseUrl, mobileReturnUrl: null, OAuthReturnUrls.FailedErrorCode));
        }

        // Safe lookup (GetString is TryGetValue under the hood): the challenge normally stashes
        // returnUrl, but a ticket minted without it (custom challenge, provider round-trip edge)
        // must fall back to "/" instead of throwing KeyNotFoundException on the Items indexer.
        var (returnUrl, clientState) = ReadChallengeState(authenticateResult.Properties);
        var mobileReturnUrl = OAuthReturnUrls.GetAllowedMobileReturnUrl(configuration, returnUrl);
        var codeChallenge = authenticateResult.Properties?.GetString(CodeChallengeItemKey);

        if (OAuthReturnUrls.ChallengeRefusal(mobileReturnUrl, codeChallenge, InvalidCodeChallengeMarker, InvalidCodeChallengeErrorCode) is { } refusal)
        {
            // An unverifiable challenge, or a native completion without one: no token pair is minted.
            return Redirect(OAuthReturnUrls.ErrorRedirectUrl(uiBaseUrl, mobileReturnUrl, refusal));
        }

        var (providerName, providerKey, email, firstName, lastName, emailVerified) = ExtractClaims(authenticateResult.Principal);

        if (string.IsNullOrEmpty(providerKey) || string.IsNullOrEmpty(email))
        {
            return Redirect(OAuthReturnUrls.ErrorRedirectUrl(uiBaseUrl, mobileReturnUrl, "missing_claims"));
        }

        var result = await authenticationService.ExternalLoginAsync(
            providerName, providerKey, email, firstName, lastName, emailVerified, twoFactorCode: null, ipAddress: null, userAgent: null).ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Redirect(OAuthReturnUrls.ErrorRedirectUrl(uiBaseUrl, mobileReturnUrl, GetErrorCode(result.Errors)));
        }

        var response = result.Value;

        // Clear the temporary external login cookie
        await HttpContext.SignOutAsync(ExternalLoginScheme).ConfigureAwait(false);

        // Mint a single-use code and stash the token pair server-side; the redirect carries only
        // the opaque code, so access/refresh tokens never land in the address bar, browser history,
        // the Referer header, or upstream access logs. The UI exchanges the code via POST below. When
        // the challenge request carried a code_challenge, the pair is stashed under a key bound to it,
        // so the code alone (a custom-scheme redirect another app captured) redeems nothing.
        var exchangeCode = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await cacheService.SetAsync(
            ExchangeCacheKey(exchangeCode, codeChallenge), response, OAuthExchangeCodeLifetime, HttpContext.RequestAborted).ConfigureAwait(false);

        return Redirect(BuildSuccessRedirectUrl(uiBaseUrl, mobileReturnUrl, exchangeCode, returnUrl, clientState));
    }

    // Safe lookups (GetString is TryGetValue under the hood): the challenge normally stashes both,
    // but a ticket minted without them (custom challenge, provider round-trip edge) must fall back
    // instead of throwing on the Items indexer.
    private static (string ReturnUrl, string? ClientState) ReadChallengeState(AuthenticationProperties? properties) =>
        (properties?.GetString(OAuthReturnUrls.ReturnUrlItemKey) ?? "/", properties?.GetString(ClientStateItemKey));

    private static string BuildSuccessRedirectUrl(
        string uiBaseUrl,
        Uri? mobileReturnUrl,
        string exchangeCode,
        string returnUrl,
        string? clientState)
    {
        var stateSuffix = string.IsNullOrEmpty(clientState)
            ? string.Empty
            : $"&state={Uri.EscapeDataString(clientState)}";

        return mobileReturnUrl is null
            ? $"{uiBaseUrl}/auth/oauth-complete?code={exchangeCode}&returnUrl={Uri.EscapeDataString(returnUrl)}{stateSuffix}"
            : OAuthReturnUrls.AppendQuery(mobileReturnUrl, $"code={exchangeCode}{stateSuffix}");
    }

    /// <summary>
    /// Exchanges a single-use OAuth completion code for the access/refresh token pair. Called by the
    /// UI's <c>/auth/oauth-complete</c> page out-of-band so tokens are never exposed in the redirect URL.
    /// The code is burned on first use; a missing, already-used, or expired code yields HTTP 400.
    /// <para>
    /// The read and the burn run inside the distributed lock <c>lock:</c> plus the code's cache key
    /// (<c>lock:oauth-exchange:{code}</c> for an unbound flow), so a code is redeemed once across every replica; a redeem
    /// that cannot take the lock within five seconds also yields the HTTP 400 invalid-code answer.
    /// </para>
    /// <para>
    /// Proof key (RFC 7636, S256): a flow whose challenge request carried a <c>code_challenge</c>
    /// redeems only with the matching <see cref="OAuthCodeExchangeRequest.CodeVerifier"/>; a missing
    /// or wrong verifier is answered as an invalid code and leaves the code redeemable by its owner
    /// until it expires. A flow started without a challenge (the web sign-in) redeems with the code
    /// alone, and a verifier sent for it is refused the same way.
    /// </para>
    /// <para>
    /// Throttled per client IP by the <c>auth-ip</c> policy, like login: each request reads the shared
    /// store and takes a lock keyed by the caller-chosen code, so junk codes are an amplification path.
    /// The UI host calls it on the same path as login, so it shares login's UI-host-IP bucket trade-off.
    /// </para>
    /// </summary>
    /// <param name="request">The exchange request carrying the single-use code.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("exchange")]
    [NonIdempotent("The exchange burns a single-use code and hands back a token pair. Replaying the stored response would defeat the burn, letting a leaked code mint the same tokens again for the whole retention window.")]
    [AllowAnonymous]
    [EnableRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyAuthIp)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> ExchangeAsync(
        [FromBody] OAuthCodeExchangeRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return InvalidCode();
        }

        string? codeChallenge = null;
        if (!string.IsNullOrEmpty(request.CodeVerifier))
        {
            if (!IsWellFormedCodeVerifier(request.CodeVerifier))
            {
                return InvalidCode();
            }

            codeChallenge = ComputeCodeChallenge(request.CodeVerifier);
        }

        var cacheKey = ExchangeCacheKey(request.Code, codeChallenge);

        // The read and the burn are one critical section: without it, two replicas that both read
        // before either removes would both hand out the token pair. A contended redeem is answered
        // as an invalid code, never as a second success.
        var handle = await distributedLock
            .TryAcquireAsync($"lock:{cacheKey}", RedeemLockTimeToLive, RedeemLockWait, cancellationToken)
            .ConfigureAwait(false);
        if (handle is null)
        {
            return InvalidCode();
        }

        await using (handle.ConfigureAwait(false))
        {
            return await RedeemExchangeCodeAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IActionResult> RedeemExchangeCodeAsync(string cacheKey, CancellationToken cancellationToken)
    {
        // AuthenticationResponse is a struct, so a cache miss yields default(AuthenticationResponse)
        // (null AccessToken) rather than null — detect the miss via the token, matching AuthUIService.
        // Read from the shared store: a code already burned on another replica must be a miss here,
        // not a stale local copy that would mint a second token pair.
        var response = await cacheService.GetFromSharedStoreAsync<AuthenticationResponse>(cacheKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(response.AccessToken))
        {
            return InvalidCode();
        }

        // Single-use: burn the code so a leaked or replayed code can't mint a second token pair.
        await cacheService.RemoveAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// The cache key the token pair of <paramref name="exchangeCode"/> waits under. A bound flow uses
    /// its own prefix and puts the challenge (fixed length, no separator characters) before the code,
    /// so no caller-chosen code can spell the key of a bound flow without its verifier.
    /// </summary>
    private static string ExchangeCacheKey(string exchangeCode, string? codeChallenge) =>
        string.IsNullOrEmpty(codeChallenge)
            ? OAuthExchangeCodePrefix + exchangeCode
            : ProofKeyExchangeCodePrefix + codeChallenge + ":" + exchangeCode;

    /// <summary>The base64url SHA-256 of the ASCII verifier, without padding (RFC 7636 S256).</summary>
    private static string ComputeCodeChallenge(string codeVerifier) =>
        Base64Url.EncodeToString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(codeVerifier)));

    private static bool IsWellFormedCodeVerifier(string codeVerifier) =>
        codeVerifier.Length is >= MinCodeVerifierLength and <= MaxCodeVerifierLength
        && codeVerifier.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~');

    private static bool IsWellFormedCodeChallenge(string codeChallenge) =>
        codeChallenge.Length == CodeChallengeLength
        && codeChallenge.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private BadRequestObjectResult InvalidCode() =>
        BadRequest(new ProblemDetails
        {
            Status = 400,
            Title = "Invalid sign-in code",
            Detail = "The sign-in code is invalid or has expired.",
        });

    private static (string ProviderName, string? ProviderKey, string? Email, string FirstName, string LastName, bool EmailVerified)
        ExtractClaims(ClaimsPrincipal claims)
    {
        var providerName = claims.Identity?.AuthenticationType ?? "Unknown";
        var providerKey = claims.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var email = claims.FindFirst(ClaimTypes.Email)?.Value;
        var (firstName, lastName) = ExtractName(claims);

        // Fail closed: an absent or unparseable assertion reads as unverified.
        var emailVerified = bool.TryParse(claims.FindFirst(OidcClaimNormalizer.EmailVerifiedClaimType)?.Value, out var verified)
            && verified;
        return (providerName, providerKey, email, firstName, lastName, emailVerified);
    }

    private static (string FirstName, string LastName) ExtractName(ClaimsPrincipal claims)
    {
        var givenName = claims.FindFirst(ClaimTypes.GivenName)?.Value;
        var surname = claims.FindFirst(ClaimTypes.Surname)?.Value;

        if (!string.IsNullOrWhiteSpace(givenName) && !string.IsNullOrWhiteSpace(surname))
        {
            return (givenName, surname);
        }

        // GitHub maps ClaimTypes.Name to the LOGIN handle and puts the profile display name in
        // "urn:github:name", so the display-name claim wins whenever the provider issues one.
        var fullName = claims.FindFirst(GitHubDisplayNameClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            fullName = claims.FindFirst(ClaimTypes.Name)?.Value;
        }

        var (fallbackFirst, fallbackLast) = SplitFullName(fullName);
        var firstName = string.IsNullOrWhiteSpace(givenName) ? fallbackFirst : givenName;
        var lastName = string.IsNullOrWhiteSpace(surname) ? fallbackLast : surname;
        return (firstName, lastName);
    }

    /// <summary>
    /// Splits a display name at its first space. A missing or single-token name yields the
    /// placeholders, never an empty last name: user invariants reject an empty last name, which
    /// would bounce every such first sign-up back to the login page.
    /// </summary>
    private static (string First, string Last) SplitFullName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return (PlaceholderFirstName, PlaceholderLastName);
        }

        var trimmed = fullName.Trim();
        var spaceIndex = trimmed.IndexOf(' ', StringComparison.Ordinal);
        if (spaceIndex <= 0)
        {
            return (PlaceholderFirstName, PlaceholderLastName);
        }

        var last = trimmed[(spaceIndex + 1)..].Trim();
        return (trimmed[..spaceIndex], last.Length == 0 ? PlaceholderLastName : last);
    }

    private static string GetErrorCode(IReadOnlyList<Error> errors) =>
        errors.Count > 0 ? errors[0].Code : "unknown";

    private RegisteredSchemeChallengeResult ChallengeProvider(string scheme, Uri? returnUrl, string? clientState)
    {
        var properties = new AuthenticationProperties
        {
            RedirectUri = "/auth/oauth/complete",
            Items =
            {
                [OAuthReturnUrls.ReturnUrlItemKey] = returnUrl?.ToString() ?? "/",

                // SECURITY: carried through the provider round trip and handed back on the
                // completion redirect so the client can prove the code belongs to the flow IT
                // started. The value is opaque here: the server never interprets or trusts it.
                [ClientStateItemKey] = clientState,

                // SECURITY: the proof-key challenge, when the client sent one; the exchange then
                // requires the matching verifier (see ExchangeAsync).
                [CodeChallengeItemKey] = ReadCodeChallenge(),
            }
        };
        return new RegisteredSchemeChallengeResult(scheme, properties);
    }

    /// <summary>
    /// The <c>code_challenge</c> of the challenge request, read from the query so every challenge
    /// route takes it the same way. <see langword="null"/> when none was sent; the invalid marker when
    /// one was sent that is not a well-formed S256 challenge (the method must be <c>S256</c>).
    /// </summary>
    private string? ReadCodeChallenge()
    {
        var query = HttpContext?.Request.Query;
        if (query is null)
        {
            return null;
        }

        string? challenge = query[CodeChallengeQueryKey];
        if (string.IsNullOrEmpty(challenge))
        {
            return null;
        }

        string? method = query[CodeChallengeMethodQueryKey];
        return string.Equals(method, CodeChallengeMethodS256, StringComparison.Ordinal) && IsWellFormedCodeChallenge(challenge)
            ? challenge
            : InvalidCodeChallengeMarker;
    }
}
