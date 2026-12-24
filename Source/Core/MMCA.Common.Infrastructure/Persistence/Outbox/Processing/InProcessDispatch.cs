using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

/// <summary>
/// The per-event in-process dispatch loop, shared by the two places that dispatch an event in the
/// process that raised it: the save interceptor's fast path (<c>DomainEventSaveChangesInterceptor</c>)
/// and <c>InProcessEventBus</c>. One implementation, so the two cannot drift on how a failing event is
/// settled. Every line is logged through the caller's logger, so it keeps the caller's category.
/// <para>
/// While the handlers run, the origin of the scope that saved is published on the async flow
/// (<see cref="AmbientOrigin.PublishSaver"/>), so a handler that opens its own scope from the root
/// factory runs as the saver's tenant under its correlation id, as it does when the outbox processor
/// delivers the event. It is taken back however the loop ends.
/// </para>
/// </summary>
internal static partial class InProcessDispatch
{
    /// <summary>
    /// Dispatches outbox-backed events one at a time and reports each one's outcome, so the caller
    /// finalizes exactly the events that succeeded (G4-2). Dispatching the whole set in one call
    /// would stop at the first throwing event with nothing marked processed, so the outbox processor
    /// would re-run the handlers of every event BEFORE the failure and the events after it would wait
    /// for a poll they do not need.
    /// <para>
    /// A failure stops only the later events that share the failed event's ordering key
    /// (<see cref="IHasOrderingKey"/>): they are handed to the processor unattempted, behind their
    /// predecessor, because running them now would deliver that key out of order. Unkeyed events and
    /// other keys carry on. The isolation is per event, not per handler, exactly as on the unbacked
    /// path. A cancellation is not a delivery failure and propagates.
    /// </para>
    /// </summary>
    /// <param name="dispatcher">Dispatches one event to its in-process handlers.</param>
    /// <param name="logger">The caller's logger.</param>
    /// <param name="events">The events, in dispatch order.</param>
    /// <param name="entries">The outbox rows backing <paramref name="events"/>, one per event, in the same order.</param>
    /// <param name="saver">The origin of the scope that saved, read once for the batch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entries of the events that succeeded, and of those that failed or were held back.</returns>
    internal static async Task<(IReadOnlyList<OutboxMessage> Delivered, IReadOnlyList<OutboxMessage> Undelivered)> DispatchBackedAsync(
        IDomainEventDispatcher dispatcher,
        ILogger logger,
        IReadOnlyList<IDomainEvent> events,
        IReadOnlyList<OutboxMessage> entries,
        OutboxOrigin saver,
        CancellationToken cancellationToken)
    {
        using var published = AmbientOrigin.PublishSaver(saver);
        List<OutboxMessage> delivered = [with(entries.Count)];
        List<OutboxMessage> undelivered = [];
        HashSet<string>? failedKeys = null;

        for (var i = 0; i < events.Count; i++)
        {
            var domainEvent = events[i];
            var entry = entries[i];

            if (entry.OrderingKey is { } heldKey && failedKeys?.Contains(heldKey) == true)
            {
                undelivered.Add(entry);
                continue;
            }

            try
            {
                await dispatcher.DispatchAsync([domainEvent], cancellationToken).ConfigureAwait(false);
                delivered.Add(entry);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogLocalEventDispatchFailed(logger, domainEvent.GetType().Name, ex);
                undelivered.Add(entry);

                if (entry.OrderingKey is { } failedKey)
                    (failedKeys ??= [with(StringComparer.Ordinal)]).Add(failedKey);
            }
        }

        return (delivered, undelivered);
    }

    /// <summary>
    /// Dispatches events that no outbox row backs (the outbox is off, or the engine is not
    /// relational) one at a time. Nothing retries such an event, so one throwing handler must not
    /// take the later events down with it: each failure is logged at Error, naming the event type,
    /// and the next event still dispatches. The isolation is per event, not per handler: the
    /// dispatcher runs one event's handlers in sequence, so a throwing handler still skips the
    /// handlers registered after it for that same event. A host whose handlers must all run, or run
    /// again, enables the outbox.
    /// </summary>
    /// <param name="dispatcher">Dispatches one event to its in-process handlers.</param>
    /// <param name="logger">The caller's logger.</param>
    /// <param name="events">The events, in dispatch order.</param>
    /// <param name="saver">The origin of the scope that saved, read once for the batch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once every event has been attempted.</returns>
    internal static async Task DispatchUnbackedAsync(
        IDomainEventDispatcher dispatcher,
        ILogger logger,
        IReadOnlyList<IDomainEvent> events,
        OutboxOrigin saver,
        CancellationToken cancellationToken)
    {
        using var published = AmbientOrigin.PublishSaver(saver);

        foreach (var domainEvent in events)
        {
            try
            {
                await dispatcher.DispatchAsync([domainEvent], cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // An unbacked event's handler failure is logged; nothing retries it and the next event must still run
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogUnbackedDispatchFailed(logger, domainEvent.GetType().Name, ex);
            }
        }
    }

    /// <summary>
    /// Clears the lease on the given rows, guarded by the token they were inserted under, so the
    /// processor can take them once the processing delay has elapsed rather than after the full
    /// lease. Best effort: when it fails the rows simply wait out the lease, and a failure here must
    /// not escape work that already committed. <see cref="CancellationToken.None"/> on purpose,
    /// because a dispatch that failed by cancellation still has to hand its rows back.
    /// </summary>
    /// <param name="context">The context whose outbox table holds the rows.</param>
    /// <param name="entries">The rows to hand back.</param>
    /// <param name="leaseToken">The token the rows were leased under, or null when they were inserted unleased.</param>
    /// <param name="logger">The caller's logger.</param>
    /// <returns>A task that completes once the release was attempted.</returns>
    internal static async Task ReleaseLeaseAsync(
        ApplicationDbContext context,
        IReadOnlyList<OutboxMessage> entries,
        Guid? leaseToken,
        ILogger logger)
    {
        if (leaseToken is not { } token || entries.Count == 0)
            return;

        try
        {
            await OutboxFinalizer.ReleaseLeaseAsync(context, entries, token, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Lease release is best-effort: the lease expires on its own
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogLeaseReleaseFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "In-process dispatch of domain event {EventType} failed; the outbox processor will retry it")]
    private static partial void LogLocalEventDispatchFailed(ILogger logger, string eventType, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "In-process domain event {EventType} dispatch failed and no outbox row backs it (outbox disabled or non-relational engine): the event is not retried")]
    private static partial void LogUnbackedDispatchFailed(ILogger logger, string eventType, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not release the outbox lease after a failed in-process dispatch; the outbox processor will retry once the lease expires")]
    private static partial void LogLeaseReleaseFailed(ILogger logger, Exception exception);
}
