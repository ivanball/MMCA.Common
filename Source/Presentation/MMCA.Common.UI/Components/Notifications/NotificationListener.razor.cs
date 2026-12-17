using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;
using MMCA.Common.Shared.Notifications;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Services.Notifications;

namespace MMCA.Common.UI.Components.Notifications;

/// <summary>
/// Invisible component that connects a signed-in user to the notification hub and turns each push
/// into a toast, a badge increment and a spread-out refresh request.
/// </summary>
public partial class NotificationListener : IAsyncDisposable
{
    [Inject] private NotificationHubService HubService { get; set; } = default!;
    [Inject] private NotificationState NotificationState { get; set; } = default!;
    [Inject] private IToastService Toast { get; set; } = default!;
    [Inject] private INotificationScopeProvider ScopeProvider { get; set; } = default!;
    [Inject] private IOptions<NotificationBellOptions> BellOptions { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

    [CascadingParameter]
    private Task<AuthenticationState>? AuthState { get; set; }

    private readonly CancellationTokenSource _cts = new();
    private IDisposable? _connectionRestored;

    // A push is already waiting to request the refresh; later ones share it.
    private bool _refreshQueued;

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

        if (AuthState is not null)
        {
            var state = await AuthState;
            if (state.User.Identity?.IsAuthenticated == true)
            {
                await StartListeningAsync();
            }
        }
    }

    private Task StartListeningAsync()
    {
        // The inbox and the badge count only the current scope, so a live notification sent for
        // another scope (another conference event, another tenant) must not toast or bump the badge.
        HubService.NotificationFilter = IsForCurrentScopeAsync;
        HubService.NotificationCallback = async (title, body) =>
        {
            try
            {
                await InvokeAsync(() =>
                {
                    // Optimistic: increment immediately so the badge updates without waiting for an API round-trip
                    NotificationState.IncrementUnreadCount();
                    // Ask NotificationBell (and an open inbox) to also read the API
                    QueueRefresh();
                    Toast.ShowPersistent(title, body);
                });
            }
            catch (ObjectDisposedException)
            {
                // Component was disposed between the hub event and the render dispatch.
            }
            catch (InvalidOperationException)
            {
                // Same race, surfaced by the renderer as a disposed/unavailable dispatcher.
            }
        };

        // Pushes are handled from here on, so the bell may rely on them while the connection is up.
        NotificationState.AttachPushSource(this, () => HubService.IsConnected);

        // Nothing sent while the connection was down is delivered later, so the next tick reads.
        _connectionRestored = HubService.OnConnectionRestored(
            () => InvokeAsync(() => NotificationState.RequireReadAfter(TimeSpan.Zero)));

        return HubService.StartAsync();
    }

    /// <summary>
    /// Requests the refresh after a random part of <see cref="NotificationBellOptions.PushRefreshWindow"/>,
    /// so a broadcast does not bring every recipient back to the API in the same instant.
    /// </summary>
    private void QueueRefresh()
    {
        TimeSpan window = BellOptions.Value.PushRefreshWindow;
        if (window <= TimeSpan.Zero)
        {
            NotificationState.RequestRefresh();
            return;
        }

        if (!_refreshQueued)
        {
            _refreshQueued = true;
            _ = RequestRefreshWithinAsync(window);
        }
    }

    private async Task RequestRefreshWithinAsync(TimeSpan window)
    {
        try
        {
#pragma warning disable CA5394 // Random only spaces the reads apart; it feeds no security decision.
            await Task.Delay(window * (0.5 + Random.Shared.NextDouble() / 2), Clock, _cts.LifetimeToken());
#pragma warning restore CA5394
        }
        catch (OperationCanceledException)
        {
            // Disposed during the wait: no component is left to refresh.
            return;
        }

        // Cleared first, so a push raised from here on queues a read of its own.
        _refreshQueued = false;
        NotificationState.RequestRefresh();
    }

    // An unscoped send (no scope key in the metadata) and an unscoped host (no current scope) both
    // pass; otherwise the notification passes only when its scope is the one in force here.
    private async Task<bool> IsForCurrentScopeAsync(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null
            || !metadata.TryGetValue(NotificationScopeKey.MetadataKey, out var scopeKey)
            || string.IsNullOrEmpty(scopeKey))
        {
            return true;
        }

        var currentScopeKey = await ScopeProvider.GetCurrentScopeKeyAsync(CancellationToken.None);
        return currentScopeKey is null || string.Equals(scopeKey, currentScopeKey, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        NotificationState.DetachPushSource(this);
        _connectionRestored?.Dispose();
        await _cts.CancelAsync();
        _cts.Dispose();
        await HubService.StopAsync();
        GC.SuppressFinalize(this);
    }
}
