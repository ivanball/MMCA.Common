using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;

/// <summary>
/// Delivers one page of a sent <c>PushNotification</c> (ADR-114): the recipients after
/// <see cref="AfterUserId"/> in ascending id order, up to <see cref="NotificationSettings.DeliveryPageSize"/>.
/// <see cref="SendPushNotificationHandler"/> schedules the first page in the send's own transaction,
/// and each page schedules the next one in its own transaction until the recipients run out.
/// </summary>
/// <remarks>
/// Transactional, so a page's inbox rows, its outcome on the notification row and the next page's
/// schedule commit together or not at all. <c>AddNotificationApplicationServices()</c> registers its
/// handler. The payload is two integers, which round-trip through JSON as the queue requires.
/// </remarks>
/// <param name="PushNotificationId">The notification being delivered.</param>
/// <param name="AfterUserId">
/// The keyset cursor: the last recipient the previous page covered, or <see langword="null"/> for the
/// first page.
/// </param>
[InternalCommandName("MMCA.Notifications.DeliverPushNotificationPage.v1")]
[AuthorizationNotRequired("Scheduled only by SendPushNotificationCommand (which requires its permission) and by the page before it; delivery is system work with no caller of its own.")]
public sealed record DeliverPushNotificationPageInternalCommand(
    PushNotificationIdentifierType PushNotificationId,
    UserIdentifierType? AfterUserId) : IInternalCommand, ITransactional;
