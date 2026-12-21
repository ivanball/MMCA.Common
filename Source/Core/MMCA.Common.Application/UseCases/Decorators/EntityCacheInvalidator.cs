using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// The <see cref="IEntityCacheInvalidator"/>: evicts one entity's cached reads for the tenant of the
/// calling scope, building the prefix with the same <see cref="TenantCacheKey.Scope"/> the caching
/// decorators use, so the key a read was stored under and the key an eviction removes cannot differ.
/// </summary>
/// <remarks>
/// <para>
/// Best effort, as <see cref="CachingCommandDecorator{TCommand, TResult}"/> is: a cache failure is
/// logged at warning level and swallowed, so a cache outage never fails the work that changed the
/// entity, and anything left behind expires on its own TTL. The one thing that propagates is the
/// caller's own cancellation. A host with no <see cref="ICacheService"/> registered has nothing to
/// evict, so the call does nothing.
/// </para>
/// <para>
/// Like the decorator it evicts twice: once now, and once after a short delay, because a read that
/// missed the cache before the change committed can still be running against the old state and
/// store its result after the first eviction. The delayed pass runs detached from the caller;
/// <see cref="ICacheService"/> is a singleton, so it outlives the scope safely.
/// </para>
/// </remarks>
internal sealed partial class EntityCacheInvalidator(
    ICacheService? cacheService = null,
    ITenantContext? tenantContext = null,
    ILogger<EntityCacheInvalidator>? logger = null) : IEntityCacheInvalidator
{
    private readonly ILogger _logger = logger ?? NullLogger<EntityCacheInvalidator>.Instance;

    /// <summary>
    /// Gets or sets the delay before the second eviction. Internal so tests can shorten it.
    /// </summary>
    internal TimeSpan ReInvalidationDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the detached second eviction of the latest call. Internal so tests can await it.
    /// </summary>
    internal Task InvalidationFollowUp { get; private set; } = Task.CompletedTask;

    /// <inheritdoc />
    public async Task InvalidateAsync<TEntity>(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (cacheService is null)
        {
            return;
        }

        // Scoped to the tenant this scope runs as, exactly as the query decorator scoped the keys
        // it wrote. With no tenant resolved the prefix is the unscoped one, so only entries cached
        // with no tenant are evicted, never a tenant's.
        var cachePrefix = TenantCacheKey.Scope(tenantContext, EntityCachePrefix.For<TEntity>());
        var entityName = typeof(TEntity).Name;

        try
        {
            await cacheService.RemoveByPrefixAsync(cachePrefix, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Do not catch general exception types: eviction is best-effort and must never fail the work that changed the entity
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCacheInvalidationFailed(_logger, cachePrefix, entityName, ex);
        }

        // Scheduled even when the first eviction failed, so a transient failure gets its retry.
        InvalidationFollowUp = ReInvalidateAfterDelayAsync(cacheService, cachePrefix, entityName);
    }

    private async Task ReInvalidateAfterDelayAsync(ICacheService cache, string cachePrefix, string entityName)
    {
        try
        {
            await Task.Delay(ReInvalidationDelay, CancellationToken.None).ConfigureAwait(false);
            await cache.RemoveByPrefixAsync(cachePrefix, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Do not catch general exception types: re-invalidation is best-effort and runs detached from the caller
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCacheInvalidationFailed(_logger, cachePrefix, entityName, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Cache invalidation failed for prefix '{CachePrefix}' of entity '{EntityName}'; stale entries expire on their own TTL")]
    private static partial void LogCacheInvalidationFailed(
        ILogger logger,
        string cachePrefix,
        string entityName,
        Exception exception);
}
