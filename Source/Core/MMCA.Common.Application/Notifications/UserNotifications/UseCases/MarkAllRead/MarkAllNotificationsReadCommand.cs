using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkAllRead;

/// <summary>Command to mark all of a user's notifications as read.</summary>
/// <param name="UserId">The authenticated user's identifier.</param>
/// <param name="ScopeKey">
/// Optional scope key. Null (the default) marks every notification read; a scope marks only the
/// notifications carrying that scope plus the unscoped ones, so a scoped client never silently
/// clears rows it could not see.
/// </param>
[AuthorizationNotRequired("Any signed-in user acts on their own inbox: the endpoint passes the caller's own UserId and the handler reads and writes only that user's rows.")]
public sealed record MarkAllNotificationsReadCommand(
    UserIdentifierType UserId,
    string? ScopeKey = null);
