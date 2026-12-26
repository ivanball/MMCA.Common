using System.Data;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.Interceptors;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

/// <summary>
/// Saves every context of a scope as one unit of work: the order of the saves, the per-table rounds of
/// an explicit-key insert, and the check that nothing was left unsaved.
/// </summary>
/// <param name="contexts">The scope's contexts.</param>
/// <param name="currentUserService">Supplies the user id used for audit stamps on save.</param>
internal sealed class UnitOfWorkSaver(ScopedContextSet contexts, ICurrentUserService currentUserService)
{
    /// <summary>
    /// When <see langword="true"/>, <see cref="SaveChangesAsync"/> lets each context's engine find
    /// the Added entities carrying explicit store-generated key values and switch its explicit-key
    /// toggle on per table where the engine needs one. Reset after each save.
    /// </summary>
    private bool _explicitKeyInsertRequested;

    /// <inheritdoc cref="DbContextFactory.RequestExplicitKeyInsert" />
    internal void RequestExplicitKeyInsert() => _explicitKeyInsertRequested = true;

    /// <inheritdoc cref="DbContextFactory.SaveChangesAsync" />
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Table and schema names are derived from EF model metadata, not user input.")]
    internal async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var explicitKeyInsertRequested = _explicitKeyInsertRequested;
        _explicitKeyInsertRequested = false;

        var result = 0;
        var saved = new HashSet<ApplicationDbContext>();

        // The next context is picked from a fresh snapshot each time: saving dispatches domain events
        // in-process, and a handler that resolves a repository for a source not yet materialized calls
        // GetDbContext, which adds to the set. A context added that way is still saved, and before one
        // that holds an inbox row (SnapshotInWriteOrder). Each context is saved once and a scope has at
        // most one per source, so the loop ends.
        while (contexts.SnapshotInWriteOrder().Select(entry => entry.Value).FirstOrDefault(c => !saved.Contains(c)) is { } context)
        {
            saved.Add(context);

            if (explicitKeyInsertRequested)
                MarkNeverStoredChildrenAsAdded(context);

            result += explicitKeyInsertRequested && context.Engine.ExplicitKeyInsert is { } dialect
                ? await SaveWithExplicitKeyInsertAsync(context, dialect, cancellationToken).ConfigureAwait(false)
                : await context.SaveChangesAsync(currentUserService.UserId, cancellationToken).ConfigureAwait(false);
        }

        // Every cached context must be clean by the time the unit of work returns; anything still
        // tracked here is silently lost: a handler changed a context that was already saved.
        // Read-only contexts and the outbox finalizer leave nothing tracked, so a clean scope never
        // trips this.
        var unsaved = contexts.SnapshotEntries()
            .Where(entry => entry.Value.ChangeTracker.HasChanges())
            .Select(entry => entry.Key.ToString())
            .ToArray();

        if (unsaved.Length > 0)
        {
            throw new InvalidOperationException(
                "The unit of work finished with unsaved changes still tracked on: "
                + string.Join(", ", unsaved)
                + ". A domain event handler changed a context that had already been saved; those changes would have been discarded.");
        }

