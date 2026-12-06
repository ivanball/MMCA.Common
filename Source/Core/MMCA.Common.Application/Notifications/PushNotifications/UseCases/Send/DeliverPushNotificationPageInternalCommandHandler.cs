using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.UserNotifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications;

namespace MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;

/// <summary>
/// Runs one <see cref="DeliverPushNotificationPageInternalCommand"/>: writes the page's inbox rows,
/// sends the page through the SignalR leg and the native leg (ADR-044), records the outcome on the
/// notification row, and schedules the next page, all in the page's own transaction. The last page
/// (fewer recipients than a full page) moves a still-pending notification to
/// <see cref="PushNotificationStatus.Sent"/>; a page whose live leg throws marks it
/// <see cref="PushNotificationStatus.Failed"/> and delivery carries on with the next page.
/// </summary>
/// <remarks>
/// <para>
/// <b>Safe to re-run.</b> Execution is at-least-once: a host that dies after a page committed and
/// before the processor stamped the row runs that page again. Only a page (this one or a later one)
/// ever writes inbox rows for a recipient past this page's cursor, and every commit of a page also
/// commits the schedule of the next, so finding such a row means this page already committed and its
/// continuation is queued: the re-run completes without writing, sending or scheduling anything.
/// A page that rolled back left nothing behind and runs in full, so the live and native legs are
/// at-least-once while the inbox rows are exactly-once.
/// </para>
/// <para>
/// Each page reads only its own recipients from the provider, as a keyset page after the cursor
/// (<see cref="INotificationRecipientProvider.GetRecipientPageAsync"/>), walked in ascending id order,
/// so a recipient added after the send is delivered when the walk reaches it, and one removed is
/// skipped. A page shorter than the page size is the provider's signal that the walk has reached its
/// end. <see cref="PushNotification.RecipientCount"/> stays the count taken at send time.
/// </para>
/// </remarks>
/// <param name="unitOfWork">The unit of work the page writes through.</param>
/// <param name="recipientProvider">Resolves the recipients the page is cut from.</param>
/// <param name="pushNotificationSender">The live (SignalR) leg.</param>
/// <param name="nativePushSender">The native (OS-level) leg.</param>
/// <param name="scheduler">Schedules the next page in this page's transaction.</param>
/// <param name="settings">The bound notification settings (the page size).</param>
/// <param name="logger">Receives one line per page and per failure.</param>
internal sealed partial class DeliverPushNotificationPageInternalCommandHandler(
    IUnitOfWork unitOfWork,
    INotificationRecipientProvider recipientProvider,
    IPushNotificationSender pushNotificationSender,
    INativePushSender nativePushSender,
    IInternalCommandScheduler scheduler,
    IOptions<NotificationSettings> settings,
    ILogger<DeliverPushNotificationPageInternalCommandHandler> logger)
    : ICommandHandler<DeliverPushNotificationPageInternalCommand, Result>
{
    /// <inheritdoc />
    public async Task<Result> HandleAsync(DeliverPushNotificationPageInternalCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        PushNotification? notification = await unitOfWork
            .GetRepository<PushNotification, PushNotificationIdentifierType>()
            .GetByIdAsync(command.PushNotificationId, [], asTracking: true, cancellationToken)
            .ConfigureAwait(false);
        if (notification is null)
        {
            // Deleted (or past retention) before its delivery finished: nothing left to deliver.
            LogNotificationMissing(logger, command.PushNotificationId);
            return Result.Success();
        }

        if (await PageAlreadyCommittedAsync(command, cancellationToken).ConfigureAwait(false))
        {
            LogPageAlreadyDelivered(logger, command.PushNotificationId);
            return Result.Success();
        }

        int pageSize = settings.Value.DeliveryPageSize;
        List<UserIdentifierType> page = await NextPageAsync(command.AfterUserId, pageSize, cancellationToken).ConfigureAwait(false);
        if (page.Count > 0)
        {
            await DeliverAsync(notification, page, cancellationToken).ConfigureAwait(false);
        }

        if (page.Count < pageSize)
        {
            Complete(notification);
        }
        else
        {
            Result<Guid> scheduled = await scheduler
                .ScheduleAsync(new DeliverPushNotificationPageInternalCommand(notification.Id, page[^1]), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (scheduled.IsFailure)
            {
                // Rolls the page back, so the retry delivers it again rather than ending the walk here.
                return Result.Failure(scheduled.Errors);
            }
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>
    /// Whether an inbox row already exists past this page's cursor (see the class remarks).
    /// Soft-deleted rows count too: they were delivered all the same.
    /// </summary>
    private Task<bool> PageAlreadyCommittedAsync(DeliverPushNotificationPageInternalCommand command, CancellationToken cancellationToken)
    {
        var inbox = unitOfWork.GetRepository<UserNotification, UserNotificationIdentifierType>();
        PushNotificationIdentifierType notificationId = command.PushNotificationId;

        return command.AfterUserId is { } after
            ? inbox.ExistsAsync(u => u.PushNotificationId == notificationId && u.UserId > after, ignoreQueryFilters: true, cancellationToken)
            : inbox.ExistsAsync(u => u.PushNotificationId == notificationId, ignoreQueryFilters: true, cancellationToken);
    }

    /// <summary>
    /// The next page of recipients, read as a keyset page after the cursor. Normalized defensively
    /// (distinct, after the cursor, ascending, at most one page) so a provider that breaks the
    /// ordering contract cannot move the cursor backwards; the normalization touches one page only.
    /// </summary>
    private async Task<List<UserIdentifierType>> NextPageAsync(UserIdentifierType? afterUserId, int pageSize, CancellationToken cancellationToken)
    {
        IReadOnlyList<UserIdentifierType> page = await recipientProvider
            .GetRecipientPageAsync(afterUserId, pageSize, cancellationToken).ConfigureAwait(false);

        IEnumerable<UserIdentifierType> candidates = afterUserId is { } after
            ? page.Where(id => id > after)
            : page;

        return [.. candidates.Distinct().Order().Take(pageSize)];
    }

    /// <summary>Writes the page's inbox rows, then runs the live and native legs for it.</summary>
    private async Task DeliverAsync(PushNotification notification, List<UserIdentifierType> page, CancellationToken cancellationToken)
    {
        await unitOfWork.GetRepository<UserNotification, UserNotificationIdentifierType>()
            .AddRangeAsync(page.Select(userId => UserNotification.Create(userId, notification.Id).Value!), cancellationToken)
            .ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await SendLiveAsync(notification, page, cancellationToken).ConfigureAwait(false);

        // Third channel (ADR-044): OS-level push, reaching devices the SignalR hub cannot (app
        // backgrounded or killed). Best-effort by design: the live leg decides the status, and the
        // default NullNativePushSender keeps this a no-op until a native push adapter is configured.
        await SendNativeAsync(notification, page, cancellationToken).ConfigureAwait(false);

        LogPageDelivered(logger, notification.Id, page.Count);
    }

    /// <summary>
    /// The live leg. The scope key rides in the metadata, so a client viewing another scope can leave
    /// the notification out of its toast and badge. A failure marks the notification failed and does
    /// not stop the page.
    /// </summary>
    private async Task SendLiveAsync(PushNotification notification, List<UserIdentifierType> page, CancellationToken cancellationToken)
    {
        try
        {
            await pushNotificationSender.SendToUsersAsync(
                page,
                notification.Title,
                notification.Body,
                LiveMetadata(notification.ScopeKey),
                cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Do not catch general exception types: delivery failure is non-fatal; the status records it
        catch (Exception ex)
#pragma warning restore CA1031
        {
            notification.MarkAsFailed();
            LogNotificationFailed(logger, notification.Id, ex);
        }
    }

    /// <summary>
    /// The native (OS-level) leg: sends, adds the per-platform outcome to the row, and logs the
    /// Warning with the first failure. Never throws for a delivery failure. The production native-push
    /// alert reads that exception row, so the Warning keeps its exception.
    /// </summary>
    private async Task SendNativeAsync(PushNotification notification, List<UserIdentifierType> page, CancellationToken cancellationToken)
    {
        try
        {
            NativePushOutcome outcome = await nativePushSender.SendToUsersAsync(
                page,
                notification.Title,
                notification.Body,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // An outcome with no per-platform counts and no failure (nothing attempted, or an FCM
            // send that fully succeeded) has nothing to show, so the row stays as it is; a recorded
            // unit without counts therefore always means a failure the sender could not attribute
            // to a platform.
            if (outcome.Android is not null || outcome.Apple is not null || outcome.HasFailures)
            {
                notification.AddNativePushOutcome(
                    outcome.Unit != NativePushDeliveryUnit.None ? outcome.Unit.ToString() : null,
                    outcome.Android?.Sent,
                    outcome.Android?.Failed,
                    outcome.Apple?.Sent,
                    outcome.Apple?.Failed);
            }

            if (outcome.FirstFailure is { } failure)
            {
                LogNativePushFailed(logger, notification.Id, failure);
            }
        }
#pragma warning disable CA1031 // Do not catch general exception types: native delivery is best-effort
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogNativePushFailed(logger, notification.Id, ex);
        }
    }

    /// <summary>Ends the walk: a notification no page marked failed is now sent.</summary>
    private void Complete(PushNotification notification)
    {
        if (notification.Status == PushNotificationStatus.Pending)
        {
            notification.MarkAsSent();
        }

        LogDeliveryComplete(logger, notification.Id, notification.RecipientCount, notification.Status);
    }

    /// <summary>
    /// The live leg's metadata: the scope key under <see cref="NotificationScopeKey.MetadataKey"/> for
    /// a scoped send, and no metadata at all for an unscoped one.
    /// </summary>
    private static Dictionary<string, string>? LiveMetadata(string? scopeKey) =>
        scopeKey is null
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal) { [NotificationScopeKey.MetadataKey] = scopeKey };

    [LoggerMessage(Level = LogLevel.Information, Message = "Push notification {NotificationId} delivered to a page of {PageCount} recipients")]
    private static partial void LogPageDelivered(ILogger logger, PushNotificationIdentifierType notificationId, int pageCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Push notification {NotificationId} delivery complete for {RecipientCount} recipients counted at send time; status {Status}")]
    private static partial void LogDeliveryComplete(ILogger logger, PushNotificationIdentifierType notificationId, int recipientCount, PushNotificationStatus status);

    [LoggerMessage(Level = LogLevel.Error, Message = "Push notification {NotificationId} delivery failed")]
    private static partial void LogNotificationFailed(ILogger logger, PushNotificationIdentifierType notificationId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Push notification {NotificationId} native (OS-level) delivery failed; inbox and SignalR legs unaffected")]
    private static partial void LogNativePushFailed(ILogger logger, PushNotificationIdentifierType notificationId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Push notification {NotificationId} no longer exists; its delivery page has nothing to deliver")]
    private static partial void LogNotificationMissing(ILogger logger, PushNotificationIdentifierType notificationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Push notification {NotificationId} delivery page already committed; re-run completes without delivering again")]
    private static partial void LogPageAlreadyDelivered(ILogger logger, PushNotificationIdentifierType notificationId);
}
