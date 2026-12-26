using AwesomeAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Caching;

/// <summary>
/// <see cref="ICrossServiceKeyProbe"/> as a host resolves it. What it does against a real server that goes
/// away is in the Redis tier.
/// </summary>
public sealed class CrossServiceKeyProbeTests
{
    private const string Key = $"{CrossServiceCacheKeys.Prefix}marker:1";

    [Fact]
    public async Task WithoutASharedStore_ItAnswersFromTheProcessCache()
    {
        await using var provider = new ServiceCollection().AddCaching().BuildServiceProvider();
        var sut = provider.GetRequiredService<ICrossServiceKeyProbe>();
        await provider.GetRequiredService<ICacheService>().SetAsync(Key, true, cancellationToken: TestContext.Current.CancellationToken);

        (await sut.ExistsAsync(Key, TestContext.Current.CancellationToken)).Should().BeTrue();
        (await sut.ExistsAsync($"{Key}0", TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASharedStoreThatCannotBeRead_IsReported_InEitherRegistrationOrder(bool cachingFirst)
    {
        var store = new Mock<IDistributedCache>();
        store.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("no answer"));
        var services = new ServiceCollection().AddLogging().AddSingleton(store.Object);
        _ = cachingFirst ? services.AddCaching().AddCommonHybridCache() : services.AddCommonHybridCache().AddCaching();
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<ICrossServiceKeyProbe>().ExistsAsync(Key, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task AnyOtherKey_IsRefused()
    {
        await using var provider = new ServiceCollection().AddCaching().BuildServiceProvider();

        var act = () => provider.GetRequiredService<ICrossServiceKeyProbe>().ExistsAsync("marker:1", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
