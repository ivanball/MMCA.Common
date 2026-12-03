using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Shared.Concurrency;

namespace MMCA.Common.Infrastructure.Caching;

/// <summary>
/// In-process cache backed by <see cref="IMemoryCache"/>, the cache of a host with no distributed L2.
/// </summary>
/// <remarks>
/// <para>
/// <b>Prefix invalidation uses generation tokens</b>, the model <see cref="HybridCacheService"/> uses
/// (<see cref="CachePrefixGenerations"/>, here with no Redis, so the tokens live in this process).
/// Each stored key folds in the tokens of the key's <c>:</c> boundaries, and
/// <see cref="RemoveByPrefixAsync"/> replaces one token, so every entry under the prefix stops being
/// addressed at once and expires on its own TTL. <see cref="IMemoryCache"/> cannot enumerate its keys,
/// and a generation token needs no key index to stay in agreement with the cache.
/// </para>
/// <para>
/// The cost is memory, not correctness: an invalidated entry stays in the cache, unreachable, until
/// its TTL (<see cref="CacheSettings.DefaultDuration"/> when written without one) or until the entry
/// limit compacts it away. The container builds this store over a cache instance of its own
/// (<see cref="CreateOwned"/>) with <see cref="CacheSettings.MemoryEntryLimit"/> as its size limit
/// and a size of one per entry, so the number of entries is bounded. The host's shared
/// <see cref="IMemoryCache"/> is left unlimited, because the framework's other writers to it set no
/// entry size and would throw under a limit.
/// </para>
/// <para>
/// <b>Reads return the stored instance, never a copy.</b> Nothing is serialized: every caller gets
/// the same object, so a caller that mutates a cached value changes it for every later reader, and a
/// value System.Text.Json cannot round-trip is never noticed here. The two-level store
/// (<see cref="HybridCacheService"/>) serializes through its L2 and hands each reader its own copy.
/// Treat cached values as immutable on both stores.
/// </para>
/// </remarks>
internal sealed class MemoryCacheService : ICacheService, IDisposable
{
    private readonly IMemoryCache _cache;

    /// <summary>The cache instance this store created and must dispose, or <see langword="null"/> when it was given one.</summary>
    private readonly MemoryCache? _ownedCache;

    /// <summary>
    /// Bound <c>Cache</c> section, or the framework defaults when a host builds this service without
    /// one. Supplies the expiration of an entry written without one, as every other store does.
    /// </summary>
    private readonly CacheSettings _settings;

    /// <summary>The process-local generation tokens folded into every stored key.</summary>
    private readonly CachePrefixGenerations _generations;

    /// <summary>
    /// Per-key stripes for <see cref="GetOrCreateAsync{T}"/>'s stampede protection. Per instance: the
    /// service is a singleton, and two instances share no entries to protect.
    /// </summary>
    private readonly KeyedSemaphoreStripe _createLocks = new();

    /// <summary>Initializes a new instance of the <see cref="MemoryCacheService"/> class.</summary>
    /// <param name="cache">The in-process cache.</param>
    /// <param name="settings">The bound <c>Cache</c> section.</param>
    public MemoryCacheService(IMemoryCache cache, IOptions<CacheSettings>? settings = null)
        : this(cache, ownedCache: null, settings)
    {
    }

    private MemoryCacheService(IMemoryCache cache, MemoryCache? ownedCache, IOptions<CacheSettings>? settings)
    {
        ArgumentNullException.ThrowIfNull(cache);

        _cache = cache;
        _ownedCache = ownedCache;
        _settings = settings?.Value ?? new CacheSettings();

        // No Redis: the tokens are authoritative in this process. The logger only ever receives the
        // "invalidation is process-local" warning, which states this store's design rather than a
        // misconfiguration, so it is discarded.
        _generations = new CachePrefixGenerations(
            redis: null,
            CacheKeyNamespace.None,
            _settings.LocalCacheDuration ?? HybridCacheService.LocalCacheDefault,
            NullLogger.Instance);
    }

