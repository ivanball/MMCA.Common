using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.UseCases.Crud.Restore;

/// <summary>
/// Generic restore command for any aggregate root that publishes
/// <see cref="Domain.Interfaces.IReactivatable"/>: brings one soft-deleted ("removed") row back into
/// the active set. The counterpart of <see cref="DeleteEntityCommand{TEntity, TIdentifierType}"/>,
/// with the same cache eviction: when the host opts into query caching, the aggregate's cached reads
/// are evicted after a successful restore and also when the handler throws.
/// </summary>
/// <typeparam name="TEntity">The entity type to restore.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
/// <param name="Id">The primary key of the removed entity to restore.</param>
public sealed record RestoreEntityCommand<TEntity, TIdentifierType>(TIdentifierType Id) : ICacheInvalidating
    where TIdentifierType : notnull
{
    /// <summary>
    /// Gets the cache key prefix evicted (when the host opts into query caching) after a successful
    /// restore or a throwing handler; a failure result evicts nothing. Defaults to the
    /// aggregate-prefix convention (<c>{entity full name}:</c>). Set it to an empty string to opt
    /// out of invalidation.
    /// </summary>
    public string CachePrefix { get; init; } = EntityCachePrefix.For<TEntity>();
}
