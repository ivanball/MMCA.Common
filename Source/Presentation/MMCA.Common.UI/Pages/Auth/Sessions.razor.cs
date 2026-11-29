using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Resources;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Devices;
using MMCA.Common.UI.Services.Culture;
using MMCA.Common.UI.Services.Navigation;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Auth;

/// <summary>
/// Code-behind for the signed-in devices page: one row per live refresh session, with a per-device
/// sign-out and a sign-out-everywhere.
/// <para>
/// <b>Two revoke paths, on purpose.</b> A row's button calls <c>auth/revoke/{sessionId}</c>, which
/// ends one other device's session and leaves this one alone. The page-level button is the
/// account-wide <c>auth/revoke</c>, which also ends the session the caller is using, so it is
/// followed by the normal local sign-out (<see cref="IAuthUIService.RevokeAllSessionsAsync"/> does
/// both) and a redirect to the login page, but only once the server confirmed the revoke. The row for the current device therefore offers no button at all:
/// revoking it from here would leave the app signed in on a dead session until the access token
/// expired.
/// </para>
/// </summary>
public partial class Sessions : IDisposable
{
    [Inject] private IAuthUIService AuthService { get; set; } = default!;
    [Inject] private SignOutNavigator SignOutNavigator { get; set; } = default!;
    [Inject] private IToastService Toast { get; set; } = default!;
    [Inject] private IAppDialogService Dialogs { get; set; } = default!;
    [Inject] private IStringLocalizer<SharedResource> L { get; set; } = default!;
    [Inject] private ViewerTimeZone ViewerTime { get; set; } = default!;

    private const string LoginRoute = "/login";

    private readonly CancellationTokenSource _cts = new();

    private List<BreadcrumbItem> _breadcrumbs = [];
    private IReadOnlyList<RefreshSessionSummaryResponse> _sessions = [];

    /// <summary>The last load attempt's outcome; a failure is rendered inline with a retry.</summary>
    private Result? _loadResult;

    private IReadOnlyList<SignInSummaryResponse> _signIns = [];

    /// <summary>The sign-in history read's outcome; null while it is in flight.</summary>
    private Result? _signInsResult;

    private Guid? _revokingSessionId;
    private bool _disposed;

    private string Title => L["Auth.Sessions.Title"].Value;

    /// <summary>True while the initial (or retried) load is in flight.</summary>
    protected bool IsLoading { get; private set; }

    /// <summary>
    /// True while any revoke is in flight. Every button reads it, so a second click cannot start a
    /// concurrent revoke while the list is about to be rebuilt underneath it.
    /// </summary>
    protected bool IsBusy => _revokingSessionId is not null || IsRevokingAll;

    /// <summary>True while the account-wide sign-out is in flight.</summary>
    private bool IsRevokingAll { get; set; }

    protected override async Task OnInitializedAsync()
    {
        // Built here (not in a field initializer) so the injected localizer is available (ADR-027).
        _breadcrumbs =
        [
            new(L["Breadcrumb.Home"].Value, RoutePaths.Home, icon: Icons.Material.Filled.Home),
            new(L["Auth.Sessions.Title"].Value, href: null, disabled: true),
        ];

        await LoadSessionsAsync();
        await LoadSignInsAsync();
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Session times render on the viewer's clock; the zone is only readable once JS is available.
        if (firstRender && !_disposed && await ViewerTime.EnsureResolvedAsync(_cts.LifetimeToken()))
        {
            StateHasChanged();
        }
    }

