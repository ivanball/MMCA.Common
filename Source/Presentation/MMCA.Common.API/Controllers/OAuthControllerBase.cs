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
using MMCA.Common.API.Middleware;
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
/// <para>
/// An account with a second factor refuses that sign-in until it gets a code. Then the identity the
/// provider vouched for waits under the single-use code instead of a token pair, the redirect is the
/// same, and the exchange answers <c>Authentication.TwoFactorRequired</c> until the UI sends
/// <see cref="OAuthCodeExchangeRequest.TwoFactorCode"/> with it.
/// </para>
/// Pair with <see cref="ExternalAuthExtensions"/> (scheme registration) and an
/// <c>IAuthenticationService</c> that implements <c>ExternalLoginAsync</c>. The sealed app subclass
/// carries the class-level routing/versioning attributes (not reliably inherited):
/// <c>[ApiController][Route("auth/oauth")][ApiVersion("1.0")]</c>.
/// <para>
/// The subclass passes an <see cref="IDistributedLock"/> (<c>AddCaching</c> always registers one:
/// Redis-backed when an <c>IConnectionMultiplexer</c> is present). <see cref="ExchangeAsync"/> reads and
/// burns the single-use code inside that lock, and counts wrong second-factor codes there, so two
/// replicas redeeming the same code at the same instant cannot both mint the token pair.
/// </para>
/// </summary>
/// <param name="authenticationService">Issues the local token pair for an external sign-in.</param>
/// <param name="cacheService">Holds the token pairs and the waiting sign-ins of the single-use exchange codes.</param>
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

    // A flow started with a proof key (OAuthProofKey) is stashed under a key that only the matching
    // code_verifier reproduces.
    private const string ProofKeyExchangeCodePrefix = "oauth-exchange-pkce:";

    private static readonly TimeSpan OAuthExchangeCodeLifetime = TimeSpan.FromMinutes(2);

    // Lease and wait for the exchange-code redeem lock. The critical section can hold a whole sign-in
    // (the second-factor check and the new session), so the lease must outlive a slow one; a caller that
    // cannot get the lock within five seconds is answered as an invalid code.
    private static readonly TimeSpan RedeemLockTimeToLive = TimeSpan.FromSeconds(30);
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

    private WaitingExternalSignIns WaitingSignIns =>
        new(cacheService, HttpContext.RequestServices?.GetService<TimeProvider>() ?? TimeProvider.System);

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
    /// <para>
    /// A refusal that is exactly <c>Authentication.TwoFactorRequired</c> redirects like a success: the
    /// identity waits on the server for five minutes under the single-use code, and nothing in the
    /// address says so. Every other refusal redirects with its error code.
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
        var codeChallenge = authenticateResult.Properties?.GetString(OAuthProofKey.ChallengeItemKey);

        if (OAuthReturnUrls.ChallengeRefusal(mobileReturnUrl, codeChallenge, OAuthProofKey.InvalidChallengeMarker, OAuthProofKey.InvalidChallengeErrorCode) is { } refusal)
        {
            // An unverifiable challenge, or a native completion without one: no token pair is minted.
            return Redirect(OAuthReturnUrls.ErrorRedirectUrl(uiBaseUrl, mobileReturnUrl, refusal));
        }

        if (ExternalIdentity.FromClaims(authenticateResult.Principal) is not { } identity)
        {
            return Redirect(OAuthReturnUrls.ErrorRedirectUrl(uiBaseUrl, mobileReturnUrl, "missing_claims"));
        }

        var result = await SignInAsync(identity, twoFactorCode: null, CancellationToken.None).ConfigureAwait(false);

        if (result.IsFailure && !WaitingExternalSignIns.IsCodeRequired(result.Errors))
        {
            return Redirect(OAuthReturnUrls.ErrorRedirectUrl(uiBaseUrl, mobileReturnUrl, GetErrorCode(result.Errors)));
        }

        // Clear the temporary external login cookie
        await HttpContext.SignOutAsync(ExternalLoginScheme).ConfigureAwait(false);

        var exchangeCode = await StashUnderSingleUseCodeAsync(result, identity, codeChallenge).ConfigureAwait(false);

        return Redirect(BuildSuccessRedirectUrl(uiBaseUrl, mobileReturnUrl, exchangeCode, returnUrl, clientState));
    }

    /// <summary>
    /// Mints a single-use code and stashes the token pair (or, for an account that asked for its second
    /// factor, the identity) under it on the server. The redirect carries only the opaque code, so
    /// tokens never land in the address bar, browser history, the Referer header, or upstream access
    /// logs; the UI exchanges the code via POST below. When the challenge request carried a
    /// <c>code_challenge</c>, the entry is stashed under a key bound to it, so the code alone (a
    /// custom-scheme redirect another app captured) redeems nothing.
    /// </summary>
    private async Task<string> StashUnderSingleUseCodeAsync(
        Result<AuthenticationResponse> result,
        ExternalIdentity identity,
        string? codeChallenge)
    {
        var exchangeCode = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var exchangeKey = ExchangeCacheKey(exchangeCode, codeChallenge);
        await (result.IsSuccess
            ? cacheService.SetAsync(exchangeKey, result.Value, OAuthExchangeCodeLifetime, HttpContext.RequestAborted)
            : WaitingSignIns.StartAsync(exchangeKey, identity, HttpContext.RequestAborted)).ConfigureAwait(false);

        return exchangeCode;
    }

    // The address and the user agent are the ones of the call being answered, read as password sign-in
    // reads them (AuthControllerBase): the lockout and the wrong-code count apply to that network.
    private Task<Result<AuthenticationResponse>> SignInAsync(ExternalIdentity identity, string? twoFactorCode, CancellationToken cancellationToken) =>
        authenticationService.ExternalLoginAsync(
            identity.Provider,
            identity.ProviderKey,
            identity.Email,
            identity.FirstName,
            identity.LastName,
            identity.EmailVerified,
            twoFactorCode,
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            Request.Headers.UserAgent.ToString(),
            cancellationToken);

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
    /// Second factor: when the account asked for a code at the completion, the exchange answers 401
    /// <c>Authentication.TwoFactorRequired</c> until <see cref="OAuthCodeExchangeRequest.TwoFactorCode"/>
    /// is sent. A wrong code and a locked account answer what a password sign-in answers. The sign-in
    /// waits five minutes and takes five wrong codes; a lockout or a server fault uses up no try. Any
    /// other refusal ends it, and an ended one is an invalid code. The right code burns it.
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

        // Before anything is read: the key of a bound flow is made from the proven challenge, so without
        // its verifier neither a token pair nor a waiting sign-in is found.
        if (!OAuthProofKey.TryComputeChallenge(request.CodeVerifier, out var codeChallenge))
        {
            return InvalidCode();
        }

        var cacheKey = ExchangeCacheKey(request.Code, codeChallenge);

        // The read, the second-factor try with its count, and the burn are one critical section: without
        // it, two replicas that both read before either removes would both hand out a token pair. A
        // contended redeem is answered as an invalid code, never as a second success.
        var handle = await distributedLock
            .TryAcquireAsync($"lock:{cacheKey}", RedeemLockTimeToLive, RedeemLockWait, cancellationToken)
            .ConfigureAwait(false);
        if (handle is null)
        {
            return InvalidCode();
        }

        await using (handle.ConfigureAwait(false))
        {
            return await RedeemExchangeCodeAsync(cacheKey, request.TwoFactorCode, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IActionResult> RedeemExchangeCodeAsync(string cacheKey, string? twoFactorCode, CancellationToken cancellationToken)
    {
        // AuthenticationResponse is a struct, so a cache miss yields default(AuthenticationResponse)
        // (null AccessToken) rather than null — detect the miss via the token, matching AuthUIService.
        // Read from the shared store: a code already burned on another replica must be a miss here,
        // not a stale local copy that would mint a second token pair.
        var response = await cacheService.GetFromSharedStoreAsync<AuthenticationResponse>(cacheKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(response.AccessToken))
        {
            return await RedeemWaitingSignInAsync(cacheKey, twoFactorCode, cancellationToken).ConfigureAwait(false);
        }

        // Single-use: burn the code so a leaked or replayed code can't mint a second token pair.
        await cacheService.RemoveAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    private async Task<IActionResult> RedeemWaitingSignInAsync(string cacheKey, string? twoFactorCode, CancellationToken cancellationToken)
    {
        var result = await WaitingSignIns
            .RedeemAsync(cacheKey, twoFactorCode, (identity, code) => SignInAsync(identity, code, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
        {
            return InvalidCode();
        }

        return result.IsSuccess ? Ok(result.Value) : ErrorHttpMapping.BuildFailure(HttpContext, result.Errors);
    }

    /// <summary>
    /// The cache key the token pair (or the waiting sign-in) of <paramref name="exchangeCode"/> is kept under. A bound flow uses
    /// its own prefix and puts the challenge (fixed length, no separator characters) before the code,
    /// so no caller-chosen code can spell the key of a bound flow without its verifier.
    /// </summary>
    private static string ExchangeCacheKey(string exchangeCode, string? codeChallenge) =>
        string.IsNullOrEmpty(codeChallenge)
            ? OAuthExchangeCodePrefix + exchangeCode
            : ProofKeyExchangeCodePrefix + codeChallenge + ":" + exchangeCode;

    private BadRequestObjectResult InvalidCode() =>
        BadRequest(new ProblemDetails
        {
            Status = 400,
            Title = "Invalid sign-in code",
            Detail = "The sign-in code is invalid or has expired.",
        });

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
                [OAuthProofKey.ChallengeItemKey] = OAuthProofKey.ReadChallenge(HttpContext?.Request.Query),
            }
        };
        return new RegisteredSchemeChallengeResult(scheme, properties);
    }
}
