using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Caching;

namespace MMCA.Common.Infrastructure.Tests.Caching;

public sealed class MemoryCacheServiceTests : IDisposable
{
    private readonly EvictionSignalingMemoryCache _cache = new();
    private readonly MemoryCacheService _sut;

    public MemoryCacheServiceTests() =>
        _sut = new MemoryCacheService(_cache);

    public void Dispose()
    {
        _sut.Dispose();
        _cache.Dispose();
    }

    // -- Default expiration (L57) --
    // Every other store applies CacheSettings.DefaultDuration to an entry written without an
    // expiration; the in-memory one must too, or such an entry lives for the life of the process.
    [Fact]
    public async Task SetAsync_WithoutAnExpiration_ExpiresAfterTheConfiguredDefaultDuration()
    {
        var sut = new MemoryCacheService(_cache, Options.Create(new CacheSettings { DefaultDuration = TimeSpan.FromSeconds(30) }));

        await sut.SetAsync("k", "v");
        _cache.AdvanceClock(TimeSpan.FromSeconds(31));

        (await sut.GetAsync<string>("k")).Should().BeNull();
    }

    // -- GetOrCreateAsync with a value type (L47) --
    // A miss answers default(T) from GetAsync, which for an int is 0 and is not null, so presence has
    // to come from TryGetAsync or the factory never runs.
    [Fact]
    public async Task GetOrCreateAsync_WithAValueTypeOnAMiss_RunsTheFactoryAndCachesItsResult()
    {
        var calls = 0;

        var value = await ((ICacheService)_sut).GetOrCreateAsync<int>("int-factory", _ =>
        {
            calls++;
            return Task.FromResult(7);
        });

        value.Should().Be(7);
        calls.Should().Be(1);
        (await _sut.GetAsync<int>("int-factory")).Should().Be(7);
    }

    // -- Entry limit (CA-4) --
    // The container builds the store over a cache it owns, bounded by Cache:MemoryEntryLimit, so a
    // high-cardinality key set cannot grow the process without bound.
    [Fact]
    public async Task CreateOwned_WithAnEntryLimit_NeverHoldsMoreEntriesThanTheLimit()
    {
        using var sut = MemoryCacheService.CreateOwned(Options.Create(new CacheSettings { MemoryEntryLimit = 2 }));

        for (var i = 0; i < 5; i++)
        {
            await sut.SetAsync(string.Create(CultureInfo.InvariantCulture, $"limited:{i}"), i);
        }

        var held = 0;
        for (var i = 0; i < 5; i++)
        {
            var (found, _) = await sut.TryGetAsync<int>(string.Create(CultureInfo.InvariantCulture, $"limited:{i}"));
            held += found ? 1 : 0;
        }

        held.Should().BeInRange(1, 2);
    }

    // -- Shared instance, no serialization (CA-5) --
    // A documented difference from the two-level store, which serializes through L2 and hands each
    // reader its own copy: here every reader gets the stored object itself, so a mutation is seen by
    // every later reader. Pinned so the difference cannot change silently.
    [Fact]
    public async Task GetAsync_ReturnsTheStoredInstanceItself_SoAMutationIsSeenByLaterReaders()
    {
        var stored = new List<string> { "a" };
        await _sut.SetAsync("mutable", stored);

        var first = await _sut.GetAsync<List<string>>("mutable");
        first!.Add("b");
        var second = await _sut.GetAsync<List<string>>("mutable");

        first.Should().BeSameAs(stored);
        second.Should().Equal("a", "b");
    }

