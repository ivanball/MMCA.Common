using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Notifications.PushNotifications.DTOs;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;

namespace MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;

/// <summary>
/// Handles sending a push notification to all recipients: persists the <see cref="PushNotification"/>
/// audit row and schedules its first <see cref="DeliverPushNotificationPageInternalCommand"/>. The
/// recipient fan-out (inbox rows, the SignalR leg and the native leg) runs page by page in those
/// internal commands (ADR-114), never inside this request.
/// <para>
/// <b>Atomicity.</b> <see cref="SendPushNotificationCommand"/> is <c>ITransactional</c> and the
/// scheduler writes on this request's own unit of work, so the audit row and the first page's queue
/// row commit together or not at all. That is what keeps the dedup short-circuit honest: a committed
/// row always has its delivery queued, so answering a retry of that key with the existing row never
/// hides a send that nothing will deliver. A business failure (no recipients) returns before the
/// first write. The returned notification is <see cref="PushNotificationStatus.Pending"/>; the last
/// delivery page moves it to <see cref="PushNotificationStatus.Sent"/> (or a page whose live leg
/// failed to <see cref="PushNotificationStatus.Failed"/>).
/// </para>
/// <para>
/// <b>Deduplication race.</b> The dedup lookup is a check-then-act: two concurrent sends of one key
/// can both pass it, and the loser fails its first save on the filtered unique index on
/// <c>DedupKey</c>. That failure propagates as the persistence exception (a 409 through
/// <c>DbUpdateExceptionHandler</c>) and the transactional decorator rolls the attempt back; the
/// client's retry is then answered by the dedup lookup with the winner's notification. Recovering
/// in place is not possible here: the failed insert stays tracked (nothing in the Application
/// contract can detach it), so the commit would throw, and on PostgreSQL the unique violation has
/// already aborted the transaction a requery would run in.
/// </para>
/// </summary>
/// <param name="unitOfWork">The unit of work the audit row is written through.</param>
/// <param name="recipientProvider">Counts the recipients at send time.</param>
/// <param name="scheduler">Schedules the first delivery page in this request's transaction.</param>
/// <param name="dtoMapper">Maps the audit row to the response.</param>
/// <param name="logger">Receives the dedup and scheduling lines.</param>
public sealed partial class SendPushNotificationHandler(
    IUnitOfWork unitOfWork,
    INotificationRecipientProvider recipientProvider,
    IInternalCommandScheduler scheduler,
    PushNotificationDTOMapper dtoMapper,
    ILogger<SendPushNotificationHandler> logger) : ICommandHandler<SendPushNotificationCommand, Result<PushNotificationDTO>>
{
    /// <inheritdoc />
    public async Task<Result<PushNotificationDTO>> HandleAsync(
        SendPushNotificationCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Deduplication (opt-in): a retried send carrying the same key must not deliver twice.
        // Whitespace is treated as absent so a blank header cannot claim the single "empty" key. The
        // persisted key is scoped to the sender, so another caller reusing the same client key can
        // neither suppress this send nor be handed this sender's notification.
        string? dedupKey = string.IsNullOrWhiteSpace(command.DedupKey)
            ? null
            : SenderScopedDedupKey(command.SentByUserId, command.DedupKey);
        if (dedupKey is not null)
        {
            PushNotification? alreadySent = await FindByDedupKeyAsync(dedupKey, cancellationToken).ConfigureAwait(false);
            if (alreadySent is not null)
            {
                LogDedupHit(logger, alreadySent.Id, dedupKey);
                return Result.Success(dtoMapper.MapToDTO(alreadySent));
            }
        }

        // Counted here for the audit row and the no-recipients answer; the delivery pages resolve
        // the recipients again, so a recipient added or removed meanwhile is delivered or skipped.
        IReadOnlyList<UserIdentifierType> recipientIds = await recipientProvider
            .GetRecipientUserIdsAsync(cancellationToken).ConfigureAwait(false);

        if (recipientIds.Count == 0)
        {
            return Result.Failure<PushNotificationDTO>(Error.Validation(
                code: "PushNotification.NoRecipients",
                message: "There are no recipients to send the notification to.",
                source: nameof(SendPushNotificationHandler)));
        }

        Result<PushNotification> createResult = PushNotification.Create(
            command.Request.Title,
            command.Request.Body,
            command.SentByUserId,
            recipientIds.Count,
            dedupKey,
            command.Request.ScopeKey);
        if (!createResult.TryGetValue(out var notification))
        {
            return Result.Failure<PushNotificationDTO>(createResult.Errors);
        }

        var repository = unitOfWork.GetRepository<PushNotification, PushNotificationIdentifierType>();
        await repository.AddAsync(notification, cancellationToken).ConfigureAwait(false);

        // A lost race on the DedupKey unique index fails here and propagates (see the class remarks).
        // The save also assigns the id the first page carries.
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        Result<Guid> scheduled = await scheduler
            .ScheduleAsync(new DeliverPushNotificationPageInternalCommand(notification.Id, AfterUserId: null), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (scheduled.IsFailure)
        {
            // Failing the command rolls the audit row back with it, so the client's retry re-runs the
            // whole send instead of being answered by a row with no delivery queued.
            return Result.Failure<PushNotificationDTO>(scheduled.Errors);
        }

        LogDeliveryScheduled(logger, notification.Id, recipientIds.Count);
        return Result.Success(dtoMapper.MapToDTO(notification));
    }

    /// <summary>
    /// Derives the stored deduplication key from the sender and the client key: a hex SHA-256, so it
    /// is always 64 characters (within the column) whatever the client sent.
    /// </summary>
    /// <param name="sentByUserId">The sending user.</param>
    /// <param name="clientKey">The client-supplied key.</param>
    /// <returns>The sender-scoped key.</returns>
    private static string SenderScopedDedupKey(UserIdentifierType sentByUserId, string clientKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{sentByUserId}:{clientKey}"))));

    /// <summary>
    /// Looks up an already-persisted notification by its deduplication key. Uses the read
    /// repository from the unit of work (never an injected <c>IRepository</c>), so the lookup runs
    /// against the same data source as the write above.
    /// </summary>
    private async Task<PushNotification?> FindByDedupKeyAsync(string dedupKey, CancellationToken cancellationToken)
    {
        var readRepository = unitOfWork.GetReadRepository<PushNotification, PushNotificationIdentifierType>();
        IReadOnlyCollection<PushNotification> matches = await readRepository.GetAllAsync(
            [],
            where: n => n.DedupKey == dedupKey,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return matches.FirstOrDefault();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Push notification {NotificationId} accepted for {RecipientCount} recipients; delivery scheduled")]
    private static partial void LogDeliveryScheduled(ILogger logger, PushNotificationIdentifierType notificationId, int recipientCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Push notification {NotificationId} already exists for dedup key {DedupKey}; returning it without sending again")]
    private static partial void LogDedupHit(ILogger logger, PushNotificationIdentifierType notificationId, string dedupKey);
}
