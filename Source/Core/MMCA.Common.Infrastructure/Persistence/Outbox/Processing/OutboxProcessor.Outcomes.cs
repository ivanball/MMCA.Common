using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

public sealed partial class OutboxProcessor
{
    /// <summary>
    /// Records one row's outcome: a delivered row joins the batch's stamp buffer (written by
    /// <see cref="FlushDeliveredAsync"/>), a failed row's retry state is written now
    /// (<see cref="RecordFailureOutcomeAsync"/>).
    /// </summary>
    private Task RecordOutcomeAsync(
        ApplicationDbContext context,
        ClaimedBatch batch,
        OutboxMessage message,
        bool delivered,
        CancellationToken cancellationToken)
    {
        if (!delivered)
        {
            return RecordFailureOutcomeAsync(context, message, batch.LockToken, cancellationToken);
        }

        batch.PendingStamps.Add(message);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Persists one failed row's retry state.
    /// <para>
    /// A shutdown signalled while the row was in flight must not cost the row its recorded attempt,
    /// so once the batch token is cancelled the outcome is written under its own short budget
    /// (<see cref="ShutdownStampTimeout"/>) instead, and the shutdown then continues by rethrowing
    /// the cancellation. A failure of that last write is logged rather than allowed to replace the
    /// propagating <see cref="OperationCanceledException"/> (the polling loop recognizes shutdown by
    /// that exception type), and the budget is short rather than <see cref="CancellationToken.None"/>,
    /// so a dead connection cannot hold host shutdown open until the command timeout. Without a
    /// shutdown a database failure propagates.
    /// </para>
    /// </summary>
    private async Task RecordFailureOutcomeAsync(
        ApplicationDbContext context,
        OutboxMessage message,
        Guid lockToken,
        CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RecordFailureAsync(context, message, lockToken, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The shutdown arrived during the write itself. The guarded update is idempotent, so
                // it is simply written again under the shutdown budget.
            }
        }

        await RecordFailureOnShutdownAsync(context, message, lockToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes one failed row's retry state under the shutdown budget, logging (never throwing) a
    /// failure so it cannot replace the cancellation, which is then rethrown so the shutdown continues.
    /// </summary>
    private async Task RecordFailureOnShutdownAsync(
        ApplicationDbContext context,
        OutboxMessage message,
        Guid lockToken,
        CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(ShutdownStampTimeout, _timeProvider);
        try
        {
            await RecordFailureAsync(context, message, lockToken, budget.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best-effort stamp at shutdown: the row is retried on the next start
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogShutdownStampFailed(logger, message.Id, ex);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Stamps the buffered delivered rows processed with one set-based update per chunk of
    /// <see cref="MaxIdsPerStatement"/> ids, guarded by the lock token and sharing one
    /// <c>ProcessedOn</c> value (the flush time). A row another replica has re-claimed under a new
    /// token (possible only after this replica's lease expired mid-dispatch) is not matched, so its
    /// stale stamp is dropped rather than overwriting the new owner's record. When fewer rows are
    /// stamped than buffered, one query finds the rows that carry the token. The tracked instances
    /// are then synced the way <see cref="StampAsync"/> syncs one row (stamped rows accepted, the
    /// rest detached), and the processed count, dispatch lag and success log are emitted for the
    /// stamped rows only. Each chunk leaves the buffer once synced, so a retried flush never stamps
    /// or counts a row twice.
    /// </summary>
    private async Task FlushDeliveredAsync(
        ApplicationDbContext context,
        ClaimedBatch batch,
        CancellationToken cancellationToken)
    {
        var pending = batch.PendingStamps;
        var lockToken = batch.LockToken;
        var outbox = context.Set<OutboxMessage>();

        while (pending.Count > 0)
        {
            var chunk = pending.GetRange(0, Math.Min(pending.Count, MaxIdsPerStatement));
            var ids = chunk.ConvertAll(m => m.Id);
            var processedOn = _timeProvider.GetUtcNow().UtcDateTime;

            var stamped = await outbox
                .Where(m => ids.Contains(m.Id) && m.LockToken == lockToken)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.ProcessedOn, processedOn), cancellationToken)
                .ConfigureAwait(false);

            // A stamped row no longer satisfies the claim predicate (ProcessedOn is set), so no other
            // replica can take it between the update and this read.
            HashSet<Guid>? stampedIds = null;
            if (stamped < ids.Count)
            {
                var matched = await outbox.AsNoTracking()
                    .Where(m => ids.Contains(m.Id) && m.LockToken == lockToken)
                    .Select(m => m.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                stampedIds = [.. matched];
            }

            foreach (var message in chunk)
            {
                SyncDelivered(context, message, processedOn, stampedIds?.Contains(message.Id) ?? true);
            }

            pending.RemoveRange(0, chunk.Count);
        }
    }

    /// <summary>
    /// Flushes the buffered delivered rows on an early exit from the batch (a shutdown, or a failed
    /// write), under <see cref="ShutdownStampTimeout"/>. A failure is logged and never thrown, so it
    /// cannot replace the exception already propagating (the polling loop recognizes shutdown by the
    /// <see cref="OperationCanceledException"/> type), and the short budget keeps a dead connection
    /// from holding host shutdown open until the command timeout.
    /// </summary>
    private async Task FlushDeliveredOnExitAsync(ApplicationDbContext context, ClaimedBatch batch)
    {
        if (batch.PendingStamps.Count == 0)
        {
            return;
        }

        using var budget = new CancellationTokenSource(ShutdownStampTimeout, _timeProvider);
        try
        {
            await FlushDeliveredAsync(context, batch, budget.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best-effort flush on exit: unstamped rows are redelivered, and deduplicated where the consumer inbox is enabled
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogExitStampFailed(logger, batch.PendingStamps.Count, ex);
        }
    }

    /// <summary>
    /// Syncs one flushed row with the database. A stamped row carries its <c>ProcessedOn</c> into the
    /// tracker as unchanged and records the processed count, the dispatch lag and the success log
    /// line; a row whose token no longer matched is detached, so nothing later writes it through the
    /// change tracker without the guard.
    /// </summary>
    private void SyncDelivered(ApplicationDbContext context, OutboxMessage message, DateTime processedOn, bool stamped)
    {
        var entry = context.Entry(message);
        if (!stamped)
        {
            LogLeaseLost(logger, message.Id);
            entry.State = EntityState.Detached;
            return;
        }

        message.ProcessedOn = processedOn;
        entry.OriginalValues.SetValues(entry.CurrentValues);
        entry.State = EntityState.Unchanged;

        var eventTypeTag = new KeyValuePair<string, object?>("event_type", message.EventType);
        OutboxMetrics.ProcessedCounter.Add(1, eventTypeTag);

        // End-to-end delivery lag in seconds. Clamped at zero: OccurredOn is stamped by the writing
        // host and ProcessedOn by this one, so clock skew between them must not publish a negative
        // duration into the histogram.
        OutboxMetrics.DispatchLagHistogram.Record(
            Math.Max((processedOn - message.OccurredOn).TotalSeconds, 0),
            eventTypeTag);

        LogMessageProcessed(logger, message.Id, message.EventType);
    }

    /// <summary>
    /// Persists a failed row's retry state (count, last error, the backoff lease, and the dead-letter
    /// stamp and reason when the failure was terminal, all set in memory by the failure handling),
    /// guarded by the lock token.
    /// </summary>
    private Task RecordFailureAsync(
        ApplicationDbContext context,
        OutboxMessage message,
        Guid lockToken,
        CancellationToken cancellationToken)
    {
        var retryCount = message.RetryCount;
        var lastError = message.LastError;
        var lockedUntil = message.LockedUntil;
        var deadLetteredOn = message.DeadLetteredOn;
        var deadLetterReason = message.DeadLetterReason;

        return StampAsync(
            context,
            message,
            lockToken,
            guarded => guarded.ExecuteUpdateAsync(
                s => s.SetProperty(m => m.RetryCount, retryCount)
                      .SetProperty(m => m.LastError, lastError)
                      .SetProperty(m => m.LockedUntil, lockedUntil)
                      .SetProperty(m => m.DeadLetteredOn, deadLetteredOn)
                      .SetProperty(m => m.DeadLetterReason, deadLetterReason),
                cancellationToken));
    }

    /// <summary>
    /// Writes one row's outcome as a set-based update guarded by the lock token: once another
    /// replica has re-claimed the row under a new token (possible only after this replica's lease
    /// expired mid-dispatch), this update matches nothing and drops its stale outcome rather than
    /// overwriting the record of the replica that has since taken the row. An expired lease nobody
    /// has re-claimed still carries this token, so the outcome is stamped. The tracked instance is
    /// then synced (accepted when stamped, detached when not), so nothing later writes the outcome
    /// through the change tracker without the guard.
    /// </summary>
    /// <param name="context">The cycle scope's context holding the row.</param>
    /// <param name="message">The tracked row, already carrying its outcome in memory.</param>
    /// <param name="lockToken">This batch's claim token, which the update is guarded by.</param>
    /// <param name="update">Applies the outcome to the guarded query.</param>
    private async Task StampAsync(
        ApplicationDbContext context,
        OutboxMessage message,
        Guid lockToken,
        Func<IQueryable<OutboxMessage>, Task<int>> update)
    {
        var guarded = context.Set<OutboxMessage>()
            .Where(m => m.Id == message.Id && m.LockToken == lockToken);

        var stamped = await update(guarded).ConfigureAwait(false);

        var entry = context.Entry(message);
        if (stamped == 0)
        {
            LogLeaseLost(logger, message.Id);
            entry.State = EntityState.Detached;
            return;
        }

        entry.OriginalValues.SetValues(entry.CurrentValues);
        entry.State = EntityState.Unchanged;
    }
}