    // ── GetAsync ──
    [Fact]
    public async Task GetAsync_WhenKeyDoesNotExist_ReturnsDefault()
    {
        var result = await _sut.GetAsync<string>("missing-key");
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_AfterSet_ReturnsStoredValue()
    {
        await _sut.SetAsync("key1", "value1");
        var result = await _sut.GetAsync<string>("key1");
        result.Should().Be("value1");
    }

    [Fact]
    public async Task GetAsync_WithIntValue_ReturnsStoredValue()
    {
        await _sut.SetAsync("int-key", 42);
        var result = await _sut.GetAsync<int>("int-key");
        result.Should().Be(42);
    }

    [Fact]
    public async Task GetAsync_WhenKeyStoredUnderDifferentType_ReturnsCleanMissWithoutThrowing()
    {
        await _sut.SetAsync("reused-key", 42);

        // A key reused under a mismatched T must surface as a clean miss, not an InvalidCastException.
        var result = await FluentActions.Invoking(() => _sut.GetAsync<string>("reused-key"))
            .Should().NotThrowAsync();

        result.Subject.Should().BeNull();
    }

    // ── SetAsync ──
    [Fact]
    public async Task SetAsync_WithExpiration_StoresValue()
    {
        await _sut.SetAsync("exp-key", "data", TimeSpan.FromMinutes(5));
        var result = await _sut.GetAsync<string>("exp-key");
        result.Should().Be("data");
    }

    [Fact]
    public async Task SetAsync_WithoutExpiration_StoresValue()
    {
        await _sut.SetAsync("no-exp", "data");
        var result = await _sut.GetAsync<string>("no-exp");
        result.Should().Be("data");
    }

    [Fact]
    public async Task SetAsync_OverwritesExistingKey()
    {
        await _sut.SetAsync("key", "original");
        await _sut.SetAsync("key", "updated");
        var result = await _sut.GetAsync<string>("key");
        result.Should().Be("updated");
    }

    // ── RemoveAsync ──
    [Fact]
    public async Task RemoveAsync_RemovesKey()
    {
        await _sut.SetAsync("to-remove", "val");
        await _sut.RemoveAsync("to-remove");
        var result = await _sut.GetAsync<string>("to-remove");
        result.Should().BeNull();
    }

    [Fact]
    public async Task RemoveAsync_NonExistentKey_DoesNotThrow() =>
        await FluentActions.Invoking(() => _sut.RemoveAsync("nonexistent"))
            .Should().NotThrowAsync();

    // ── RemoveByPrefixAsync ──
    [Fact]
    public async Task RemoveByPrefixAsync_RemovesMatchingKeys()
    {
        await _sut.SetAsync("product:1", "A");
        await _sut.SetAsync("product:2", "B");
        await _sut.SetAsync("category:1", "C");

        await _sut.RemoveByPrefixAsync("product:");

        (await _sut.GetAsync<string>("product:1")).Should().BeNull();
        (await _sut.GetAsync<string>("product:2")).Should().BeNull();
        (await _sut.GetAsync<string>("category:1")).Should().Be("C");
    }

    [Fact]
    public async Task RemoveByPrefixAsync_NoMatchingKeys_DoesNotThrow()
    {
        await _sut.SetAsync("other:1", "val");
        await FluentActions.Invoking(() => _sut.RemoveByPrefixAsync("missing:"))
            .Should().NotThrowAsync();
    }

    // The same boundary contract the two-level cache needs for its generation tokens, enforced here
    // too so a mid-segment prefix fails in every backend rather than only in production.
    [Theory]
    [InlineData("product")]
    [InlineData("product:1")]
    [InlineData(" ")]
    public async Task RemoveByPrefixAsync_WithAPrefixThatStopsMidSegment_Throws(string prefix)
    {
        await _sut.SetAsync("product:1", "A");

        await FluentActions.Invoking(() => _sut.RemoveByPrefixAsync(prefix))
            .Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(prefix));

        (await _sut.GetAsync<string>("product:1")).Should().Be("A", "a rejected prefix evicts nothing");
    }

    [Fact]
    public async Task RemoveByPrefixAsync_WithTheEmptyPrefix_RemovesEverything()
    {
        await _sut.SetAsync("product:1", "A");
        await _sut.SetAsync("plain", "B");

        await _sut.RemoveByPrefixAsync(string.Empty);

        (await _sut.GetAsync<string>("product:1")).Should().BeNull();
        (await _sut.GetAsync<string>("plain")).Should().BeNull();
    }

    // ── Overwriting a key must not lose its prefix-eviction tracking ──
    // IMemoryCache queues post-eviction callbacks to the thread pool, so overwriting a live key
    // fires the OLD entry's callback asynchronously. When that callback removed the key
    // unconditionally it could land after the replacement was tracked, deleting the record for an
    // entry that was still cached: live in the cache, invisible to RemoveByPrefixAsync, and
    // clearable only by its TTL.
    [Fact]
    public async Task RemoveByPrefixAsync_AfterOverwritingAKey_StillEvictsIt()
    {
        await _sut.SetAsync("product:1", "first");
        await _sut.SetAsync("product:1", "second");

        // Wait for the overwrite's queued post-eviction callback (one Replaced eviction) to run.
        await _cache.WaitForEvictionCallbacksAsync(1);

        await _sut.RemoveByPrefixAsync("product:");

        (await _sut.GetAsync<string>("product:1")).Should().BeNull(
            "the replacement entry must remain tracked for prefix eviction");
    }

