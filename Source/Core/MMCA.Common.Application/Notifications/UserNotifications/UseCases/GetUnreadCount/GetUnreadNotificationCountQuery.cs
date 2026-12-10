using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.Notifications.UserNotifications.UseCases.GetUnreadCount;

/// <summary>Query to retrieve the number of unread notifications for a user.</summary>
/// <param name="UserId">The authenticated user's identifier.</param>
/// <param name="ScopeKey">
/// Optional scope key. Null (the default) is the legacy count over every notification; a scope
/// counts only the notifications carrying that scope plus the unscoped ones.
/// </param>
[AuthorizationNotRequired("Any signed-in user acts on their own inbox: the endpoint passes the caller's own UserId and the handler reads and writes only that user's rows.")]
public sealed record GetUnreadNotificationCountQuery(
    UserIdentifierType UserId,
    string? ScopeKey = null);
