using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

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
