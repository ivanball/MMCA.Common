using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.UseCases.Decorators;

namespace MMCA.Common.Application.Tests.Interfaces;

/// <summary>
/// Item 14, round 2: like the command decorator, the invalidator evicts twice. A read that missed the
/// cache before the change committed can store its stale result after the first eviction; the
/// delayed second eviction removes that entry. The delay and the detached follow-up are internal and
/// visible to this project, so the test shortens the one and awaits the other instead of sleeping.
/// </summary>
public sealed class EntityCacheInvalidatorFollowUpTests
{
    // Long enough that the repopulating read below lands between the two evictions on a loaded
    // machine, short enough to keep the test quick. Too short fails the "still cached" step; it can
    // never make the test pass wrongly.
    private static readonly TimeSpan FollowUpDelay = TimeSpan.FromSeconds(1);

    private static readonly GetInvalidatorCustomerQuery Customer7 = new(7);

    [Fact]
    public async Task InvalidateAsync_ADelayedSecondEviction_RemovesAnEntryRepopulatedAfterTheFirst()
    {
        await using var harness = new EntityCacheInvalidatorHarness();
        await harness.ReadAsync("acme", Customer7, "v1");

        await using var scope = harness.Scope("acme");
        var invalidator = (EntityCacheInvalidator)scope.ServiceProvider.GetRequiredService<IEntityCacheInvalidator>();
        invalidator.ReInvalidationDelay = FollowUpDelay;

        await invalidator.InvalidateAsync<InvalidatorCustomer>();

        // A read right after the first eviction misses and stores its answer again...
        (await harness.ReadAsync("acme", Customer7, "v2")).Should().Be("v2", "the first eviction removed v1");
        (await harness.ReadAsync("acme", Customer7, "unused")).Should().Be(
            "v2", "the repopulated entry is cached until the delayed pass runs");

        await invalidator.InvalidationFollowUp;

        // ...and the delayed pass takes it out.
        (await harness.ReadAsync("acme", Customer7, "v3")).Should().Be(
            "v3", "the delayed second eviction removed the entry stored after the first");
    }

    [Fact]
    public async Task InvalidateAsync_TheDelayedSecondEviction_StaysInTheCallersTenant()
    {
        await using var harness = new EntityCacheInvalidatorHarness();
        await harness.ReadAsync("acme", Customer7, "acme-v1");

        await using var scope = harness.Scope("acme");
        var invalidator = (EntityCacheInvalidator)scope.ServiceProvider.GetRequiredService<IEntityCacheInvalidator>();
        invalidator.ReInvalidationDelay = FollowUpDelay;

        await invalidator.InvalidateAsync<InvalidatorCustomer>();

        // Cached in globex between the two passes: the delayed acme pass must not remove it.
        await harness.ReadAsync("globex", Customer7, "globex-v1");

        await invalidator.InvalidationFollowUp;

        (await harness.ReadAsync("globex", Customer7, "globex-v2")).Should().Be("globex-v1");
        harness.Cache.RemovedPrefixes.Distinct().Should().ContainSingle(
            "both passes evict the one prefix of the caller's tenant and entity");
    }
}
