using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Caching;

/// <summary><see cref="ICrossServiceKeyProbe"/> over the store behind <see cref="ICacheService"/>.</summary>
/// <remarks>
/// Asks the distributed cache as the host registered it: the HybridCache library catches a failing read
/// itself, and the outage circuit in front of it answers a held-back read as a miss, so neither can
/// report "unreadable". The library stores an entry under its key unchanged and with its lifetime, so
/// presence is all there is to check. A host without a distributed cache keeps its entries in this
/// process, where a read cannot fail.
/// </remarks>
/// <param name="cache">The cache of a host without a distributed store.</param>
/// <param name="keys">The namespace every service of the deployment shares.</param>
/// <param name="sharedStore">The distributed cache, or <see langword="null"/> when the host has none.</param>
internal sealed class CrossServiceKeyProbe(ICacheService cache, CacheKeyNamespace keys, IDistributedCache? sharedStore)
    : ICrossServiceKeyProbe
{
    /// <summary>Builds the probe over the store the host registered.</summary>
    /// <param name="services">The host's services.</param>
    /// <returns>The probe.</returns>
    public static CrossServiceKeyProbe From(IServiceProvider services) => new(
        services.GetRequiredService<ICacheService>(),
        CacheKeyNamespace.CrossServiceFrom(services),
        services.GetService<IDistributedCache>() is { } store and not MemoryDistributedCache ? store : null);

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The key is not a cross-service key.</exception>
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!CrossServiceCacheKeys.IsCrossService(key))
        {
            throw new ArgumentException($"Only a cross-service key ('{CrossServiceCacheKeys.Prefix}...') can be asked for.", nameof(key));
        }

        if (sharedStore is null)
        {
            return (await cache.TryGetAsync<object>(key, cancellationToken).ConfigureAwait(false)).Found;
        }

        var stored = keys.Qualify(string.Concat(HybridCacheService.KeyspaceSegment, key));
        return await sharedStore.GetAsync(stored, cancellationToken).ConfigureAwait(false) is not null;
    }
}
