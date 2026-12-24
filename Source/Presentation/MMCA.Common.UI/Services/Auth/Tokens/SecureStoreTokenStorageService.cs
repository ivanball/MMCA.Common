using Microsoft.Extensions.Logging;
using MMCA.Common.UI.Services.Auth.Devices;
using MMCA.Common.UI.Services.Auth.Tokens.Renewal;

namespace MMCA.Common.UI.Services.Auth.Tokens;

/// <summary>
/// Token storage over a persistent <see cref="ISecureTokenStore"/> (the MAUI head's OS SecureStorage):
/// the freshness-checking layer that a long-lived device session needs, as
/// <see cref="WasmTokenStorageService"/> is for the browser. A token read back from the store can be
/// hours or days old, so returning it verbatim would hand every caller (the delegating handler, the
/// auth-state provider, SignalR) an expired bearer; reading through the expiry check refreshes
/// proactively, <see cref="JwtTokenInfo.DefaultExpirySkew"/> ahead of the actual expiry.
/// <para>
/// <b>A definitive "no session" ends the session here.</b> When the refresher reports
/// <see cref="TokenAcquisition.NoSession"/> for a pair this device held (the session was revoked from
/// another device, swept by reuse detection, or the account was deleted), the dead pair is cleared
/// from the store and <see cref="SessionEnded"/> fires so the auth state signs the shell out. Without
/// that, the dead pair stayed stored and every read re-posted a refresh the server could only refuse:
/// the 2026-10-17 conference-day loop of 6 to 31 refresh 401s a minute per device, with the app
/// looking signed in and nothing working. A transient failure
/// (<see cref="TokenAcquisition.Unavailable"/>, a 409 superseded included) keeps the pair for the next
/// attempt. Once cleared, the next read finds no pair and the refresher answers without a request.
/// </para>
/// <para>
/// The refresh must never read this storage again: <c>DirectApiTokenRefresher</c> posts through the
/// <c>APIClient</c> pipeline, whose <c>AuthDelegatingHandler</c> would otherwise ask this type for a
/// bearer and await the very hydrate that is waiting for the refresh, so that request opts out with
/// <c>AuthDelegatingHandler.SkipBearer</c>.
/// </para>
/// <para>
/// <b>A changed user is reported.</b> When the renewed token carries other claims about the user than
/// the stored token it replaces, <see cref="UserClaimsChanged"/> fires so the auth state follows a
/// changed role without a restart of the app.
/// </para>
/// <para>
/// The refresh single-flight, the token version and both session signals are process-wide
/// (static), not per instance: the service is scoped, and the <c>AuthDelegatingHandler</c> built by
/// <c>IHttpClientFactory</c> resolves its own instance in its handler scope, so a per-instance slot
/// let the handler scope and the component scope each rotate the same refresh token (the second
/// rotation reads as reuse and revokes the session, BR-206), and a per-instance event would fire on
/// the handler's instance while the auth state listens on the component's. A device runs one user
/// session per process, so one slot is the correct scope. Each instance removes the handlers it added
/// to the shared events when its scope disposes it.
/// </para>
/// <para>
/// <b>Device backfill.</b> After a refresh that produced a token, the device is reported for the
/// session that token names (<see cref="IDeviceMetadataReporter"/>), until one report in the process
/// succeeds. This is where a native head actually refreshes, so a session that began before the server
/// stored device metadata is described within one access-token lifetime, with no new sign-in. The
/// report runs after the refresh single-flight has completed and its slot is cleared, so the report's
/// own bearer read finds the fresh token instead of joining the refresh it follows. It is bounded and
/// never throws (<see cref="DeviceMetadataReporting"/>); a failed report is retried on the next
/// successful refresh only, and a sign-in that reported successfully closes the backfill too.
/// </para>
/// </summary>
/// <param name="store">The persistent store holding both tokens.</param>
/// <param name="tokenRefresher">Acquires a fresh access token from the stored refresh token.</param>
/// <param name="deviceMetadataReporter">Optional per-session device reporter for the refresh backfill.</param>
/// <param name="logger">Optional logger for a failed device report.</param>
/// <param name="timeProvider">The clock token freshness is measured on; <see cref="TimeProvider.System"/> when null.</param>
public sealed class SecureStoreTokenStorageService(
    ISecureTokenStore store,
    ITokenRefresher tokenRefresher,
    IDeviceMetadataReporter? deviceMetadataReporter = null,
    ILogger<SecureStoreTokenStorageService>? logger = null,
    TimeProvider? timeProvider = null) : ISessionAwareTokenStorage, IDisposable
{
    private static readonly Lock HydrateSync = new();

    private static readonly Lock SessionEndedSync = new();

    private static Task<string?>? _hydrateInFlight;

    /// <summary>
    /// Bumped by every <see cref="SetTokensAsync"/> and <see cref="ClearTokensAsync"/>. A hydrate that
    /// sees it move while its acquisition was in flight leaves the store alone: a sign-in that landed
    /// mid-refresh wins over the "no session" answer read from the session before it (M234).
    /// </summary>
    private static int _tokenVersion;

    private static EventHandler? _processSessionEnded;

    private static EventHandler<UserClaimsChangedEventArgs>? _processUserClaimsChanged;

    private readonly List<EventHandler> _subscriptions = [];

    private readonly List<EventHandler<UserClaimsChangedEventArgs>> _claimsSubscriptions = [];

    /// <inheritdoc />
    public event EventHandler? SessionEnded
    {
        add
        {
            if (value is null)
            {
                return;
            }

            lock (SessionEndedSync)
            {
                Subscribe(value);
                _subscriptions.Add(value);
            }
        }

        remove
        {
            if (value is null)
            {
                return;
            }

            lock (SessionEndedSync)
            {
                Unsubscribe(value);
                _subscriptions.Remove(value);
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<UserClaimsChangedEventArgs>? UserClaimsChanged
    {
        add
        {
            if (value is null)
            {
                return;
            }

            lock (SessionEndedSync)
            {
                Subscribe(value);
                _claimsSubscriptions.Add(value);
            }
        }

        remove
        {
            if (value is null)
            {
                return;
            }

            lock (SessionEndedSync)
            {
                Unsubscribe(value);
                _claimsSubscriptions.Remove(value);
            }
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetAccessTokenAsync()
    {
        var stored = await store.GetAccessTokenAsync();
        if (JwtTokenInfo.IsFresh(stored, JwtTokenInfo.DefaultExpirySkew, timeProvider ?? TimeProvider.System))
        {
            return stored;
        }

        // Single-flight across every instance in the process (see the class remarks): concurrent
        // callers (delegating handler, auth-state, SignalR) share one acquisition. The lock is what
        // makes it single: an unguarded "??=" lets two callers each start a refresh, and every extra
        // refresh rotates the refresh token again, invalidating the pair the other caller is still
        // holding. HydrateAsync reaches its first await immediately, so nothing slow runs under the
        // lock.
        Task<string?> inFlight = JoinOrStartHydrate(HydrateAsync);

        string? refreshed;
        try
        {
            refreshed = await inFlight.ConfigureAwait(false);
        }
        finally
        {
            ClearHydrateIfCurrent(inFlight);
        }

        // After the slot is cleared, never inside the hydrate: the report authenticates through the
        // APIClient pipeline, whose bearer read comes back here and must find the fresh token.
        if (refreshed is not null && deviceMetadataReporter is not null)
        {
            await DeviceMetadataReporting.ReportOncePerProcessAsync(deviceMetadataReporter, logger).ConfigureAwait(false);
        }

        return refreshed;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs the same process-wide single-flight hydrate a stale token takes, so concurrent 401s for one
    /// token share one refresh (a second rotation would read as reuse and revoke the session). A
    /// definitive "no session" clears the stored pair and raises <see cref="SessionEnded"/>; a 401
    /// that arrives after the pair was replaced changes nothing.
    /// </remarks>
    public async Task<string?> RenewRejectedAccessTokenAsync(string rejectedAccessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rejectedAccessToken);

        var stored = await store.GetAccessTokenAsync();
        if (!string.Equals(stored, rejectedAccessToken, StringComparison.Ordinal))
        {
            return stored;
        }

        Task<string?> inFlight = JoinOrStartHydrate(HydrateAsync);
        try
        {
            return await inFlight.ConfigureAwait(false);
        }
        finally
        {
            ClearHydrateIfCurrent(inFlight);
        }
    }

    /// <inheritdoc />
    public Task<string?> GetRefreshTokenAsync() => store.GetRefreshTokenAsync();

    /// <inheritdoc />
    public Task SetTokensAsync(string accessToken, string refreshToken)
    {
        Interlocked.Increment(ref _tokenVersion);
        return store.SetTokensAsync(accessToken, refreshToken);
    }

    /// <inheritdoc />
    public Task ClearTokensAsync()
    {
        Interlocked.Increment(ref _tokenVersion);
        return store.ClearTokensAsync();
    }

    /// <summary>Removes the handlers this instance added to the process-wide events.</summary>
    public void Dispose()
    {
        lock (SessionEndedSync)
        {
            foreach (var handler in _subscriptions)
            {
                Unsubscribe(handler);
            }

            _subscriptions.Clear();

            foreach (var handler in _claimsSubscriptions)
            {
                Unsubscribe(handler);
            }

            _claimsSubscriptions.Clear();
        }
    }

    // The process-wide handler lists are written only here, from static members (Sonar S2696); every
    // caller already holds SessionEndedSync.
    private static void Subscribe(EventHandler handler) => _processSessionEnded += handler;

    private static void Subscribe(EventHandler<UserClaimsChangedEventArgs> handler) => _processUserClaimsChanged += handler;

    private static void Unsubscribe(EventHandler handler) => _processSessionEnded -= handler;

    private static void Unsubscribe(EventHandler<UserClaimsChangedEventArgs> handler) => _processUserClaimsChanged -= handler;

    /// <summary>Joins the process-wide hydrate in flight, or starts one with <paramref name="start"/>.</summary>
    private static Task<string?> JoinOrStartHydrate(Func<Task<string?>> start)
    {
        lock (HydrateSync)
        {
            return _hydrateInFlight ??= start();
        }
    }

    /// <summary>
    /// Clears the slot only when it still holds <paramref name="inFlight"/>: an unguarded clear can
    /// drop a NEWER hydrate started after this one completed, splitting the next set of callers again.
    /// </summary>
    private static void ClearHydrateIfCurrent(Task<string?> inFlight)
    {
        lock (HydrateSync)
        {
            if (ReferenceEquals(_hydrateInFlight, inFlight))
            {
                _hydrateInFlight = null;
            }
        }
    }

    private static void RaiseSessionEnded(object sender)
    {
        EventHandler? handlers;
        lock (SessionEndedSync)
        {
            handlers = _processSessionEnded;
        }

        handlers?.Invoke(sender, EventArgs.Empty);
    }

    private static void RaiseUserClaimsChanged(object sender, string renewed)
    {
        EventHandler<UserClaimsChangedEventArgs>? handlers;
        lock (SessionEndedSync)
        {
            handlers = _processUserClaimsChanged;
        }

        handlers?.Invoke(sender, new UserClaimsChangedEventArgs(renewed));
    }

    private async Task<string?> HydrateAsync()
    {
        var version = Volatile.Read(ref _tokenVersion);
        var shown = await store.GetAccessTokenAsync().ConfigureAwait(false);

        var renewed = await RenewAsync().ConfigureAwait(false);

        // A sign-in or sign-out that landed while the refresh was in flight reports its own state.
        if (renewed is not null
            && Volatile.Read(ref _tokenVersion) == version
            && JwtTokenInfo.UserClaimsDiffer(shown, renewed))
        {
            RaiseUserClaimsChanged(this, renewed);
        }

        return renewed;
    }

    private async Task<string?> RenewAsync()
    {
        if (tokenRefresher is not ISessionAwareTokenRefresher sessionAware)
        {
            // A refresher that cannot tell "no session" from "unavailable" keeps the previous
            // behavior: its null is passed through and the stored pair is left alone.
            return await tokenRefresher.AcquireAccessTokenAsync().ConfigureAwait(false);
        }

        var version = Volatile.Read(ref _tokenVersion);
        var heldPair = !string.IsNullOrWhiteSpace(await store.GetRefreshTokenAsync().ConfigureAwait(false));

        var acquisition = await sessionAware.TryAcquireAccessTokenAsync().ConfigureAwait(false);
        if (acquisition.AccessToken is not null || acquisition.IsUnavailable || !heldPair)
        {
            return acquisition.AccessToken;
        }

        if (Volatile.Read(ref _tokenVersion) != version)
        {
            // A sign-in or sign-out landed while the refresh was in flight; its pair, not this
            // answer about the previous one, is what the store now holds.
            return null;
        }

        await store.ClearTokensAsync().ConfigureAwait(false);
        Interlocked.Increment(ref _tokenVersion);
        RaiseSessionEnded(this);
        return null;
    }
}
