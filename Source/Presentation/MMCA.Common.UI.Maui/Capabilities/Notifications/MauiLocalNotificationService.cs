using MMCA.Common.UI.Services.Capabilities.Navigation;
using MMCA.Common.UI.Services.Capabilities.Notifications;
using Plugin.LocalNotification;
using Plugin.LocalNotification.Core.Models;
using Plugin.LocalNotification.Core.Models.AndroidOption;

namespace MMCA.Common.UI.Maui.Capabilities.Notifications;

/// <summary>
/// MAUI <see cref="ILocalNotificationService"/> over Plugin.LocalNotification. Permission
/// maps to Android 13+ <c>POST_NOTIFICATIONS</c> / iOS notification authorization; scheduling
/// uses inexact platform alarms (no <c>SCHEDULE_EXACT_ALARM</c> — Play policy). Taps are
/// routed to <see cref="IDeepLinkDispatcher"/> by the package bootstrap, not here.
/// </summary>
public sealed class MauiLocalNotificationService : ILocalNotificationService
{
    /// <summary>How late an inexact Android alarm may fire and still post its notification.</summary>
    private static readonly TimeSpan LateDeliveryWindow = TimeSpan.FromMinutes(15);

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public async Task<bool> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (await LocalNotificationCenter.Current.AreNotificationsEnabled().ConfigureAwait(false))
            {
                return true;
            }

            return await LocalNotificationCenter.Current.RequestNotificationPermission().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// <see cref="LocalNotificationRequest.DeepLinkRoute"/> is set but is not an app-relative route that
    /// is safe to publish. Checked here so a caller bug fails when the reminder is scheduled, not when
    /// the attendee taps it.
    /// </exception>
    public async Task ScheduleAsync(LocalNotificationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        NotificationTapRoute.EnsureSchedulable(request.DeepLinkRoute);

        if (request.DeliverAt <= DateTimeOffset.Now)
        {
            return;
        }

        var platformRequest = new NotificationRequest
        {
            NotificationId = request.Id,
            Title = request.Title,
            Description = request.Body,
            ReturningData = request.DeepLinkRoute ?? string.Empty,
            Schedule = new NotificationRequestSchedule
            {
                NotifyTime = request.DeliverAt,

                // Inexact alarms (no SCHEDULE_EXACT_ALARM) can fire minutes late under Doze, and the
                // plugin drops any alarm more than AllowedDelay past NotifyTime (default 1 minute),
                // so a late reminder silently never posted. A late reminder is still useful; one
                // past this window is stale. The service does not know the caller's lead time, so
                // 15 minutes is the cap: wide enough for typical inexact batching.
                Android = new AndroidScheduleOptions
                {
                    AllowedDelay = LateDeliveryWindow,
                },
            },
        };

        try
        {
            await LocalNotificationCenter.Current.Show(platformRequest).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Notifications unavailable (permission revoked mid-session) — reminder becomes a no-op.
        }
    }

    /// <inheritdoc />
    public Task CancelAsync(IReadOnlyCollection<int> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        if (ids.Count > 0)
        {
            LocalNotificationCenter.Current.Cancel([.. ids]);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CancelAllAsync(CancellationToken cancellationToken = default)
    {
        LocalNotificationCenter.Current.CancelAll();
        return Task.CompletedTask;
    }
}
