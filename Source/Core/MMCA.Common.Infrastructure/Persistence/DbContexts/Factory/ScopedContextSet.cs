using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Inbox;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

/// <summary>
/// What the factory, the saver and the transaction runner of one scope share: the contexts created so
/// far, one per physical source so every repository of the scope uses the same change tracker, and
/// whether a transaction is active on them.
/// </summary>
/// <remarks>
/// The contexts are handed out as snapshots. Saving and flushing events run handlers,
/// and a handler that reaches a source for the first time adds a context while the caller enumerates.
/// </remarks>
internal sealed class ScopedContextSet : IDisposable, IAsyncDisposable
{
    private readonly Dictionary<DataSourceKey, ApplicationDbContext> _contexts = [];

    /// <summary>
    /// Gets or sets a value indicating whether a transaction is active, so that a context created after
    /// it began joins it.
    /// </summary>
    internal bool TransactionActive { get; set; }

    /// <summary>The contexts, in creation order.</summary>
    /// <returns>A snapshot.</returns>
    internal ApplicationDbContext[] Snapshot() => [.. _contexts.Values];

    /// <summary>The contexts with their sources, in creation order.</summary>
    /// <returns>A snapshot.</returns>
    internal KeyValuePair<DataSourceKey, ApplicationDbContext>[] SnapshotEntries() => [.. _contexts];

    /// <summary>
    /// The contexts with their sources, in the order their writes become durable: creation order, except
    /// that a context holding an inbox row goes last. Saving and committing both follow it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The databases of one scope are written one after the other, with no two-phase commit, and a
    /// durable inbox row (ADR-021) makes the redelivery skip the message's handler. Written last, the
    /// row says that the handler's other databases are already durable. A process that dies before it
    /// leaves the message unmarked, so the message comes again and the idempotent handler finishes.
    /// </para>
    /// <para>
    /// The order cannot cover a database that is written only because the inbox's own database was: the
    /// one a domain event handler reaches when the event was raised by an aggregate stored beside the
    /// inbox row. The message is marked by then. With the outbox on, the event's outbox row was saved
    /// together with the inbox row, leased and unprocessed, and the outbox processor delivers the event
    /// again once the lease expires. That holds for a handler that has saved its work when it returns,
    /// because the row is marked processed right after it. With the outbox off, or for a handler that
    /// leaves its save to this scope, nothing recovers the write.
    /// </para>
    /// </remarks>
    /// <returns>A snapshot.</returns>
    internal KeyValuePair<DataSourceKey, ApplicationDbContext>[] SnapshotInWriteOrder()
    {
        var entries = SnapshotEntries();

        // OrderBy is stable, so the rest keep their creation order.
        return entries.Length < 2 ? entries : [.. entries.OrderBy(entry => HoldsInboxRow(entry.Value))];
    }

    /// <summary>Gets the sources that have a context.</summary>
    internal IReadOnlyCollection<DataSourceKey> Sources => _contexts.Keys;

    /// <summary>Finds the context of a source, or <see langword="null"/>.</summary>
    /// <param name="source">The physical source.</param>
    /// <returns>The scope's context for it.</returns>
    internal ApplicationDbContext? Find(DataSourceKey source) => _contexts.GetValueOrDefault(source);

    /// <summary>Caches the context created for a source.</summary>
    /// <param name="source">The physical source.</param>
    /// <param name="context">Its context.</param>
    internal void Add(DataSourceKey source, ApplicationDbContext context) => _contexts[source] = context;

    /// <summary>
    /// Only a relational engine supports database transactions through the EF provider (Cosmos DB
    /// has no multi-document transactions); transaction operations are skipped for the others.
    /// </summary>
    internal static bool SupportsTransactions(ApplicationDbContext context) =>
        context.Engine.Capabilities.IsRelational;

    internal static bool HasActiveTransaction(ApplicationDbContext context) =>
        context.Database.CurrentTransaction is not null;

    /// <summary>
    /// Whether the context tracks an inbox row, in any state: added before its save, unchanged between
    /// its save and its commit. The row is always added explicitly, so finding it needs no change
    /// detection, which would cost a comparison of every tracked entity.
    /// </summary>
    private static bool HoldsInboxRow(ApplicationDbContext context)
    {
        var tracker = context.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            return tracker.Entries<InboxMessage>().Any();
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    public void Dispose()
    {
        foreach (var context in Snapshot())
            context.Dispose();
        _contexts.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in Snapshot())
            await context.DisposeAsync().ConfigureAwait(false);
        _contexts.Clear();
    }
}
