using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Auth.Tokens.Renewal;
using MMCA.Common.UI.Services.Auth.Transitions;

namespace MMCA.Common.UI.Services.Auth;

/// <summary>
/// Custom <see cref="AuthenticationStateProvider"/> that derives auth state from a JWT stored via
/// <see cref="ITokenStorageService"/>. Claims are extracted client-side without server validation,
/// keeping the UI responsive; the WebAPI performs full token validation on every request.
/// <para>
/// When the storage reports that a held session ended on the server
/// (<see cref="ISessionAwareTokenStorage.SessionEnded"/>: revoked from another device, or the account
/// deleted), the provider signs the shell out (A-34), the same local
/// sign-out <see cref="AuthUIService"/> performs for a session it can no longer refresh.
/// </para>
/// <para>
/// When the storage reports that a renewed token carries other claims about the user
/// (<see cref="ISessionAwareTokenStorage.UserClaimsChanged"/>: a role changed by an administrator), the
/// provider reports the new state once (X-06). That is not an identity transition: the account is the
/// same, so no participant runs and the list pages keep their state.
/// </para>
/// <para>
/// Every sign-out passes through this provider (<see cref="AuthUIService"/> through
/// <c>SignOutAsync</c>, a session ended on the server through the event above), so it is the one
/// place that forgets the list pages' persisted search and filters (<see cref="ListPageStateService"/>).
/// </para>
/// <para>
/// For the same reason it runs the registered <see cref="IIdentityTransitionParticipant"/>s, on the
/// three DEFINITIVE identity transitions only (<see cref="IdentityTransition"/>: sign-in, sign-out, a
/// session ended on the server), never on an observed anonymous state: an access token that expires
/// while the device is offline also reads as anonymous, and clearing there would delete offline data
/// exactly when it is needed.
/// </para>
/// </summary>
public sealed class JwtAuthenticationStateProvider : AuthenticationStateProvider
{
    private static readonly AuthenticationState AnonymousState =
        new(new ClaimsPrincipal(new ClaimsIdentity()));

    private readonly ITokenStorageService _tokenStorageService;
    private readonly ListPageStateService? _listPageState;
    private readonly IIdentityTransitionParticipant[] _participants;
    private readonly ILogger<JwtAuthenticationStateProvider>? _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="JwtAuthenticationStateProvider"/> class.
    /// </summary>
    /// <param name="tokenStorageService">The store the access token is read from.</param>
    /// <param name="listPageState">
    /// Optional list-page state (search, filters, paging), forgotten on every sign-out. It is mirrored
    /// to <c>sessionStorage</c>, which outlives the session in the same tab, so without the clear the
    /// next account signing in on that tab saw the previous account's search applied.
    /// </param>
    /// <param name="participants">
    /// The identity-transition participants (registered with <c>TryAddEnumerable</c>), run on every
    /// sign-in, sign-out and session ended on the server, each isolated and bounded
    /// (<see cref="IIdentityTransitionParticipant"/>). <see langword="null"/> runs none.
    /// </param>
    /// <param name="logger">Optional logger for a participant that failed.</param>
    /// <param name="timeProvider">The clock the token's expiry is compared against; <see cref="TimeProvider.System"/> when null.</param>
    public JwtAuthenticationStateProvider(
        ITokenStorageService tokenStorageService,
        ListPageStateService? listPageState = null,
        IEnumerable<IIdentityTransitionParticipant>? participants = null,
        ILogger<JwtAuthenticationStateProvider>? logger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(tokenStorageService);
        _tokenStorageService = tokenStorageService;
        _listPageState = listPageState;
        _participants = participants is null ? [] : [.. participants];
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;

        // Same DI scope and lifetime as the storage, so the subscription never outlives either.
        if (tokenStorageService is ISessionAwareTokenStorage sessionAware)
        {
            sessionAware.SessionEnded += OnSessionEnded;
            sessionAware.UserClaimsChanged += OnUserClaimsChanged;
        }
    }