    /// <summary>
    /// Creates the store over a cache instance of its own, bounded to
    /// <see cref="CacheSettings.MemoryEntryLimit"/> entries. The store disposes that instance.
    /// </summary>
    /// <param name="settings">The bound <c>Cache</c> section.</param>
    /// <returns>The store.</returns>
    internal static MemoryCacheService CreateOwned(IOptions<CacheSettings>? settings)
    {
        var limit = settings?.Value.MemoryEntryLimit ?? CacheSettings.DefaultMemoryEntryLimit;
        var owned = new MemoryCache(new MemoryCacheOptions { SizeLimit = limit });
        return new MemoryCacheService(owned, owned, settings);
    }

    /// <inheritdoc />
    public void Dispose() => _ownedCache?.Dispose();

    /// <inheritdoc />
    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        var (found, value) = await TryGetAsync<T>(key, cancellationToken).ConfigureAwait(false);
        return found ? value : default;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Matches on the stored object rather than using the generic <c>TryGetValue&lt;T&gt;</c>, which
    /// performs an unchecked cast and throws when a key is reused under a different
    /// <typeparamref name="T"/>; a type mismatch (or a stored null) is a clean miss.
    /// </remarks>
    public async Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        var storedKey = await StoredKeyAsync(key, cancellationToken).ConfigureAwait(false);
        return _cache.TryGetValue(storedKey, out var stored) && stored is T typed ? (true, typed) : (false, default);
    }

    /// <inheritdoc />
    /// <remarks>This store has no tier other than the process, so it is the shared store.</remarks>
    public Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default) =>
        GetAsync<T>(key, cancellationToken);

    /// <inheritdoc />
    public async Task SetAsync<T>(
        string key,
        T value,
        TimeSpan? expiration = null,
        CancellationToken cancellationToken = default)
    {
        var storedKey = await StoredKeyAsync(key, cancellationToken).ConfigureAwait(false);
        // Size 1 per entry, so an owned cache's size limit counts entries. A cache with no limit
        // ignores it.
        _cache.Set(storedKey, value, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = expiration ?? _settings.DefaultDuration,
            Size = 1,
        });
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        var storedKey = await StoredKeyAsync(key, cancellationToken).ConfigureAwait(false);
        _cache.Remove(storedKey);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Replaces the prefix's generation token, so every entry under it is a miss from now on. The
    /// prefix is checked against the same boundary contract <see cref="HybridCacheService"/>
    /// enforces (empty, or ending in <c>:</c>).
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="prefix"/> is non-empty and does not end with <c>:</c>.</exception>
    public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        CachePrefixContract.EnsureBoundary(prefix);
        return _generations.InvalidateAsync(prefix, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Get, then the key's stripe, then a double-check, then factory and set. Presence comes from
    /// <see cref="TryGetAsync{T}"/>, so a cached <c>default(T)</c> of a value type counts as a hit.
    /// </remarks>
    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? expiration = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);

        // Fast path: no lock on a hit.
        var (found, cached) = await TryGetAsync<T>(key, cancellationToken).ConfigureAwait(false);
        if (found)
            return cached!;

        using (await _createLocks.AcquireAsync(key, cancellationToken).ConfigureAwait(false))
        {
            // Double-check: the caller that held the stripe has populated the key by now, so the
            // waiters read the fresh entry instead of re-running the factory.
            (found, cached) = await TryGetAsync<T>(key, cancellationToken).ConfigureAwait(false);
            if (found)
                return cached!;

            var created = await factory(cancellationToken).ConfigureAwait(false);
            await SetAsync(key, created, expiration, cancellationToken).ConfigureAwait(false);
            return created;
        }
    }

    /// <summary>The key an entry is stored under: the caller's key plus its generation suffix.</summary>
    /// <param name="key">The caller-supplied key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The stored key.</returns>
    private async ValueTask<string> StoredKeyAsync(string key, CancellationToken cancellationToken)
    {
        var suffix = await _generations.SuffixAsync(key, cancellationToken).ConfigureAwait(false);
        return string.Concat(key, suffix);
    }
}