        return result;
    }

    /// <inheritdoc cref="DbContextFactory.SaveChanges" />
    internal int SaveChanges()
    {
        var result = 0;
        // One snapshot in write order: the sync path dispatches nothing in-process, so no handler adds
        // a context while the others are saved.
        foreach (var (_, context) in contexts.SnapshotInWriteOrder())
            result += context.SaveChanges(currentUserService.UserId);
        return result;
    }

    /// <summary>
    /// Marks as Added every tracked entity whose store-generated key was set by the import but which no
    /// store ever wrote.
    /// </summary>
    /// <remarks>
    /// A child added to the collection of an already stored parent is found by change detection, and EF
    /// reads a set value on a store-generated key as "this row exists": it tracks the child as Modified
    /// and the save updates zero rows. The row version tells the two apart: every stored row has one, and
    /// an entity built in memory has none. An engine without a row version (Cosmos) never generates a
    /// key either, so it has nothing to correct.
    /// </remarks>
    /// <param name="context">The context about to be saved.</param>
    private static void MarkNeverStoredChildrenAsAdded(ApplicationDbContext context)
    {
        // Materialized first: changing a state while the tracker is enumerated is not supported.
        var neverStored = context.ChangeTracker.Entries<IRowVersioned>()
            .Where(entry => entry.State is EntityState.Modified or EntityState.Unchanged
                && entry.Entity.RowVersion.Length == 0
                && entry.Metadata.FindProperty(nameof(IRowVersioned.RowVersion)) is { IsConcurrencyToken: true }
                && entry.Metadata.FindPrimaryKey() is { Properties: [{ ValueGenerated: ValueGenerated.OnAdd }] })
            .ToList();

        foreach (var entry in neverStored)
            entry.State = EntityState.Added;
    }

    /// <summary>
    /// Saves changes for a context whose engine needs a per-table toggle before it accepts explicit
    /// values for a store-generated key. Groups such entities by table and saves each group
    /// separately with the toggle on, respecting SQL Server's constraint that only one table may have
    /// <c>IDENTITY_INSERT ON</c> at a time per session.
    /// </summary>
    private async Task<int> SaveWithExplicitKeyInsertAsync(
        ApplicationDbContext context,
        IExplicitKeyInsertDialect dialect,
        CancellationToken cancellationToken)
    {
        var explicitKeyGroups = dialect.FindGroups(context);

        if (explicitKeyGroups.Count == 0)
            return await context.SaveChangesAsync(currentUserService.UserId, cancellationToken).ConfigureAwait(false);

        // One round per table, principals first: the change tracker's order is the order rows were
        // added, which says nothing about foreign keys (see ExplicitKeyInsertRoundOrder).
        var saveOrder = ExplicitKeyInsertRoundOrder.Order(
            [.. explicitKeyGroups.Select(g => (IReadOnlyCollection<IReadOnlyEntityType>)[.. g.Entries.Select(e => e.Metadata).Distinct()])]);
        explicitKeyGroups = [.. saveOrder.Select(i => explicitKeyGroups[i])];

        int result = 0;
        var allExplicitKeyEntries = explicitKeyGroups.SelectMany(g => g.Entries).ToHashSet();

        // The toggle is SESSION state. With no ambient transaction EF opens and closes the
        // connection around every command, so nothing guarantees the INSERT runs on the session
        // that ran the toggle (the connection goes back to the pool in between). Pin one session for
        // the whole save by opening the connection here; an already-open connection (an ambient
        // transaction, or a caller that opened it) is left exactly as it was found.
        var openedConnection = false;
        if (context.Database.GetDbConnection().State != ConnectionState.Open)
        {
            await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            openedConnection = true;
        }

        try
        {
            result += await SaveExplicitKeyGroupsAsync(context, dialect, explicitKeyGroups, allExplicitKeyEntries, cancellationToken).ConfigureAwait(false);

            // Final save for any remaining changes (entities without explicit keys, updates, etc.)
            if (context.ChangeTracker.HasChanges())
            {
                result += await context.SaveChangesAsync(currentUserService.UserId, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (openedConnection)
                await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Saves each explicit-key group in its own round with the engine's toggle switched on, then
    /// off. The caller pins the connection so every round's toggle and INSERT share one session.
    /// </summary>
    private async Task<int> SaveExplicitKeyGroupsAsync(
        ApplicationDbContext context,
        IExplicitKeyInsertDialect dialect,
        IReadOnlyList<ExplicitKeyInsertGroup> explicitKeyGroups,
        HashSet<EntityEntry> allExplicitKeyEntries,
        CancellationToken cancellationToken)
    {
        int result = 0;

        foreach (var group in explicitKeyGroups)
        {
            // Temporarily hide entries from OTHER explicit-key tables so they are not included in
            // this round's batch (avoids the one-table-at-a-time constraint).
            var savedStates = allExplicitKeyEntries.Except(group.Entries)
                .Where(e => e.State == EntityState.Added)
                .Select(e => (Entry: e, OriginalState: e.State))
                .ToList();

            foreach (var (entry, _) in savedStates)
                entry.State = EntityState.Unchanged;

            // The hidden rows are not written this round, so their domain events must not be
            // captured this round either: capture serializes an event to the outbox and clears it
            // from the aggregate, which would publish an event for a row inserted a round later.
            // The exclusion names exactly the hidden entries. A state-based filter (skip every
            // Unchanged aggregate) would also drop events legitimately raised on an already-saved
            // aggregate, which is how the identity module publishes registration events.
            DomainEventSaveChangesInterceptor.BeginCaptureExclusion(
                context,
                [.. savedStates.Select(s => s.Entry.Entity)]);

            // try/finally: a failed save must not leave the toggle on for the pooled connection,
            // nor leave the hidden entries stuck in the Unchanged state (they would be silently
            // dropped from any retried save).
            try
            {
                // Schema/table identifiers come from EF model metadata (entityType.GetSchema()/GetTableName()), not user input, and the toggle statement cannot take a parameterized identifier
                await context.Database.ExecuteSqlRawAsync(
                    dialect.BuildToggleSql(group.Schema, group.Table, enable: true),
                    cancellationToken).ConfigureAwait(false);

                var toggleOffSql = dialect.BuildToggleSql(group.Schema, group.Table, enable: false);
                int saved;
                try
                {
                    saved = await context.SaveChangesAsync(currentUserService.UserId, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort on the failure path: the session may already be gone (the same
                    // fault that failed the save), and a throw from the toggle-off would replace the
                    // save's real exception, hiding a transient error from the execution strategy.
                    await TryToggleOffAsync(context, toggleOffSql).ConfigureAwait(false);
                    throw;
                }

                await context.Database.ExecuteSqlRawAsync(toggleOffSql, CancellationToken.None).ConfigureAwait(false);
                result += saved;
            }
            finally
            {
                DomainEventSaveChangesInterceptor.EndCaptureExclusion(context);

                foreach (var (entry, originalState) in savedStates)
                    entry.State = originalState;
            }
        }

        return result;
    }

    /// <summary>
    /// Switches the explicit-key toggle off without letting a failure escape, for the path where the
    /// save already failed and its exception is the one that must be reported.
    /// </summary>
    private static async Task TryToggleOffAsync(ApplicationDbContext context, string toggleOffSql)
    {
        try
        {
            await context.Database.ExecuteSqlRawAsync(toggleOffSql, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best-effort toggle-off on the failure path: the save's own failure is the one reported
        catch
#pragma warning restore CA1031
        {
            // Swallowed so the save's failure is the one reported; disposal releases the session.
        }
    }
}
