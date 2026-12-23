using System.Buffers;
using Microsoft.Extensions.Caching.Distributed;

namespace MMCA.Common.Infrastructure.Redis;

/// <summary>
/// The distributed cache behind the two-level cache of a host with Redis: the registered one, with
/// each command sent through the connection's <see cref="RedisOutageGuard"/>.
/// </summary>
/// <remarks>
/// <para>
/// It sits below <c>HybridCache</c> because that library catches a failing distributed cache itself,
/// so nothing above it can tell an outage from a miss. A read that is held back is answered as a miss,
/// which is what the library makes of a failing read, without an error entry per read. A write or
/// removal that is held back throws, as it does when the server is unreachable.
/// </para>
/// <para>
/// The library calls the asynchronous members only, so the synchronous ones pass straight through.
/// </para>
/// </remarks>
/// <param name="inner">The registered distributed cache.</param>
/// <param name="guard">The guard of its connection.</param>
internal class OutageAwareDistributedCache(IDistributedCache inner, RedisOutageGuard guard) : IDistributedCache
{
    /// <summary>The service key the two-level cache resolves this cache by.</summary>
    internal const string ServiceKey = "MMCA.Common.HybridCache.L2";

    /// <summary>
    /// The library's own bookkeeping keys. It reads "everything was invalidated at" once, when the
    /// cache is first used, and takes a failed read as "now", which disables every older entry for the
    /// life of the process, deleted-user markers included. These reads are therefore always sent.
    /// </summary>
    private const string LibraryKeyPrefix = "__MSFT_HCT__";

    /// <summary>Wraps a distributed cache, keeping its buffer interface when it has one.</summary>
    /// <param name="inner">The registered distributed cache.</param>
    /// <param name="guard">The guard of its connection.</param>
    /// <returns>The guarded cache.</returns>
    public static IDistributedCache Wrap(IDistributedCache inner, RedisOutageGuard guard) =>
        inner is IBufferDistributedCache buffered
            ? new Buffered(buffered, guard)
            : new OutageAwareDistributedCache(inner, guard);

    /// <inheritdoc />
    public byte[]? Get(string key) => inner.Get(key);

    /// <inheritdoc />
    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
        MayRead(key, guard, token)
            ? await guard.SendAlwaysAsync(() => inner.GetAsync(key, token)).ConfigureAwait(false)
            : null;

    /// <inheritdoc />
    public void Refresh(string key) => inner.Refresh(key);

    /// <inheritdoc />
    public async Task RefreshAsync(string key, CancellationToken token = default)
    {
        if (MayRead(key, guard, token))
        {
            await guard.SendAlwaysAsync(() => AnswerAsync(inner.RefreshAsync(key, token))).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Remove(string key) => inner.Remove(key);

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken token = default) =>
        guard.SendAsync(() => AnswerAsync(inner.RemoveAsync(key, token)), token);

    /// <inheritdoc />
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => inner.Set(key, value, options);

    /// <inheritdoc />
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
        guard.SendAsync(() => AnswerAsync(inner.SetAsync(key, value, options, token)), token);

    private static bool MayRead(string key, RedisOutageGuard guard, CancellationToken token)
    {
        // Before the circuit is asked, so a caller that gave up never takes the probe.
        token.ThrowIfCancellationRequested();
        return key.StartsWith(LibraryKeyPrefix, StringComparison.Ordinal) || guard.MaySend();
    }

    private static async Task<bool> AnswerAsync(Task command)
    {
        await command.ConfigureAwait(false);
        return true;
    }

    /// <summary>The same guard over a cache that also exchanges buffers, which saves the library a copy per call.</summary>
    /// <param name="inner">The registered distributed cache.</param>
    /// <param name="guard">The guard of its connection.</param>
    private sealed class Buffered(IBufferDistributedCache inner, RedisOutageGuard guard)
        : OutageAwareDistributedCache(inner, guard), IBufferDistributedCache
    {
        private readonly IBufferDistributedCache _inner = inner;
        private readonly RedisOutageGuard _guard = guard;

        /// <inheritdoc />
        public bool TryGet(string key, IBufferWriter<byte> destination) => _inner.TryGet(key, destination);

        /// <inheritdoc />
        public async ValueTask<bool> TryGetAsync(string key, IBufferWriter<byte> destination, CancellationToken token = default) =>
            MayRead(key, _guard, token)
            && await _guard.SendAlwaysAsync(() => _inner.TryGetAsync(key, destination, token).AsTask()).ConfigureAwait(false);

        /// <inheritdoc />
        public void Set(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options) =>
            _inner.Set(key, value, options);

        /// <inheritdoc />
        public async ValueTask SetAsync(
            string key,
            ReadOnlySequence<byte> value,
            DistributedCacheEntryOptions options,
            CancellationToken token = default) =>
            await _guard.SendAsync(() => AnswerAsync(_inner.SetAsync(key, value, options, token).AsTask()), token).ConfigureAwait(false);
    }
}
