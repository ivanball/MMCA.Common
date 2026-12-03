using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Shared.Concurrency;

namespace MMCA.Common.Infrastructure.Tests.Caching;

/// <summary>
/// Covers <see cref="MemoryCacheService"/>'s
/// <see cref="ICacheService.GetOrCreateAsync{T}(string, Func{CancellationToken, Task{T}}, TimeSpan?, CancellationToken)"/>:
/// get, the key's stripe, a double-check, then factory and set. These cases covered the interface's
/// default member before every member of <see cref="ICacheService"/> became abstract.
/// </summary>
public sealed class MemoryCacheServiceGetOrCreateTests : IDisposable
{
    /// <summary>Guards the choreographed tests against hanging the run if the stripe misbehaves.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly EvictionSignalingMemoryCache _memory = new();
    private readonly MemoryCacheService _cache;

    public MemoryCacheServiceGetOrCreateTests() =>
        _cache = new MemoryCacheService(_memory, Options.Create(new CacheSettings { DefaultDuration = TimeSpan.FromMinutes(1) }));

    public void Dispose()
    {
        _cache.Dispose();
        _memory.Dispose();
    }

    // -- Hit path --
    [Fact]
    public async Task GetOrCreateAsync_WhenTheKeyIsCached_ReturnsItWithoutInvokingTheFactory()
    {
        await _cache.SetAsync("k", "cached", cancellationToken: TestContext.Current.CancellationToken);

        var factoryCalls = 0;
        var result = await _cache.GetOrCreateAsync<string>(
            "k",
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                return Task.FromResult("fresh");
            },
            cancellationToken: TestContext.Current.CancellationToken);

        result.Should().Be("cached");
        factoryCalls.Should().Be(0);
    }

    // -- Miss path --
    [Fact]
    public async Task GetOrCreateAsync_OnAMiss_InvokesTheFactoryAndCachesTheResult()
    {
        var result = await _cache.GetOrCreateAsync(
            "k",
            _ => Task.FromResult("fresh"),
            cancellationToken: TestContext.Current.CancellationToken);

        result.Should().Be("fresh");
        (await _cache.GetAsync<string>("k", TestContext.Current.CancellationToken)).Should().Be("fresh");
    }

    [Fact]
    public async Task GetOrCreateAsync_AppliesTheExpirationToTheCreatedEntry()
    {
        await _cache.GetOrCreateAsync(
            "k",
            _ => Task.FromResult("fresh"),
            TimeSpan.FromMinutes(7),
            TestContext.Current.CancellationToken);

        _memory.AdvanceClock(TimeSpan.FromMinutes(6));
        (await _cache.GetAsync<string>("k", TestContext.Current.CancellationToken)).Should().Be("fresh");

        _memory.AdvanceClock(TimeSpan.FromMinutes(2));
        (await _cache.GetAsync<string>("k", TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task GetOrCreateAsync_WithNoExpiration_AppliesTheStoreDefault()
    {
        await _cache.GetOrCreateAsync(
            "k",
            _ => Task.FromResult("fresh"),
            cancellationToken: TestContext.Current.CancellationToken);

        _memory.AdvanceClock(TimeSpan.FromSeconds(61));

        (await _cache.GetAsync<string>("k", TestContext.Current.CancellationToken)).Should().BeNull(
            "the store applies its own default duration when the caller supplies none");
    }

    [Fact]
    public async Task GetOrCreateAsync_WithoutAFactory_Throws() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _cache.GetOrCreateAsync<string>("k", factory: null!, cancellationToken: TestContext.Current.CancellationToken));

    // -- Stampede protection --
    [Fact]
    public async Task GetOrCreateAsync_WithConcurrentMissesOnOneKey_InvokesTheFactoryOnce()
    {
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryCalls = 0;

        async Task<string> FactoryAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref factoryCalls);
            factoryEntered.TrySetResult();
            await releaseFactory.Task.WaitAsync(Timeout, ct);
            return "fresh";
        }

        var first = _cache.GetOrCreateAsync<string>("hot", FactoryAsync, cancellationToken: TestContext.Current.CancellationToken);

        // The first caller now holds the stripe with the key still absent, which is precisely the
        // window a stampede would drive a second handler execution through.
        await factoryEntered.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        var second = _cache.GetOrCreateAsync<string>("hot", FactoryAsync, cancellationToken: TestContext.Current.CancellationToken);

        releaseFactory.SetResult();

        var results = await Task.WhenAll(first, second).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        results.Should().AllBe("fresh");
        factoryCalls.Should().Be(1, "the waiter must be served the freshly cached entry, not run the factory again");
    }

    [Fact]
    public async Task GetOrCreateAsync_WithMissesOnDistinctKeys_DoesNotSerializeThem()
    {
        (string First, string Second) keys = DistinctStripeKeys();

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blocked = _cache.GetOrCreateAsync<string>(
            keys.First,
            async ct =>
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(Timeout, ct);
                return "first";
            },
            cancellationToken: TestContext.Current.CancellationToken);

        await firstEntered.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // A different key takes a different stripe, so this must complete while the first caller is
        // still inside its factory. If the lock were global this await would time out.
        var independent = await _cache.GetOrCreateAsync(
            keys.Second,
            _ => Task.FromResult("second"),
            cancellationToken: TestContext.Current.CancellationToken)
            .WaitAsync(Timeout, TestContext.Current.CancellationToken);

        independent.Should().Be("second");

        releaseFirst.SetResult();
        (await blocked.WaitAsync(Timeout, TestContext.Current.CancellationToken)).Should().Be("first");
    }

    /// <summary>
    /// Finds two keys that map to DIFFERENT stripes. The mapping is the one
    /// <see cref="KeyedSemaphoreStripe"/> applies, and string hashing is randomized per process, so
    /// the pair has to be chosen at run time: two hard-coded keys would collide on some runs and
    /// deadlock the concurrency test.
    /// </summary>
    /// <returns>Two keys guaranteed to sit on different stripes.</returns>
    private static (string First, string Second) DistinctStripeKeys()
    {
        var first = "parallel-0";
        for (var i = 1; i < 1000; i++)
        {
            var candidate = string.Create(CultureInfo.InvariantCulture, $"parallel-{i}");
            if (Stripe(candidate) != Stripe(first))
                return (first, candidate);
        }

        throw new InvalidOperationException("No two of the candidate keys landed on different stripes.");

        static uint Stripe(string key) =>
            (uint)string.GetHashCode(key, StringComparison.Ordinal) % KeyedSemaphoreStripe.DefaultWidth;
    }
}