    /// <summary>
    /// Reads the stored JWT, validates it is parseable and not expired, and returns an
    /// <see cref="AuthenticationState"/> built from the token's claims. Falls back to anonymous
    /// on any failure (missing token, corrupt data, expired token, JS interop unavailable).
    /// </summary>
    public override async Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        try
        {
            var token = await _tokenStorageService.GetAccessTokenAsync();
            if (string.IsNullOrWhiteSpace(token))
            {
                return AnonymousState;
            }

            var handler = new JwtSecurityTokenHandler();
            if (!handler.CanReadToken(token))
            {
                return AnonymousState;
            }

            var jwtToken = handler.ReadJwtToken(token);
            if (jwtToken.ValidTo < _timeProvider.GetUtcNow().UtcDateTime)
            {
                return AnonymousState;
            }

            // "jwt" authentication type makes the identity IsAuthenticated == true
            var identity = new ClaimsIdentity(jwtToken.Claims, "jwt");
            var principal = new ClaimsPrincipal(identity);
            return new AuthenticationState(principal);
        }
#pragma warning disable CA1031 // An unreadable token is an anonymous user, never a broken authentication state
        catch
#pragma warning restore CA1031
        {
            return AnonymousState;
        }
    }

    /// <summary>
    /// Pushes a new authenticated state to all <c>CascadingAuthenticationState</c> consumers
    /// immediately after a login, or after a token refresh that changed the user's claims, avoiding a
    /// full page reload.
    /// </summary>
    public void NotifyUserAuthentication(string token)
    {
        var handler = new JwtSecurityTokenHandler();
        var jwtToken = handler.ReadJwtToken(token);
        var identity = new ClaimsIdentity(jwtToken.Claims, "jwt");
        var principal = new ClaimsPrincipal(identity);
        NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(principal)));
    }

    /// <summary>
    /// Resets auth state to anonymous after logout, triggering UI updates across all components.
    /// </summary>
    public void NotifyUserLogout() =>
        NotifyAuthenticationStateChanged(Task.FromResult(AnonymousState));

    /// <summary>
    /// The longest one participant may hold a transition. Participants clear local state, so they
    /// normally take milliseconds; the bound only caps a hung store.
    /// </summary>
    internal TimeSpan ParticipantTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The sign-out every <see cref="AuthUIService"/> path ends in (Logout, Sign out everywhere, an
    /// unrefreshable session): runs the identity-transition participants, forgets the per-tab
    /// list-page state, then resets auth state to anonymous. Awaited, so the removals land before the
    /// caller's <c>forceLoad</c> navigation to the sign-in page tears the page down.
    /// </summary>
    internal async Task SignOutAsync()
    {
        await RunParticipantsAsync(IdentityTransition.SignedOut);
        await ForgetListPageStateAsync().ConfigureAwait(false);
        NotifyUserLogout();
    }

    /// <summary>
    /// The sign-in <see cref="AuthUIService"/> completes (login, register, passkey, OAuth exchange):
    /// runs the identity-transition participants, forgets the per-tab list-page state, then pushes the
    /// new authenticated state. A sign-out does
    /// not always run before it: in WASM a session revoked from another device while the tab was not
    /// running ends without <see cref="ISessionAwareTokenStorage.SessionEnded"/> (the next boot never
    /// held it), and a different account can sign in over a tab that still looks signed in, so the
    /// previous account's search must also be dropped here. It is dropped on EVERY sign-in, the same
    /// account's included: telling the accounts apart would need the previous account's identity,
    /// which the revoked-tab case no longer has, and a fresh sign-in starting from an unfiltered list
    /// is the safe default. A token refresh is not a sign-in and keeps the state.
    /// </summary>
    /// <param name="token">The new session's access token.</param>
    internal async Task SignInAsync(string token)
    {
        await RunParticipantsAsync(IdentityTransition.SignedIn);
        await ForgetListPageStateAsync().ConfigureAwait(false);
        NotifyUserAuthentication(token);
    }

    private void OnSessionEnded(object? sender, EventArgs e)
    {
        // An event handler cannot await. The in-memory list state clears synchronously inside the
        // call; the sessionStorage removal finishes on its own and swallows its own failures. The
        // participants run in the background the same way (the runner never throws); on MAUI this
        // handler is raised off the renderer's thread, which the participant contract states.
        _ = RunParticipantsAsync(IdentityTransition.SessionEnded);
        _ = ForgetListPageStateAsync();
        NotifyUserLogout();
    }

    // From the event's own token, never a storage read: the refresh that raised it is still completing.
    private void OnUserClaimsChanged(object? sender, UserClaimsChangedEventArgs e) => NotifyUserAuthentication(e.AccessToken);

    private Task RunParticipantsAsync(IdentityTransition transition) =>
        _participants.Length == 0
            ? Task.CompletedTask
            : IdentityTransitionRunner.RunAsync(_participants, transition, ParticipantTimeout, _logger);

    private Task ForgetListPageStateAsync() =>
        _listPageState is null ? Task.CompletedTask : _listPageState.ClearAsync().AsTask();
}