    private async Task LoadSessionsAsync()
    {
        IsLoading = true;
        _loadResult = null;

        try
        {
            var result = await AuthService.GetSessionsAsync(_cts.LifetimeToken());
            _loadResult = result;

            if (result.TryGetValue(out var sessions))
            {
                _sessions = sessions;
            }
            else
            {
                // The list is emptied deliberately: a failed read must not leave a stale device list
                // on screen that a user could act on.
                _sessions = [];
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during component disposal.
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Reads the sign-in history. A failure is shown in place of the table and empties it, so a stale
    /// history is never left on screen.
    /// </summary>
    private async Task LoadSignInsAsync()
    {
        try
        {
            var result = await AuthService.GetSignInsAsync(_cts.LifetimeToken());
            _signIns = result.TryGetValue(out var signIns) ? signIns : [];
            _signInsResult = result;
        }
        catch (OperationCanceledException)
        {
            // Expected during component disposal.
        }
    }

    /// <summary>
    /// Signs one other device out, then reloads the list from the server rather than removing the
    /// row locally: the server is the authority on what is still live, and a reload also catches a
    /// session that expired while the page was open. The user confirms first: the device loses its
    /// session at once and has to sign in again.
    /// </summary>
    private async Task RevokeSessionAsync(RefreshSessionSummaryResponse session)
    {
        if (IsBusy || session.IsCurrent)
        {
            return;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            L["Auth.Sessions.Revoke.Confirm.Title"],
            L["Auth.Sessions.Revoke.Confirm.Message", DescribeDevice(session)],
            L["Auth.Sessions.Revoke"],
            L["Common.Button.Cancel"],
            destructive: true);

        if (!confirmed || IsBusy)
        {
            return;
        }

        _revokingSessionId = session.SessionId;

        // The confirm dialog completed asynchronously, so Blazor already rendered once for this click
        // and will not render again until the handler returns. Render the busy state now, before the
        // revoke call, or the button shows no progress for as long as that call takes.
        StateHasChanged();

        try
        {
            var result = await AuthService.RevokeSessionAsync(session.SessionId, _cts.LifetimeToken());

            if (result.IsSuccess)
            {
                Toast.Success(L["Auth.Sessions.Revoked"]);
            }
            else if (result.IsNotFound())
            {
                // 404: the session is already revoked (the server answers Auth.SessionAlreadyRevoked
                // after a duplicate click or once the device signed itself out) or no longer exists.
                // Either way the user's intent is satisfied, so this is not an error to shout about.
                Toast.Info(L["Auth.Sessions.AlreadyRevoked"]);
            }
            else
            {
                result.NotifyOnFailure(Toast, L);
                return;
            }

            // The revoked device's sign-in has just ended, so the history changes too.
            await LoadSessionsAsync();
            await LoadSignInsAsync();
        }
        catch (OperationCanceledException)
        {
            // Expected during component disposal.
        }
        finally
        {
            _revokingSessionId = null;
        }
    }

    /// <summary>
    /// Ends every session, including this one, through <see cref="IAuthUIService.RevokeAllSessionsAsync"/>:
    /// the account-wide revoke, then (on success) the local sign-out that keeps the app from sitting
    /// on a revoked session. A failed revoke is shown and the page stays put: the button promises that
    /// every device is signed out, and a best-effort logout would claim that even when the server
    /// refused. The user confirms first, because this also ends the session they are using.
    /// </summary>
    private async Task RevokeAllAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            L["Auth.Sessions.RevokeAll.Confirm.Title"],
            L["Auth.Sessions.RevokeAll.Confirm.Message"],
            L["Auth.Sessions.RevokeAll"],
            L["Common.Button.Cancel"],
            destructive: true);

        if (!confirmed || IsBusy)
        {
            return;
        }

        IsRevokingAll = true;

        // Same as the per-device revoke: render the busy state before the long call, not after it.
        StateHasChanged();

        try
        {
            // Through SignOutNavigator: this page is [Authorize], so the local sign-out re-rendered it
            // into RedirectToLogin, whose own navigation (offering to come back here) went first. A
            // refused revoke keeps the session, and the navigator then navigates nowhere.
            var token = _cts.LifetimeToken();
            var result = await SignOutNavigator.SignOutAsync(() => AuthService.RevokeAllSessionsAsync(token), LoginRoute);
            if (result.IsFailure)
            {
                result.NotifyOnFailure(Toast, L);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during component disposal.
        }
        finally
        {
            IsRevokingAll = false;
        }
    }

    /// <summary>
    /// The device label (the reported device name and model, else the native app, or browser and
    /// platform), shared with the administrator's sessions table through
    /// <see cref="UserAgentSummary.Describe(MMCA.Common.Shared.Auth.DeviceMetadata?, string?, IStringLocalizer)"/>.
    /// </summary>
    private string DescribeDevice(RefreshSessionSummaryResponse session) => UserAgentSummary.Describe(session.Device, session.UserAgent, L);

    /// <summary>
    /// Formats a UTC instant in the VIEWER's browser time zone and current culture: the sessions
    /// endpoint reports UTC, and "signed in at 03:14" is only meaningful on the clock the person reads.
    /// <see cref="DateTime.ToLocalTime"/> would be the server's zone on Blazor Server and in prerender.
    /// </summary>
    private string FormatInstant(DateTime instant) => ViewerTime.Format(instant);

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _cts.Cancel();
            _cts.Dispose();
        }

        _disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
