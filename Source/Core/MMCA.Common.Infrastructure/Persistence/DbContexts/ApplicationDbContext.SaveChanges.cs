using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using StackExchange.Profiling;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

public abstract partial class ApplicationDbContext
{
    /// <summary>
    /// Saves all pending changes with auditing and domain event dispatch.
    /// Sets <see cref="CurrentSaveUserId"/> so interceptors can stamp audit fields,
    /// then delegates to <c>base.SaveChangesAsync</c> which triggers the interceptor pipeline.
    /// </summary>
    /// <param name="userId">The current user's ID for audit stamps, or <see langword="null"/> for system operations.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of state entries written to the database.</returns>
    public async Task<int> SaveChangesAsync(UserIdentifierType? userId, CancellationToken cancellationToken = default)
    {
        using var step = MiniProfiler.Current?.Step("MMCA.Common.Infrastructure.ApplicationDbContext: SaveChangesAsync");
        CurrentSaveUserId = userId;
        try
        {
            return await base.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Reset so a later plain base.SaveChangesAsync on this instance (e.g. an internal
            // outbox write) cannot silently reuse the previous caller's identity for its stamps.
            CurrentSaveUserId = null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs change detection once per save (see <see cref="DetectChangesOnce"/>). When the change trail
    /// is on and the save inserts an audited row whose key the database assigns, and no transaction is
    /// open, the save runs inside a transaction of its own (see <see cref="SaveWithKeyFixUpTransactionAsync"/>),
    /// so the trail row's key fix-up commits with the data it describes.
    /// </remarks>
    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        using var detection = DetectChangesOnce();

        if (NeedsKeyFixUpTransaction())
            return await SaveWithKeyFixUpTransactionAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);

        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronous counterpart of <see cref="SaveChangesAsync(UserIdentifierType?, CancellationToken)"/>:
    /// stamps audit fields with <paramref name="userId"/> through the same interceptor pipeline.
    /// The sync path cannot dispatch events in-process; captured events are delivered by the
    /// outbox processor instead (see <see cref="DomainEventSaveChangesInterceptor"/>).
    /// </summary>
    /// <param name="userId">The current user's ID for audit stamps, or <see langword="null"/> for system operations.</param>
    /// <returns>The number of state entries written to the database.</returns>
    public int SaveChanges(UserIdentifierType? userId)
    {
        CurrentSaveUserId = userId;
        try
        {
            return base.SaveChanges();
        }
        finally
        {
            CurrentSaveUserId = null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs change detection once per save, and opens a transaction for the change trail's key fix-up
    /// exactly as the asynchronous overload does.
    /// </remarks>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        using var detection = DetectChangesOnce();

        if (NeedsKeyFixUpTransaction())
            return SaveWithKeyFixUpTransaction(acceptAllChangesOnSuccess);

        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <summary>
    /// Whether this save must open its own transaction so the change trail's store-generated-key
    /// fix-up (one statement AFTER the insert) commits atomically with the insert. Only when the trail
    /// is registered, the engine is relational, nobody already opened a transaction (an
    /// <c>ITransactional</c> command, an explicit one, or an ambient <c>TransactionScope</c>, all of
    /// which the fix-up simply joins), the caller has not switched automatic transactions off, and an
    /// audited insert, or an item added to an audited owner's collection, really has a temporary key. Every other save keeps EF's own implicit transaction
    /// and costs nothing extra.
    /// </summary>
    private bool NeedsKeyFixUpTransaction() =>
        _auditTrailRegistered
        && Engine.Capabilities.IsRelational
        && Database.CurrentTransaction is null
        && System.Transactions.Transaction.Current is null
        && Database.AutoTransactionBehavior != AutoTransactionBehavior.Never
        && AuditTrail.AuditTrailSaveChangesInterceptor.HasPendingGeneratedKeys(this);

    /// <summary>
    /// Saves inside a transaction opened INSIDE the execution strategy (a retrying strategy, SQL
    /// Server's included, refuses a user-initiated transaction opened outside it), with acceptance
    /// deferred until the commit succeeds, the shape EF documents for a retriable unit: a transient
    /// failure of the insert or the fix-up rolls the attempt back and the strategy re-runs it against
    /// changes still pending.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The commit itself is never retried, for the reason <see cref="Factory.DbContextFactory.ExecuteInTransactionAsync{TResult}"/>
    /// gives: its outcome is unknowable, and re-running a possibly-durable insert duplicates it. A
    /// commit failure surfaces as <see cref="Factory.TransactionCommitAmbiguousException"/>, thrown
    /// past the strategy so it cannot re-enter. In-process event dispatch deferred by the open
    /// transaction is flushed only after a successful commit and dropped otherwise.
    /// </para>
    /// <para>
    /// Every failure re-arms the change trail's discard of its staged rows
    /// (<see cref="AuditTrail.AuditTrailSaveChangesInterceptor.MarkCaptureAbandoned"/>), so a retry,
    /// or the caller's next save, writes each trail row once.
    /// </para>
    /// </remarks>
    private async Task<int> SaveWithKeyFixUpTransactionAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
    {
        Factory.TransactionCommitAmbiguousException? commitFailure = null;
        var strategy = Database.CreateExecutionStrategy();

        var saved = await strategy.ExecuteAsync(
            async ct =>
            {
                var transaction = await Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                int count;
                try
                {
                    count = await base.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Disposing rolls back. Best-effort, so the strategy judges retriability on the
                    // save's own error, never on a rollback that failed because of it.
                    AbandonKeyFixUpAttempt();
                    await DisposeBestEffortAsync(transaction).ConfigureAwait(false);
                    throw;
                }

                commitFailure = await TryCommitAsync(transaction, ct).ConfigureAwait(false);
                await DisposeBestEffortAsync(transaction).ConfigureAwait(false);
                return count;
            },
            cancellationToken).ConfigureAwait(false);

        if (commitFailure is not null)
            throw commitFailure;

        if (acceptAllChangesOnSuccess)
            ChangeTracker.AcceptAllChanges();

        await DomainEventSaveChangesInterceptor.FlushDeferredAsync(this, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    /// <summary>Synchronous counterpart of <see cref="SaveWithKeyFixUpTransactionAsync"/>.</summary>
    private int SaveWithKeyFixUpTransaction(bool acceptAllChangesOnSuccess)
    {
        Factory.TransactionCommitAmbiguousException? commitFailure = null;
        var strategy = Database.CreateExecutionStrategy();

        var saved = strategy.Execute(() =>
        {
            var transaction = Database.BeginTransaction();
            int count;
            try
            {
                count = base.SaveChanges(acceptAllChangesOnSuccess: false);
            }
            catch
            {
                AbandonKeyFixUpAttempt();
                DisposeBestEffort(transaction);
                throw;
            }

            commitFailure = TryCommit(transaction);
            DisposeBestEffort(transaction);
            return count;
        });

        if (commitFailure is not null)
            throw commitFailure;

        if (acceptAllChangesOnSuccess)
            ChangeTracker.AcceptAllChanges();

        // The synchronous path dispatches nothing in-process (see DomainEventSaveChangesInterceptor),
        // so there is no deferred work to flush.
        return saved;
    }

    /// <summary>
    /// Commits the fix-up transaction, turning a failure into the ambiguity it is rather than letting
    /// the execution strategy see a retriable error.
    /// </summary>
    private async Task<Factory.TransactionCommitAmbiguousException?> TryCommitAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
#pragma warning disable CA1031 // Any commit failure becomes a TransactionCommitAmbiguousException, never a retry
        catch (Exception ex)
#pragma warning restore CA1031
        {
            AbandonKeyFixUpAttempt();
            return new Factory.TransactionCommitAmbiguousException(ex, [], DataSourceKey.ToString(), []);
        }
    }

    /// <summary>Synchronous counterpart of <see cref="TryCommitAsync"/>.</summary>
    private Factory.TransactionCommitAmbiguousException? TryCommit(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            transaction.Commit();
            return null;
        }
#pragma warning disable CA1031 // Any commit failure becomes a TransactionCommitAmbiguousException, never a retry
        catch (Exception ex)
#pragma warning restore CA1031
        {
            AbandonKeyFixUpAttempt();
            return new Factory.TransactionCommitAmbiguousException(ex, [], DataSourceKey.ToString(), []);
        }
    }

    /// <summary>
    /// Ends the fix-up transaction without letting a failure escape: after a failed save it is the
    /// rollback, which may fail for the same reason the save did, and after the commit there is
    /// nothing left to undo. Either way the error that matters has already been reported.
    /// </summary>
    private static async Task DisposeBestEffortAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A failed rollback or dispose leaves nothing to recover; the save's own outcome is the one reported
        catch
#pragma warning restore CA1031
        {
            // The server ends an abandoned transaction when the connection is reclaimed.
        }
    }

    /// <summary>Synchronous counterpart of <see cref="DisposeBestEffortAsync"/>.</summary>
    private static void DisposeBestEffort(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            transaction.Dispose();
        }
#pragma warning disable CA1031 // A failed rollback or dispose leaves nothing to recover; the save's own outcome is the one reported
        catch
#pragma warning restore CA1031
        {
            // The server ends an abandoned transaction when the connection is reclaimed.
        }
    }

    /// <summary>
    /// Forgets what a failed attempt owed: its deferred in-process dispatch (the rows it described
    /// rolled back or may not exist) and the trail rows it staged (re-armed for discard).
    /// </summary>
    private void AbandonKeyFixUpAttempt()
    {
        DomainEventSaveChangesInterceptor.DropDeferred(this);
        AuditTrail.AuditTrailSaveChangesInterceptor.MarkCaptureAbandoned(this);
    }

    /// <summary>
    /// Runs change detection once, then suppresses automatic detection for the rest of the save.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ChangeTracker.Entries&lt;T&gt;()</c> triggers a full <c>DetectChanges</c> on every call and
    /// memoizes nothing. Up to four interceptors scan the tracker from <c>SavingChanges</c> (audit,
    /// tenant, domain-event and change-trail:
    /// <see cref="Interceptors.AuditSaveChangesInterceptor"/> over <c>IAuditableEntity</c>,
    /// <see cref="Interceptors.TenantSaveChangesInterceptor"/> over <c>ITenantEntity</c>,
    /// <see cref="Interceptors.DomainEventSaveChangesInterceptor"/> over <c>IAggregateRoot</c>, and
    /// <see cref="AuditTrail.AuditTrailSaveChangesInterceptor"/> over every entry), and EF then
    /// detects again on its own before building the save. A save therefore paid one
    /// O(tracked entities x properties) snapshot comparison per scan, plus EF's own, where one suffices.
    /// </para>
    /// <para>
    /// Detecting up front and suppressing the rest is safe because everything the interceptors do
    /// afterwards bypasses detection anyway: the audit interceptor writes through
    /// <c>entry.Property(...).CurrentValue</c>, and the domain-event interceptor adds outbox rows
    /// through <c>Add</c>. Both take effect immediately on the entry. The previous setting is
    /// restored on the way out, so a caller that had already disabled auto-detect keeps its choice
    /// and never gets an unexpected detection pass.
    /// </para>
    /// </remarks>
    private DetectChangesScope DetectChangesOnce()
    {
        var previous = ChangeTracker.AutoDetectChangesEnabled;
        if (previous)
            ChangeTracker.DetectChanges();

        ChangeTracker.AutoDetectChangesEnabled = false;
        return new DetectChangesScope(ChangeTracker, previous);
    }

    private readonly struct DetectChangesScope(ChangeTracker changeTracker, bool previousSetting) : IDisposable
    {
        public void Dispose() => changeTracker.AutoDetectChangesEnabled = previousSetting;
    }
}
