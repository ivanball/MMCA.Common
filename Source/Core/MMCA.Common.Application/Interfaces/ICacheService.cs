namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Abstraction over a distributed or in-memory cache, supporting key-based and
/// prefix-based operations. Used by <see cref="UseCases.Decorators.CachingCommandDecorator{TCommand,TResult}"/>
/// for automatic cache invalidation after mutations. Counters live in <see cref="ICounterStore"/>,
/// not here: a cache entry written through a get and a set cannot be incremented atomically.
/// </summary>
public interface ICacheService
{
    /// <summary>Retrieves a cached value by key, or <see langword="null"/> if not found.</summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The cached value, or <see langword="null"/> if the key does not exist.</returns>
    Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks a key up and reports whether it was present, separately from the value. Needed for a
    /// value-type <typeparamref name="T"/>, where <see cref="GetAsync{T}"/> answers a miss with
    /// <c>default(T)</c> (<c>0</c>, <see langword="false"/>, <see cref="Guid.Empty"/>) that cannot be
    /// told apart from a cached <c>default(T)</c>.
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the key was present, and its value when it was.</returns>
    /// <remarks>
    /// Every implementation reports real presence: inferring it from a non-null
    /// <see cref="GetAsync{T}"/> result would report a value-type miss as found.
    /// </remarks>
    Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a key from the shared backing store, bypassing any process-local copy. For values whose
    /// change on one replica must be visible to every other replica at once: single-use records (an
    /// OAuth exchange code, a password-reset or email-confirmation token, a second-factor time step)
    /// and flags that another replica can clear or set (the login lockout flag, the soft-deleted-user
    /// marker).
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The value held by the shared store, or <see langword="null"/> if the key does not exist.</returns>
    /// <remarks>
    /// <para>
    /// Use it when the record is consumed or invalidated after one use, so a stale local copy would
    /// let it be used twice: read the record through this member, then remove it. Use it as well for
    /// a flag whose set or clear on one replica must take effect on every replica at once (the
    /// lockout flag and the soft-deleted-user marker read through it). Use
    /// <see cref="GetAsync{T}"/> for everything else; a value that is read many times (a query
    /// result, a replay cache) loses only the local hit rate by coming here.
    /// </para>
    /// <para>
    /// A store with no process-local tier answers it exactly as <see cref="GetAsync{T}"/>; a store with
    /// one (<c>HybridCacheService</c>) reads past it.
    /// </para>
    /// </remarks>
    Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default);

    /// <summary>Stores a value in the cache with an optional expiration.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The value to cache.</param>
    /// <param name="expiration">Optional absolute expiration relative to now; <see langword="null"/> applies the store's configured default duration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetAsync<T>(
        string key,
        T value,
        TimeSpan? expiration = null,
        CancellationToken cancellationToken = default);

    /// <summary>Removes a single cache entry by exact key.</summary>
    /// <param name="key">The cache key to remove.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Removes all cache entries whose keys start with the given prefix.</summary>
    /// <param name="prefix">
    /// The key prefix to match. It must end at a <c>:</c> boundary (for example
    /// <c>"MMCA.Sample.Event:"</c>, the shape every <c>ICacheInvalidating.CachePrefix</c> takes), or be
    /// empty to remove every entry. A prefix that stops mid-segment (<c>"MMCA.Sample.Ev"</c>) is
    /// rejected.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <remarks>
    /// <para>
    /// The boundary rule is what lets the shipped stores invalidate without enumerating the
    /// keyspace: each keeps one generation token per <c>:</c> boundary and folds the tokens into every
    /// stored key, so invalidating a prefix is one write that a mid-segment prefix could not express.
    /// The shipped stores all enforce it, so behavior does not depend on the backend.
    /// </para>
    /// <para>
    /// Callers that must not clear the whole cache guard against an empty prefix themselves, as the
    /// caching command decorator does.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="prefix"/> is non-empty and does not end with <c>:</c>.</exception>
    Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the cached value for <paramref name="key"/>, or invokes <paramref name="factory"/>
    /// and caches its result. Concurrent misses on one key run the factory once per process
    /// (stampede protection), the same shape
    /// <see cref="UseCases.Decorators.CachingQueryDecorator{TQuery,TResult}"/> applies to cacheable
    /// queries.
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">Produces the value when the key is absent.</param>
    /// <param name="expiration">Optional expiration applied to the value the factory produced.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The cached value, or the value the factory produced.</returns>
    /// <remarks>
    /// <para>
    /// Caching is unconditional: whatever the factory returns is stored, including a failed
    /// <see cref="Shared.Abstractions.Result"/> or a <see langword="null"/>-equivalent value. A
    /// caller that must not cache failures has to keep its own read/execute/write sequence, which
    /// is exactly why the caching decorators do NOT route through this member.
    /// </para>
    /// <para>
    /// Stampede protection is best-effort and per process: with several replicas over one shared
    /// cache the factory can still run once per replica. A cluster-wide guarantee would need a
    /// distributed lock and is deliberately not attempted.
    /// </para>
    /// </remarks>
    Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? expiration = null,
        CancellationToken cancellationToken = default);
}
