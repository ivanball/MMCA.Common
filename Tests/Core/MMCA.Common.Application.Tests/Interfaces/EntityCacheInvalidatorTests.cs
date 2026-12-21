using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Application.Tests.Interfaces;

/// <summary>
/// Item 14: code outside the command pipeline (an integration event consumer, a job) that changes
/// an aggregate must be able to evict that aggregate's cached reads in its own tenant. Cached reads
/// are keyed per tenant by the caching decorators, so a bare <see cref="ICacheService.RemoveByPrefixAsync"/>
/// call with the entity prefix misses and the stale read survives with no error.
/// <see cref="IEntityCacheInvalidator"/> is the public way in. Every scenario reads through the REAL
/// <c>CachingQueryDecorator</c> over a cache double that honours prefix removal (the framework's
/// in-memory store is internal to Infrastructure, which this project does not reference), and judges
/// the eviction by what the next read returns.
/// </summary>
public sealed class EntityCacheInvalidatorTests
{
    private static readonly GetInvalidatorCustomerQuery Customer7 = new(7);
    private static readonly GetInvalidatorOrderQuery Order7 = new(7);

    [Fact]
    public async Task AddApplication_RegistersTheInvalidator_Scoped()
    {
        await using var harness = new EntityCacheInvalidatorHarness();

        harness.Services.Where(d => d.ServiceType == typeof(IEntityCacheInvalidator))
            .Should().ContainSingle("AddApplication registers the invalidator")
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped);

        await using var scope = harness.Scope("acme");
        scope.ServiceProvider.GetService<IEntityCacheInvalidator>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidateAsync_InATenantScope_EvictsThatTenantsCachedReadOfTheEntity_AndNothingElse(bool withQueryCaching)
    {
        // With or without AddQueryCaching: a host may cache by hand, and the invalidator must still
        // evict what the decorator's key scheme wrote.
        await using var harness = new EntityCacheInvalidatorHarness(withQueryCaching);
        await harness.ReadAsync("acme", Customer7, "acme-v1");
        await harness.ReadAsync("globex", Customer7, "globex-v1");
        await harness.ReadAsync("acme", Order7, "order-v1");
        await harness.ReadAsync(null, Customer7, "unscoped-v1");

        await harness.InvalidateAsync<InvalidatorCustomer>("acme");

        (await harness.ReadAsync("acme", Customer7, "acme-v2")).Should().Be(
            "acme-v2", "acme's cached customer read was evicted, so the next read shows the change");
        (await harness.ReadAsync("globex", Customer7, "globex-v2")).Should().Be(
            "globex-v1", "another tenant's entry is never evicted");
        (await harness.ReadAsync("acme", Order7, "order-v2")).Should().Be(
            "order-v1", "another entity's entry is never evicted");
        (await harness.ReadAsync(null, Customer7, "unscoped-v2")).Should().Be(
            "unscoped-v1", "a tenant's eviction never takes out the unscoped entry");
    }

    // The documented limit: a scope with no tenant evicts only what was cached with no tenant.
    [Fact]
    public async Task InvalidateAsync_InAScopeWithNoTenant_EvictsOnlyTheUnscopedEntry()
    {
        await using var harness = new EntityCacheInvalidatorHarness();
        await harness.ReadAsync(null, Customer7, "unscoped-v1");
        await harness.ReadAsync("acme", Customer7, "acme-v1");
        await harness.ReadAsync("globex", Customer7, "globex-v1");

        await harness.InvalidateAsync<InvalidatorCustomer>(tenantId: null);

        (await harness.ReadAsync(null, Customer7, "unscoped-v2")).Should().Be("unscoped-v2");
        (await harness.ReadAsync("acme", Customer7, "acme-v2")).Should().Be("acme-v1");
        (await harness.ReadAsync("globex", Customer7, "globex-v2")).Should().Be("globex-v1");
    }

    [Theory]
    [InlineData("acme")]
    [InlineData(null)]
    public async Task InvalidateAsync_RemovesExactlyThePrefixTheCommandDecoratorRemoves_ForTheSameTenantAndEntity(string? tenantId)
    {
        await using var harness = new EntityCacheInvalidatorHarness();

        await harness.RunCommandAsync(tenantId, new ChangeInvalidatorCustomerCommand());

        // The decorator also schedules a delayed second eviction of the same prefix; the first is
        // the one taken here.
        harness.Cache.RemovedPrefixes.TryPeek(out var decoratorPrefix).Should().BeTrue();
        harness.Cache.RemovedPrefixes.Clear();

        await harness.InvalidateAsync<InvalidatorCustomer>(tenantId);

        harness.Cache.RemovedPrefixes.Should().NotBeEmpty();
        harness.Cache.RemovedPrefixes.Distinct().Should().Equal(
            [decoratorPrefix!],
            "the invalidator and the command decorator are one code path, so they evict the same prefix");
    }

    [Fact]
    public async Task InvalidateAsync_WithNoCacheServiceRegistered_DoesNotThrow()
    {
        await using var harness = new EntityCacheInvalidatorHarness(withQueryCaching: false, registerCache: false);

        Func<Task> invalidate = () => harness.InvalidateAsync<InvalidatorCustomer>("acme");

        await invalidate.Should().NotThrowAsync("a host with no cache has nothing to evict");
    }

    [Fact]
    public async Task InvalidateAsync_WhenTheCacheFails_DoesNotThrow_AndLogsTheFailure()
    {
        // Same as CachingCommandDecorator today: eviction is best effort, a cache failure is logged
        // at Warning (with the exception) and swallowed.
        await using var harness = new EntityCacheInvalidatorHarness();
        var outage = new InvalidOperationException("cache unreachable");
        harness.Cache.FailWith = outage;

        Func<Task> invalidate = () => harness.InvalidateAsync<InvalidatorCustomer>("acme");

        await invalidate.Should().NotThrowAsync();
        harness.Logs.Entries.Should().Contain(
            e => e.Level >= LogLevel.Warning && e.Exception == outage,
            "a swallowed failure must leave a trace");
    }

    [Fact]
    public async Task InvalidateAsync_WhenTheCacheTimesOutWithoutTheCallerCancelling_DoesNotThrow()
    {
        // A cancellation the caller did not request is a cache failure like any other.
        await using var harness = new EntityCacheInvalidatorHarness();
        harness.Cache.FailWith = new TaskCanceledException("cache call timed out");

        Func<Task> invalidate = () => harness.InvalidateAsync<InvalidatorCustomer>("acme");

        await invalidate.Should().NotThrowAsync();
    }

    [Fact]
    public async Task InvalidateAsync_WhenTheCallerCancels_Throws()
    {
        await using var harness = new EntityCacheInvalidatorHarness();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        Func<Task> invalidate = () => harness.InvalidateAsync<InvalidatorCustomer>("acme", cancelled.Token);

        await invalidate.Should().ThrowAsync<OperationCanceledException>(
            "cancellation the caller requested is the one failure that is not swallowed");
    }
}
