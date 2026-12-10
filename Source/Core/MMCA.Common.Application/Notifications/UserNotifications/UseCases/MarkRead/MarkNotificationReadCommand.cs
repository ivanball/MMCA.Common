using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkRead;

/// <summary>Command to mark a single notification as read for the current user.</summary>
/// <param name="NotificationId">The user notification identifier to mark as read.</param>
/// <param name="UserId">The authenticated user's identifier (ownership verification).</param>
[AuthorizationNotRequired("Any signed-in user acts on their own inbox: the endpoint passes the caller's own UserId and the handler reads and writes only that user's rows.")]
public sealed record MarkNotificationReadCommand(
    UserNotificationIdentifierType NotificationId,
    UserIdentifierType UserId);
