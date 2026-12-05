using Microsoft.Extensions.Caching.Distributed;
using MMCA.Common.AI.Chat;

namespace MMCA.Common.AI.Tests;

/// <summary>
/// The response cache writes with no expiry of its own, so the wrapper is what bounds an entry's
/// life. An expiry a caller did set is that caller's decision, and the wrapper keeps it.
/// </summary>
public sealed class NamespacedDistributedCacheTests
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task SetAsync_GivesAnEntryWithNoExpiryTheConfiguredLifetime()
    {
        var inner = new OptionsRecordingCache();
        var cache = new NamespacedDistributedCache(inner, "app:ai:", Lifetime);

        await cache.SetAsync("key", [1], new DistributedCacheEntryOptions(), TestContext.Current.CancellationToken);

        inner.LastKey.Should().Be("app:ai:key");
        inner.LastOptions!.AbsoluteExpirationRelativeToNow.Should().Be(Lifetime);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("absolute")]
    [InlineData("sliding")]
    public void Set_KeepsAnExpiryTheCallerSet(string expiry)
    {
        var options = expiry switch
        {
            "relative" => new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30) },
            "absolute" => new DistributedCacheEntryOptions { AbsoluteExpiration = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            _ => new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(30) },
        };
        var inner = new OptionsRecordingCache();
        var cache = new NamespacedDistributedCache(inner, "app:ai:", Lifetime);

        cache.Set("key", [1], options);

        inner.LastKey.Should().Be("app:ai:key");
        inner.LastOptions.Should().BeSameAs(options);
    }

    /// <summary>Records the key and options of the last write; reads find nothing.</summary>
    private sealed class OptionsRecordingCache : IDistributedCache
    {
        public string? LastKey { get; private set; }

        public DistributedCacheEntryOptions? LastOptions { get; private set; }

        public byte[]? Get(string key) => null;

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult<byte[]?>(null);

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            LastKey = key;
            LastOptions = options;
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }

        public void Refresh(string key)
        {
            // Nothing to refresh: the fake stores nothing.
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key)
        {
            // Nothing to remove: the fake stores nothing.
        }

        public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;
    }
}