    [Fact]
    public async Task RemoveByPrefixAsync_AfterRepeatedOverwrites_StillEvictsEveryKey()
    {
        foreach (var round in Enumerable.Range(0, 20))
        {
            await _sut.SetAsync("product:1", $"value-{round.ToString(CultureInfo.InvariantCulture)}");
            await _sut.SetAsync("product:2", $"value-{round.ToString(CultureInfo.InvariantCulture)}");
        }

        // 40 writes over 2 keys: every write after each key's first replaces a live entry, so 38
        // Replaced callbacks are queued. Wait for all of them before evicting.
        await _cache.WaitForEvictionCallbacksAsync(38);

        await _sut.RemoveByPrefixAsync("product:");

        (await _sut.GetAsync<string>("product:1")).Should().BeNull();
        (await _sut.GetAsync<string>("product:2")).Should().BeNull();
    }

    [Fact]
    public async Task RemoveByPrefixAsync_AfterExpiry_StillAcceptsNewEntries()
    {
        await _sut.SetAsync("product:1", "value", TimeSpan.FromMilliseconds(1));
        _cache.AdvanceClock(TimeSpan.FromSeconds(1));
        (await _sut.GetAsync<string>("product:1")).Should().BeNull();

        await FluentActions.Invoking(() => _sut.RemoveByPrefixAsync("product:"))
            .Should().NotThrowAsync();

        await _sut.SetAsync("product:1", "fresh");
        (await _sut.GetAsync<string>("product:1")).Should().Be("fresh");
    }

    // -- Generation tokens (the same model the two-level cache uses) --
    // RemoveByPrefixAsync replaces the prefix's token instead of walking a key index, so the
    // observable contract is: every key under the prefix misses at once, a key outside it does not,
    // and a write after the invalidation is served normally.
    [Fact]
    public async Task RemoveByPrefixAsync_ThenSetAsync_ServesTheNewEntry()
    {
        await _sut.SetAsync("product:1", "old");

        await _sut.RemoveByPrefixAsync("product:");
        await _sut.SetAsync("product:1", "new");

        (await _sut.GetAsync<string>("product:1")).Should().Be("new");
    }

    [Fact]
    public async Task RemoveByPrefixAsync_ReachesNestedKeysButNotSiblings()
    {
        await _sut.SetAsync("product:1:detail", "A");
        await _sut.SetAsync("product:2:detail", "B");
        await _sut.SetAsync("products:1", "C");

        await _sut.RemoveByPrefixAsync("product:1:");

        (await _sut.GetAsync<string>("product:1:detail")).Should().BeNull();
        (await _sut.GetAsync<string>("product:2:detail")).Should().Be("B");

        await _sut.RemoveByPrefixAsync("product:");

        (await _sut.GetAsync<string>("product:2:detail")).Should().BeNull();
        (await _sut.GetAsync<string>("products:1")).Should().Be("C", "a prefix ends at its colon, so 'products:' is outside 'product:'");
    }

    [Fact]
    public async Task RemoveByPrefixAsync_IsSeenByTryGetAndGetFromSharedStore()
    {
        await _sut.SetAsync("product:1", 0);

        await _sut.RemoveByPrefixAsync("product:");

        (await _sut.TryGetAsync<int>("product:1")).Found.Should().BeFalse();
        (await _sut.GetFromSharedStoreAsync<int?>("product:1")).Should().BeNull();
    }

    [Fact]
    public async Task RemoveAsync_AfterAPrefixInvalidation_RemovesTheCurrentEntry()
    {
        await _sut.RemoveByPrefixAsync("product:");
        await _sut.SetAsync("product:1", "current");

        await _sut.RemoveAsync("product:1");

        (await _sut.GetAsync<string>("product:1")).Should().BeNull();
    }

    // A write racing an invalidation lands either before it (and is invalidated) or after it (and is
    // served); the value written before both can never come back.
    [Fact]
    public async Task RemoveByPrefixAsync_RacingSetAsync_NeverServesTheValueFromBeforeTheInvalidation()
    {
        const string cacheKey = "product:1";

        for (var round = 0; round < 50; round++)
        {
            await _sut.SetAsync(cacheKey, "first");

            var set = Task.Run(() => _sut.SetAsync(cacheKey, "second"));
            var removeByPrefix = Task.Run(() => _sut.RemoveByPrefixAsync("product:"));
            await Task.WhenAll(set, removeByPrefix);

            (await _sut.GetAsync<string>(cacheKey)).Should().NotBe("first");
        }
    }

    [Fact]
    public async Task RemoveByPrefixAsync_AfterSet_EvictsTheEntry()
    {
        await _sut.SetAsync("product:1", "A");
        await _sut.SetAsync("category:1", "C");

        await _sut.RemoveByPrefixAsync("product:");

        (await _sut.GetAsync<string>("product:1")).Should().BeNull();
        (await _sut.GetAsync<string>("category:1")).Should().Be("C");
    }
}
