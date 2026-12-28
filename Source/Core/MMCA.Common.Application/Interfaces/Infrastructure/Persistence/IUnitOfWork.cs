using MMCA.Common.Domain.Entities;

namespace MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

/// <summary>
/// Coordinates persistence across multiple repositories within a single database context.
/// <see cref="SaveChangesAsync"/> persists all pending changes and dispatches local domain events
/// raised by tracked aggregates (after commit when a transaction is open; integration events are
/// left to the outbox when it is enabled on a relational engine, and dispatched in-process with the
/// rest when it is off or the engine has no outbox table (Cosmos)).
/// </summary>
public interface IUnitOfWork : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Gets a read-write repository for an aggregate root entity.
    /// Only aggregate roots can be directly persisted.
    /// </summary>
    /// <typeparam name="TEntity">The aggregate root entity type.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
    /// <returns>A typed repository instance.</returns>
    IRepository<TEntity, TIdentifierType> GetRepository<TEntity, TIdentifierType>()
        where TEntity : AuditableAggregateRootEntity<TIdentifierType>
        where TIdentifierType : notnull;

    /// <summary>
    /// Gets a read-only repository for any entity (including non-aggregate entities).
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
    /// <returns>A typed read-only repository instance.</returns>
    IReadRepository<TEntity, TIdentifierType> GetReadRepository<TEntity, TIdentifierType>()
        where TEntity : AuditableBaseEntity<TIdentifierType>
        where TIdentifierType : notnull;

    /// <summary>
    /// Persists all pending changes and dispatches local domain events (after commit when a
    /// transaction is open; integration events are left to the outbox when it is enabled on a
    /// relational engine, and dispatched in-process with the rest when it is off or the engine has no
    /// outbox table (Cosmos)).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of state entries written to the database.</returns>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Signals that the next <see cref="SaveChangesAsync"/> may include entities that carry
    /// explicit values for store-generated keys (e.g., rows imported from an external system).
    /// On an engine that refuses such a value unless it is switched on per table, the save
    /// pipeline does that around those inserts; on every other engine the inserts need no switch.
    /// On every engine, such an entity that was never stored is inserted even when it was only added to
    /// the collection of an already stored parent.
    /// The flag is automatically cleared after the save completes.
    /// </summary>
    void RequestExplicitKeyInsert();

    /// <summary>
    /// Executes <paramref name="operation"/> inside a database transaction, wrapped by the
    /// active execution strategy so that retrying strategies (e.g.
    /// <c>SqlServerRetryingExecutionStrategy</c>) can retry the entire transaction as a
    /// single retriable unit. On success the transaction is committed; on exception it is
    /// rolled back before the exception propagates, and so it is when the operation returns a failed
    /// <see cref="MMCA.Common.Shared.Abstractions.Result"/>.
    /// <para>
    /// The commit does not save the operation's work: save it before returning. The one exception is
    /// an internal-command row scheduled after the last save, which is saved just before the commit.
    /// Any other change still tracked at that point throws <see cref="InvalidOperationException"/>
    /// and rolls the unit back, because committing would silently discard it.
    /// </para>
    /// </summary>
    /// <typeparam name="TResult">The type returned by the operation.</typeparam>
    /// <param name="operation">The work to execute inside the transaction.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<TResult> ExecuteInTransactionAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default);
}
