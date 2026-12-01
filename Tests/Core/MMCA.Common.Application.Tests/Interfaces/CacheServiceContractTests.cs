using AwesomeAssertions;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Application.Tests.Interfaces;

/// <summary>
/// Pins the shape of the cache and counter contracts: every <see cref="ICacheService"/> member is
/// abstract, so an implementation states each behavior (presence, shared-store reads, stampede
/// protection) instead of silently inheriting a default that is wrong for its store, and counting
/// lives in <see cref="ICounterStore"/>, never on the cache.
/// </summary>
public sealed class CacheServiceContractTests
{
    [Fact]
    public void ICacheService_HasNoDefaultImplementedMembers() =>
        typeof(ICacheService).GetMethods()
            .Where(m => !m.IsAbstract)
            .Select(m => m.Name)
            .Should().BeEmpty("a default body hides a store-specific decision from every implementation");

    [Fact]
    public void ICacheService_HasNoCounterMember() =>
        typeof(ICacheService).GetMethods()
            .Select(m => m.Name)
            .Should().NotContain("IncrementAsync", "counters belong to ICounterStore, whose increment is atomic");
}
