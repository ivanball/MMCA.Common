using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Domain.Notifications.PushNotifications;

namespace MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;

/// <summary>
/// Marks a notification <see cref="PushNotificationStatus.Failed"/> when one of its delivery pages is
/// dead-lettered. The walk ends at that page: no later page is scheduled, so the recipients after its
/// cursor are not delivered, and without this the notification would stay
/// <see cref="PushNotificationStatus.Pending"/> forever and the organizer would see nothing wrong.
/// </summary>
/// <remarks>
/// <para>
/// Idempotent: marking an already failed notification again changes nothing, and a notification
/// deleted meanwhile is skipped.
/// </para>
/// <para>
/// <b>Requeue.</b> Requeuing the dead-lettered page resumes the walk from its cursor and delivers the
/// remaining recipients, but the notification stays <see cref="PushNotificationStatus.Failed"/>, as it
/// does after a page whose live leg failed: the status records that delivery did not run cleanly,
/// and the inbox rows record who received it.
/// </para>
/// </remarks>
/// <param name="unitOfWork">The unit of work the status change is saved through.</param>
/// <param name="logger">Receives one line per notification marked failed.</param>
internal sealed partial class DeliverPushNotificationPageDeadLetterHandler(
    IUnitOfWork unitOfWork,
    ILogger<DeliverPushNotificationPageDeadLetterHandler> logger)
    : IInternalCommandDeadLetterHandler<DeliverPushNotificationPageInternalCommand>
{
    /// <inheritdoc />
    public async Task HandleAsync(
        DeliverPushNotificationPageInternalCommand command,
        InternalCommandDeadLetterNotice notice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(notice);

        PushNotification? notification = await unitOfWork
            .GetRepository<PushNotification, PushNotificationIdentifierType>()
            .GetByIdAsync(command.PushNotificationId, [], asTracking: true, cancellationToken)
            .ConfigureAwait(false);
        if (notification is null || notification.Status == PushNotificationStatus.Failed)
        {
            return;
        }

        notification.MarkAsFailed();
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        LogMarkedFailed(logger, notification.Id, notice.Reason, notice.Attempts);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Push notification {NotificationId} marked failed: a delivery page was dead-lettered ({Reason}) after {Attempts} attempts, so the remaining recipients were not delivered")]
    private static partial void LogMarkedFailed(ILogger logger, PushNotificationIdentifierType notificationId, string reason, int attempts);
}
