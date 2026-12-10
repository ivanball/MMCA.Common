using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Notifications;
using MMCA.Common.Shared.Notifications.PushNotifications;

namespace MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;

/// <summary>
/// Command to send a push notification to all recipients.
/// Embeds the <see cref="SendPushNotificationRequest"/> for automatic FluentValidation via
/// <see cref="ICommandWithRequest{TRequest}"/>.
/// <para>
/// <b>Transactional on purpose.</b> The handler writes the audit row and schedules the first
/// <see cref="DeliverPushNotificationPageInternalCommand"/> on the same unit of work, so without a
/// transaction a fault between the two leaves a committed notification row carrying
/// <see cref="DedupKey"/> that nothing ever delivers: every retry with that key then short-circuits
/// on the dedup lookup and reports success forever. Under <see cref="ITransactional"/> the failed
/// attempt rolls back whole, so the retry re-runs the send. No sender call runs inside this
/// transaction: the delivery pages make them, each in its own.
/// </para>
/// </summary>
public sealed record SendPushNotificationCommand(
    SendPushNotificationRequest Request,
    UserIdentifierType SentByUserId) : ICommandWithRequest<SendPushNotificationRequest>, ITransactional, IRequiresPermission
{
    /// <summary>
    /// Gets the permission every hop checks: <see cref="NotificationPermissions.Manage"/>, the one the
    /// send endpoint's policy already requires.
    /// </summary>
    public string Permission => NotificationPermissions.Manage;

    /// <summary>
    /// Gets an optional deduplication key for the send (typically the caller's
    /// <c>Idempotency-Key</c> header). When present, a send whose key has already been seen
    /// returns the existing notification instead of creating a second one and sending again,
    /// so a retried request cannot deliver the same notification twice. When null (the default, and
    /// what the send endpoint passes when the request carries no key) every send creates a new
    /// notification. The key is
    /// scoped to the sender: the handler stores and looks up a SHA-256 of <c>{SentByUserId}:{key}</c>,
    /// so two senders reusing one client key never collide (and the stored value always fits the
    /// column).
    /// </summary>
    public string? DedupKey { get; init; }
}
