namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Evicts the cached reads of one entity from code that runs outside the command pipeline: an
/// integration event consumer, a scheduled job, a background service. Inside the pipeline a command
/// declares <see cref="UseCases.Markers.ICacheInvalidating"/> instead and
/// <see cref="UseCases.Decorators.CachingCommandDecorator{TCommand,TResult}"/> evicts for it.
/// </summary>
/// <remarks>
/// <para>
/// Cached reads are keyed per tenant, so a caller holding only <see cref="ICacheService"/> cannot
/// build the key the read was stored under, and its <see cref="ICacheService.RemoveByPrefixAsync"/>
/// call misses with no error. This service builds the same tenant-scoped prefix the caching
/// decorators use, from the tenant resolved in the calling scope.
/// </para>
/// <para>
/// Scoped: resolve it from the scope the work runs in. A scope with no resolved tenant evicts only
/// the entries cached with no tenant, never a tenant's.
/// </para>
/// </remarks>
public interface IEntityCacheInvalidator
{
    /// <summary>
    /// Evicts every cached read whose key starts with the entity's prefix
    /// (<see cref="UseCases.Markers.EntityCachePrefix.For{TEntity}"/>), for the tenant of the calling scope.
    /// Best effort, as the command decorator's eviction is: a cache failure is logged, not thrown.
    /// </summary>
    /// <typeparam name="TEntity">The entity whose cached reads are evicted.</typeparam>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the eviction has been attempted.</returns>
    Task InvalidateAsync<TEntity>(CancellationToken cancellationToken = default);
}
