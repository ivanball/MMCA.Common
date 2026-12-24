using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Auth.Tokens.Renewal;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// Blazor Server token storage (cookie-only, no localStorage). During SSR prerender (a live
/// <see cref="HttpContext"/>) the access token is read from the HttpOnly cookie — refreshed in place by
/// <c>UseCookieSessionRefresh</c> on navigations. On the interactive circuit (whose <see cref="HttpContext"/>
/// is only the stale request that opened the hub connection; see below) the access token is held <b>in memory only</b> and hydrated/refreshed on demand from the HttpOnly cookies
/// via the registered <see cref="ITokenRefresher"/> (the same-origin <c>/auth/session/token</c> endpoint, or the
/// protected <c>/auth/session/handoff</c> when the same-origin API proxy is enabled); the refresh
/// token is never readable by JS. Hoisted from the app Blazor Web hosts (it carries no app-specific
/// state); its WASM sibling is <see cref="WasmTokenStorageService"/> in MMCA.Common.UI. Register via
/// <c>AddCommonServerTokenStorage()</c>.
/// <para>
/// On the circuit, a visitor with no session is answered from memory for
/// <see cref="AnonymousGrace"/> after a hydrate comes back with a DEFINITIVE "no session" (see
/// <see cref="ISessionAwareTokenRefresher"/>), instead of one token round trip per API call; a
/// session created in another tab is seen within that window, and <see cref="SetTokensAsync"/> ends
/// it at once. A transient failure is never remembered: the next read hydrates again. When that
/// definitive answer comes for a session the circuit HELD (stored here, or carried by the connection
/// request's cookie the circuit started with), <see cref="SessionEnded"/> fires so the auth state
/// signs the circuit out (A-34). When a renewed token carries other claims about the user than the
/// circuit shows, <see cref="UserClaimsChanged"/> fires so the auth state follows.
/// </para>
/// <para>
/// On the circuit <see cref="IHttpContextAccessor.HttpContext"/> is NOT null: it is the request that
/// opened the Blazor hub connection, sent before any sign-in on that circuit and never updated, so its
/// cookie is stale by construction. Two signals keep that cookie from answering for the circuit. Once
/// this scoped instance has set, cleared or hydrated a token it is a circuit instance (the cookie sync
/// and the refresher both need JS interop, which a prerender does not have, and the prerender and the
/// circuit never share a DI scope), and from then on memory is the source of truth. Before that, a hub
/// connection request (SignalR <see cref="HubMetadata"/> on its endpoint, or a WebSocket request) may
/// still answer from its cookie while that token is fresh (or absent, as for an anonymous visitor),
/// which is how a circuit starts, but an expired one is re-acquired through the refresher instead of
/// being returned. A real page request
/// (the SSR prerender) carries neither signal and reads the cookie exactly as before.
/// </para>
/// <para>
/// Hosts reach it through the scoped <see cref="ITokenStorageService"/>, which forwards a call made in
/// another DI scope (the <c>IHttpClientFactory</c> handler scope) to the calling circuit's own
/// instance, so one instance never answers for several circuits.
/// </para>
/// </summary>
/// <param name="httpContextAccessor">Tells the SSR prerender apart from the interactive circuit.</param>
/// <param name="cookieTokenReader">Reads the HttpOnly cookies during SSR.</param>
/// <param name="sessionCookieSync">Seeds and clears the HttpOnly session cookies.</param>
/// <param name="tokenRefresher">Acquires an access token from the session cookies on the circuit.</param>
/// <param name="timeProvider">The clock for token freshness and the anonymous grace; <see cref="TimeProvider.System"/> when null.</param>
public sealed class ServerTokenStorageService(
    IHttpContextAccessor httpContextAccessor,
    CookieTokenReader cookieTokenReader,
    ISessionCookieSync sessionCookieSync,
    ITokenRefresher tokenRefresher,
    TimeProvider? timeProvider) : ISessionAwareTokenStorage
{
    /// <summary>How long a "no session" answer is remembered on the circuit before the next hydrate.</summary>
    private static readonly TimeSpan AnonymousGrace = TimeSpan.FromSeconds(15);

    private readonly Lock _hydrateSync = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private string? _accessToken;
    private Task<string?>? _hydrateInFlight;
    private DateTimeOffset _anonymousUntil;

    /// <summary>
    /// Bumped by every <see cref="SetTokensAsync"/>, and by <see cref="ClearTokensAsync"/> both before
    /// and after its cookie clear. A hydrate that sees it move while its acquisition was in flight
    /// discards its stale answer (M234).
    /// </summary>
    private int _tokenVersion;

    /// <summary>
    /// Set once this instance has stored, cleared or hydrated a token, which only happens on the
    /// circuit: from then on the in-memory token wins over the connection request's stale cookie.
    /// </summary>
    private volatile bool _memoryIsAuthoritative;

    /// <summary>
    /// Whether the circuit holds a session: set by a login, by a hydrate that acquired a token, and by
    /// a connection request whose cookie carried one; cleared by a logout and when the session is
    /// found ended. A transient failure leaves it alone.
    /// </summary>
    private volatile bool _sessionHeld;

    /// <summary>
    /// The token whose claims the auth state shows: the connection cookie's or the one signed in
    /// with, then each one acquired. It outlives <c>_accessToken</c>, which a transient failure
    /// and a refused token clear, so the next renewed token is still compared with what is shown.
    /// </summary>
    private string? _shownToken;

    /// <inheritdoc />
    public event EventHandler? SessionEnded;

    /// <inheritdoc />
    public event EventHandler<UserClaimsChangedEventArgs>? UserClaimsChanged;

    public async Task<string?> GetAccessTokenAsync()
    {
        if (TryAnswerFromCookie(out var cookieToken))
        {
            return cookieToken;
        }

        // Interactive circuit: in-memory token, re-acquired from the cookie via JS when missing/near-expiry.
        if (JwtTokenInfo.IsFresh(_accessToken, JwtTokenInfo.DefaultExpirySkew, _timeProvider))
        {
            return _accessToken;
        }

        if (_accessToken is null && _timeProvider.GetUtcNow() < _anonymousUntil)
        {
            return null;
        }

        // Single-flight: concurrent callers (delegating handler, auth-state, SignalR) share one
        // acquisition. The circuit is genuinely multi-threaded, so an unguarded "??=" lets two
        // callers each start a hydrate and the later one to finish overwrite the other's token.
        // HydrateAsync reaches its first await immediately, so nothing slow runs under the lock.
        Task<string?> inFlight;
        lock (_hydrateSync)
        {
            _hydrateInFlight ??= HydrateAsync();
            inFlight = _hydrateInFlight;
        }

        try
        {
            return await inFlight.ConfigureAwait(false);
        }
        finally
        {
            // Only clear our own task: an unguarded clear can drop a NEWER hydrate started after
            // this one completed, splitting the next set of callers again.
            lock (_hydrateSync)
            {
                if (ReferenceEquals(_hydrateInFlight, inFlight))
                {
                    _hydrateInFlight = null;
                }
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The token held is the in-memory one once memory is authoritative, otherwise the connection
    /// request's cookie token the circuit started with. On the circuit it is dropped and re-acquired
    /// through the same single-flight <see cref="GetAccessTokenAsync"/> uses, from then on with memory
    /// authoritative (so the stale cookie never answers again), and a definitive "no session" raises
    /// <see cref="SessionEnded"/>. During the SSR prerender there is no JS interop to refresh with, so a
    /// rejection there changes nothing; the circuit that follows re-checks the session.
    /// </remarks>
    public Task<string?> RenewRejectedAccessTokenAsync(string rejectedAccessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rejectedAccessToken);

        Task<string?> inFlight;
        lock (_hydrateSync)
        {
            var httpContext = httpContextAccessor.HttpContext;
            var answersFromCookie = httpContext is not null && !_memoryIsAuthoritative;
            var held = answersFromCookie ? cookieTokenReader.ReadAccessToken() : _accessToken;
            if (!string.Equals(held, rejectedAccessToken, StringComparison.Ordinal))
            {
                return Task.FromResult(held);
            }

            if (answersFromCookie && !IsHubConnection(httpContext!))
            {
                return Task.FromResult(held);
            }

            _accessToken = null;
            _shownToken = held;
            _anonymousUntil = default;
            _memoryIsAuthoritative = true;
            _sessionHeld = true;

            // Forced: the cookie still holds the refused token, so validate-or-refresh would return it
            // unchanged and a locked account would keep the circuit (Run 23 O-53). A plain hydrate
            // already in flight is joined; if it brings the same token back, the next refusal forces.
            _hydrateInFlight ??= HydrateAsync(forceRefresh: true);
            inFlight = _hydrateInFlight;
        }

        return AwaitHydrateAsync(inFlight);
    }

    public Task<string?> GetRefreshTokenAsync()
    {
        // The refresh token is never held client-side or in memory. It is read from the HttpOnly cookie of
        // the current HttpContext whenever one exists: the live request during SSR, and on the circuit the
        // hub-connection request, whose cookie is as stale as described in the class remarks.
        var refreshToken = httpContextAccessor.HttpContext is not null ? cookieTokenReader.ReadRefreshToken() : null;
        return Task.FromResult(refreshToken);
    }

    public async Task SetTokensAsync(string accessToken, string refreshToken)
    {
        // A login right after anonymous browsing must not wait out the grace.
        Interlocked.Increment(ref _tokenVersion);
        _anonymousUntil = default;
        _accessToken = accessToken;
        _shownToken = accessToken;
        _memoryIsAuthoritative = true;
        _sessionHeld = true;
        // Seed the HttpOnly cookies at login. With the same-origin API proxy the refresh token transits JS
        // for this same-origin POST, as protected handoff ciphertext. Without it nothing is posted. It is
        // never persisted in localStorage. A failed write is surfaced (after the in-memory token is
        // set) so AuthUIService reports Auth.TokenStorageUnavailable instead of a login that silently signs
        // out at the first access-token expiry, when no cookie exists to refresh from.
        if (!await sessionCookieSync.SyncAsync(accessToken, refreshToken))
        {
            throw new InvalidOperationException("The session cookie could not be written.");
        }
    }

    public async Task ClearTokensAsync()
    {
        Interlocked.Increment(ref _tokenVersion);
        _accessToken = null;
        // A logout must not be undone by the connection request's cookie, which still holds the token
        // the circuit started with: from here the next read re-acquires from the (cleared) session.
        _memoryIsAuthoritative = true;
        _sessionHeld = false;
        _shownToken = null;
        // Best-effort by contract (IAuthUIService.LogoutAsync never fails), so a false is ignored. A caller
        // that needs proof the session ended uses IAuthUIService.RevokeAllSessionsAsync, which reports the
        // server-side revoke.
        _ = await sessionCookieSync.ClearAsync();

        // Bump again once the cookies are gone (M234 review): a hydrate that STARTED during the clear
        // captured the first bump and read the session the clear was still removing. This discards its
        // answer if it is still in flight, and drops it if it already landed.
        Interlocked.Increment(ref _tokenVersion);
        _accessToken = null;
    }

    /// <summary>
    /// Awaits the hydrate in flight, then clears the slot when it still holds that hydrate: an unguarded
    /// clear can drop a NEWER hydrate started after this one completed, splitting the next set of
    /// callers again.
    /// </summary>
    private async Task<string?> AwaitHydrateAsync(Task<string?> inFlight)
    {
        try
        {
            return await inFlight.ConfigureAwait(false);
        }
        finally
        {
            lock (_hydrateSync)
            {
                if (ReferenceEquals(_hydrateInFlight, inFlight))
                {
                    _hydrateInFlight = null;
                }
            }
        }
    }

    /// <summary>
    /// One acquisition: a forced refresh when renewing a refused token and the refresher can force one,
    /// otherwise validate-or-refresh. Only a session-aware refresher can report unavailable.
    /// </summary>
    private async Task<(string? Acquired, bool Unavailable, bool DefinitiveNoSession)> AcquireAsync(bool forceRefresh)
    {
        if (tokenRefresher is not ISessionAwareTokenRefresher sessionAware)
        {
            return (await tokenRefresher.AcquireAccessTokenAsync().ConfigureAwait(false), false, false);
        }

        var acquisition = forceRefresh && tokenRefresher is IForcedRefreshTokenRefresher forced
            ? await forced.TryRefreshAccessTokenAsync().ConfigureAwait(false)
            : await sessionAware.TryAcquireAccessTokenAsync().ConfigureAwait(false);
        var acquired = acquisition.AccessToken;
        return (acquired, acquisition.IsUnavailable, acquired is null && !acquisition.IsUnavailable);
    }

    /// <summary>
    /// Raises <see cref="UserClaimsChanged"/> when <paramref name="acquired"/> says something else about
    /// the user than what is shown, and makes it the token shown. Remembered before the event, so a
    /// read from inside a handler never reports it twice.
    /// </summary>
    private void ReportChangedClaims(string acquired)
    {
        var shown = _shownToken;
        _shownToken = acquired;
        if (JwtTokenInfo.UserClaimsDiffer(shown, acquired))
        {
            UserClaimsChanged?.Invoke(this, new UserClaimsChangedEventArgs(acquired));
        }
    }

    private async Task<string?> HydrateAsync(bool forceRefresh = false)
    {
        // Only a DEFINITIVE "no session" starts the grace. A refresher that can tell (the browser
        // ones) reports a 429, a 5xx, a dropped connection or unavailable interop as unavailable, and
        // the next read then hydrates again instead of treating a signed-in user as anonymous. A
        // refresher without that capability keeps the previous reading: its null means "no session".
        // A login or logout that lands while the acquisition is in flight wins (M234): the answer was
        // read from the session as it was before, so it is discarded together with its grace.
        // Only a session-aware refresher can say "no session" for certain; a plain refresher's null is
        // read as no session for the grace, but is not proof enough to sign a held session out.
        var version = Volatile.Read(ref _tokenVersion);
        var (acquired, unavailable, definitiveNoSession) = await AcquireAsync(forceRefresh).ConfigureAwait(false);

        if (Volatile.Read(ref _tokenVersion) != version)
        {
            return _accessToken;
        }

        _accessToken = acquired;

        // An answer that could not be had (no JS interop, a 429, a 5xx) proves nothing about the
        // session, so it neither ends the cookie path nor starts the grace: the next read starts from
        // the connection request again instead of from an empty memory for the rest of this instance's life.
        if (!unavailable)
        {
            _memoryIsAuthoritative = true;
            if (_accessToken is null)
            {
                _anonymousUntil = _timeProvider.GetUtcNow() + AnonymousGrace;
            }
        }

        if (acquired is not null)
        {
            _sessionHeld = true;
            ReportChangedClaims(acquired);
        }
        else if (definitiveNoSession && _sessionHeld)
        {
            // The session the circuit held ended on the server (A-34): the token is already gone
            // from memory, and the auth state is told so the circuit signs out.
            _sessionHeld = false;
            _shownToken = null;
            SessionEnded?.Invoke(this, EventArgs.Empty);
        }

        return _accessToken;
    }

    /// <summary>
    /// Answers from the request's HttpOnly cookie when that cookie, not memory, is the source of truth.
    /// </summary>
    /// <param name="token">The cookie's access token (null when absent) when this returns true.</param>
    /// <returns><see langword="false"/> when the in-memory path must answer instead.</returns>
    private bool TryAnswerFromCookie(out string? token)
    {
        token = null;
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is null || _memoryIsAuthoritative)
        {
            return false;
        }

        token = cookieTokenReader.ReadAccessToken();

        // SSR prerender: the HttpOnly cookie (possibly just refreshed by the middleware / stashed in
        // HttpContext.Items) is the source of truth; JS interop is unavailable here.
        if (!IsHubConnection(httpContext))
        {
            return true;
        }

        // Circuit before any token was stored here: the connection request's cookie is the session the
        // circuit started with. No cookie answers anonymous as before and a fresh one is used, but an
        // expired one is never handed back (it would 401 every call for the life of the circuit): the
        // refresher re-acquires instead. Either way a cookie token means the circuit started signed in.
        if (token is not null)
        {
            _sessionHeld = true;
            _shownToken = token;
        }

        return token is null || JwtTokenInfo.IsFresh(token, JwtTokenInfo.DefaultExpirySkew, _timeProvider);
    }

    /// <summary>
    /// Whether <paramref name="httpContext"/> is the request that opened the Blazor Server hub
    /// connection (any transport: the endpoint carries SignalR's <see cref="HubMetadata"/>; a WebSocket
    /// request is never a page render either) rather than a page request being prerendered.
    /// </summary>
    private static bool IsHubConnection(HttpContext httpContext) =>
        httpContext.GetEndpoint()?.Metadata.GetMetadata<HubMetadata>() is not null
        || httpContext.WebSockets.IsWebSocketRequest;
}
