using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Notifications;

namespace MMCA.Common.Application.Notifications.PushNotifications.UseCases.GetHistory;

/// <summary>Query to retrieve push notification history.</summary>
/// <param name="PageNumber">Page number (1-based).</param>
/// <param name="PageSize">Items per page (max 500).</param>
public sealed record GetNotificationHistoryQuery(
    int PageNumber = 1,
    int PageSize = 10) : IRequiresPermission
{
    /// <summary>
    /// Gets the permission every hop checks: <see cref="NotificationPermissions.Manage"/>, the one the
    /// history endpoint's policy already requires.
    /// </summary>
    public string Permission => NotificationPermissions.Manage;
}
