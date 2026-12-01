using AwesomeAssertions;
using Microsoft.AspNetCore.OutputCaching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Aspire.Caching;
using Moq;
using StackExchange.Redis;

namespace MMCA.Common.Aspire.Tests.Caching;

/// <summary>
/// G16-13: the Redis output-cache store rides the host's one <see cref="IConnectionMultiplexer"/>
/// instead of opening a second connection from the connection string, so a replica holds one Redis
/// connection and a Redis configurator that reaches the client reaches the store too.
/// </summary>
public sealed class RedisOutputCachingTests
{
    // abortConnect=false so nothing in this file ever tries to reach a real server.
    private const string RedisConnectionString = "localhost:6379,abortConnect=false,connectTimeout=1";

    [Fact]
    public async Task TheStore_ResolvesTheRegisteredMultiplexer_AndCarriesNoConnectionOfItsOwn()
    {
        var builder = BuilderWithRedis();
        var multiplexer = new Mock<IConnectionMultiplexer>().Object;
        builder.Services.AddSingleton(multiplexer);

        builder.AddRedisOutputCaching();
        await using var provider = builder.Services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RedisOutputCacheOptions>>().Value;

        options.ConnectionMultiplexerFactory.Should().NotBeNull();
        (await options.ConnectionMultiplexerFactory!()).Should().BeSameAs(multiplexer, "the store reuses the DI connection");
        options.Configuration.Should().BeNullOrEmpty("a connection string here would open a second connection");
        options.ConfigurationOptions.Should().BeNull();
        MultiplexerRegistrations(builder.Services).Should().Be(1, "a registered client is reused, never registered again");
    }

    [Fact]
    public void AfterAddRedisCaching_ExactlyOneRedisClientIsRegistered()
    {
        var builder = BuilderWithRedis();

        builder.AddRedisCaching();
        var afterCaching = MultiplexerRegistrations(builder.Services);
        builder.AddRedisOutputCaching();

        afterCaching.Should().BeGreaterThan(0, "the premise: AddRedisCaching registers the Redis client");
        MultiplexerRegistrations(builder.Services).Should().Be(afterCaching, "the output cache adds no client of its own");
    }

    [Fact]
    public void Alone_RegistersTheRedisClientTheStoreRides()
    {
        var builder = BuilderWithRedis();

        builder.AddRedisOutputCaching();

        MultiplexerRegistrations(builder.Services).Should().BeGreaterThan(0, "the store needs a client to ride");
    }

    private static int MultiplexerRegistrations(IServiceCollection services) =>
        services.Count(d => d.ServiceType == typeof(IConnectionMultiplexer) && !d.IsKeyedService);

    private static HostApplicationBuilder BuilderWithRedis()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:redis"] = RedisConnectionString,
        });

        return builder;
    }
}
