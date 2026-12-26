using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

/// <summary>
/// Runs an operation inside one transaction per source: the execution strategy and its retries, begin,
/// commit, rollback, a commit whose outcome is unknown, and the work owed only after a commit (deferred
/// events, the wake of the internal-command processor). The contract and its reasons are on
/// <see cref="DbContextFactory.ExecuteInTransactionAsync{TResult}"/>.
/// </summary>
/// <param name="contexts">The scope's contexts, and whether a transaction is active on them.</param>
/// <param name="saver">Saves the commands enrolled in the unit, just before its commit.</param>
internal sealed partial class TransactionRunner(ScopedContextSet contexts, UnitOfWorkSaver saver)
{
    /// <summary>Runs the operation as one transactional unit, or inside the unit already running.</summary>
    /// <typeparam name="TResult">The operation's result type.</typeparam>
    /// <param name="operation">The unit's work, re-run whole on a transient failure.</param>
    /// <param name="startContext">Creates the context a transaction starts on when the scope has none.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The operation's result.</returns>
    internal async Task<TResult> ExecuteAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        Func<ApplicationDbContext> startContext,
        CancellationToken cancellationToken)
    {
        // Re-entrant call: join the transaction the outer call already opened instead of starting a
        // second one. Only the OUTERMOST call may begin, commit, roll back, or flush deferred events;
        // an inner commit would make the outer scope's earlier work durable ahead of its own
        // decision, turning a nested call into a silent partial commit. Without this, an
        // ITransactional command whose handler also opens a transaction would hit an
        // InvalidOperationException from EF instead.
        if (contexts.TransactionActive)
            return await operation(cancellationToken).ConfigureAwait(false);

        // Use the execution strategy from the first active transactional context
        // (typically SQL Server). If none exists yet, create one for a source this host uses so
        // the strategy is available before the handler's first repository call.
        var context = contexts.Snapshot().FirstOrDefault(ScopedContextSet.SupportsTransactions)
            ?? startContext();

        var attempt = 0;
        TransactionCommitAmbiguousException? commitFailure = null;
        var strategy = context.Database.CreateExecutionStrategy();

        var outcome = await strategy.ExecuteAsync(async ct =>
        {
            if (attempt++ > 0)
                ResetForRetry();

            var (value, failure) = await RunTransactionalAttemptAsync(operation, ct).ConfigureAwait(false);
            commitFailure = failure;
            return value;
        }, cancellationToken).ConfigureAwait(false);

        // Thrown out here, past the strategy, on purpose. The strategy decides retriability by
        // walking an exception's WHOLE inner chain, so a wrapper carrying the transient commit
        // error would still be retried; returning normally is the only way to guarantee the
        // delegate is not re-entered after a commit whose outcome is unknown.
        if (commitFailure is not null)
            throw commitFailure;

        return outcome;
    }

    /// <summary>Opens a transaction on every active context that supports one and has none.</summary>
    /// <param name="cancellationToken">Ends the wait for a connection.</param>
    /// <returns>A task representing the start of every transaction.</returns>
    private async Task BeginTransactionAsync(CancellationToken cancellationToken)
    {
        contexts.TransactionActive = true;

        // Skip contexts that already carry a transaction, symmetrically with commit and rollback.
        // EF throws InvalidOperationException on a second transaction for the same connection,
        // and GetDbContext already enlists late-created contexts, so a context can legitimately be
        // mid-transaction by the time this runs.
        foreach (var context in contexts.Snapshot().Where(ScopedContextSet.SupportsTransactions).Where(c => !ScopedContextSet.HasActiveTransaction(c)).ToArray())
            await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one attempt of the transactional unit: begin, operate, then commit or roll back.
    /// </summary>
    /// <returns>
    /// The operation's result, plus the commit failure when the commit phase threw. A commit
    /// failure is RETURNED rather than thrown so the execution strategy sees a completed attempt
    /// and cannot re-run the operation against a commit that may already be durable.
    /// </returns>
    private async Task<(TResult Value, TransactionCommitAmbiguousException? CommitFailure)> RunTransactionalAttemptAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            // Inside the try: a start that fails or is cancelled while it waits for a connection must
            // not leave the scope marked as transactional, or its next unit would join a transaction
            // that does not exist.
            await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var result = await operation(cancellationToken).ConfigureAwait(false);

            if (result is Result { IsFailure: true })
            {
                // Business failure: atomicity over partial persistence. RollbackTransaction
                // also drops any deferred event dispatch (the events' outbox rows roll back
                // with the data, so nothing may be delivered).
                RollbackTransaction();
                return (result, null);
            }

            // A throw from here is caught below and rolls the whole unit back.
            await FlushEnrolledCommandsBeforeCommitAsync(cancellationToken).ConfigureAwait(false);

            var commitFailure = TryCommit();
            if (commitFailure is not null)
                return (result, commitFailure);

            // Wake the processor for internal commands enrolled in this unit: they are durable only
            // now, and without the wake they would wait for the next poll. Released before the event
            // flush so a throwing in-process handler cannot swallow it.
            EnrolledCommandWake.Release(contexts.Snapshot());

            // Deliver events only now that the data is durable: in-process handlers must
            // never act on state that could still roll back. Snapshot first: a handler that
            // reaches a not-yet-materialized source adds to the set while we enumerate.
            foreach (var committedContext in contexts.Snapshot())
            {
                await DomainEventSaveChangesInterceptor.FlushDeferredAsync(committedContext, cancellationToken)
                    .ConfigureAwait(false);
            }

            return (result, null);
        }
        catch
        {
            // Cancellation and failure alike: the connection may already be closed or the
            // transaction zombied by the very fault being reported, so the rollback is best-effort.
            // A throwing rollback must never replace the original exception, or the execution
            // strategy would judge retriability on the rollback error instead of the transient one.
            AbandonOpenTransactions();
            throw;
        }
    }

    /// <summary>
    /// Applies the commit rule to whatever the operation left tracked but unsaved. An internal
    /// command scheduled while the transaction is open is only ENROLLED on the context (it commits
    /// with the caller's change or not at all), so when every pending entry is such an enrolled row
    /// the unit is saved here, inside the transaction, and the row commits with the rest. Any other
    /// unsaved change throws: committing would silently discard it while the unit reports success,
    /// the same loss <see cref="UnitOfWorkSaver.SaveChangesAsync"/> already refuses at the end of a save.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the flush.</returns>
    private async Task FlushEnrolledCommandsBeforeCommitAsync(CancellationToken cancellationToken)
    {
        var dirty = contexts.SnapshotEntries()
            .Where(entry => entry.Value.ChangeTracker.HasChanges())
            .ToArray();

        if (dirty.Length == 0)
            return;

        var unsavedOther = dirty
            .SelectMany(entry => entry.Value.ChangeTracker.Entries()
                .Where(e => e.State is not EntityState.Unchanged and not EntityState.Detached
                    && !(e.State == EntityState.Added && e.Entity is InternalCommandMessage))
                .Select(e => $"{entry.Key}: {e.Metadata.ClrType.Name} ({e.State})"))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (unsavedOther.Length > 0)
        {
            throw new InvalidOperationException(
                "The transactional unit finished with unsaved changes still tracked: "
                + string.Join(", ", unsavedOther)
                + ". Committing would have discarded them while reporting success; save them before the operation returns.");
        }

        await saver.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Commits every enlisted context in turn, returning the failure instead of throwing it and
    /// recording what each physical source did. Commits are sequential and independent (no
    /// two-phase commit), so a failure part-way through leaves earlier sources durable; naming them
    /// is what makes the partial state observable to the caller who owns the replay.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> on success, otherwise the ambiguity carrying the provider's failure
    /// and the per-source outcome.
    /// </returns>
    private TransactionCommitAmbiguousException? TryCommit()
    {
        contexts.TransactionActive = false;

        // Snapshot before committing anything: this order IS the commit order, so the entries past
        // the failing one are exactly what AbandonOpenTransactions rolls back. A context that holds an
        // inbox row commits last (SnapshotInWriteOrder).
        var enlisted = contexts.SnapshotInWriteOrder()
            .Where(entry => ScopedContextSet.SupportsTransactions(entry.Value) && ScopedContextSet.HasActiveTransaction(entry.Value))
            .Select(entry => (Source: entry.Key.ToString(), Context: entry.Value))
            .ToArray();

        var committed = new List<string>(enlisted.Length);

        for (var index = 0; index < enlisted.Length; index++)
        {
            var (source, context) = enlisted[index];

            try
            {
                context.Database.CommitTransaction();
            }
#pragma warning disable CA1031 // Any commit failure becomes a TransactionCommitAmbiguousException naming what committed and what rolled back
            catch (Exception ex)
#pragma warning restore CA1031
            {
                var rolledBack = enlisted[(index + 1)..].Select(entry => entry.Source).ToArray();
                AbandonOpenTransactions();
                return new TransactionCommitAmbiguousException(ex, committed, source, rolledBack);
            }

            committed.Add(source);
        }

        return null;
    }

    /// <summary>
    /// Discards everything the previous, aborted attempt left behind before the execution strategy
    /// re-runs the operation: tracked entity state (so Added entities are not inserted once per
    /// attempt) and any deferred event dispatch.
    /// </summary>
    private void ResetForRetry()
    {
        foreach (var context in contexts.Snapshot())
        {
            DropDeferredWork(context);
            context.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Forgets everything owed to a transaction that did not commit: the deferred in-process event
    /// dispatch and the processor wake owed by internal commands enrolled in it.
    /// </summary>
    /// <param name="context">The context whose transaction rolled back or was abandoned.</param>
    private static void DropDeferredWork(ApplicationDbContext context)
    {
        DomainEventSaveChangesInterceptor.DropDeferred(context);
        EnrolledCommandWake.Drop(context);
    }
}
