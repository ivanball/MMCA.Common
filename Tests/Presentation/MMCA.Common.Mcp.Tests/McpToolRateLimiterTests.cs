using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.API.Startup;
using Moq;
using StackExchange.Redis;

namespace MMCA.Common.Mcp.Tests;

/// <summary>
/// The per-tool limit counts where the endpoint-wide mcp policy counts (G27-7, second half): two
/// replicas over one Redis share one allowance, and without the distributed switch each instance
/// counts on its own.
/// </summary>
public sealed class McpToolRateLimiterTests
{
    [Fact]
    public async Task Distributed_TwoReplicasShareOneAllowance()
    {
        var keys = new List<string>();
        var count = 0L;
        var database = new Mock<IDatabase>();
        database
            .Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((string _, RedisKey[] redisKeys, RedisValue[] _, CommandFlags _) =>
            {
                keys.Add(redisKeys[0].ToString());
                return RedisResult.Create((RedisValue)Interlocked.Increment(ref count));
            });
        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        await using var provider = BuildProvider(new RateLimitingSettings { Distributed = true }, connection.Object);
        using var replicaA = new McpToolRateLimiter(provider);
        using var replicaB = new McpToolRateLimiter(provider);

        var first = await replicaA.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);
        var second = await replicaB.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);

        first.Should().BeTrue();
        second.Should().BeFalse("the second replica counts against the allowance the first one used");
        keys.Should().HaveCount(2).And.OnlyContain(key => key.Contains(":mcp-tool:", StringComparison.Ordinal));
    }

    // STRIDE-D-005: the per-tool limit exists because the tool is expensive, so a Redis outage
    // counts in this process instead of waving every call through.
    [Fact]
    public async Task Distributed_WhenRedisFaults_StillEnforcesTheLimitInThisProcess()
    {
        var database = new Mock<IDatabase>();
        database
            .Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "redis down", innerException: null, CommandStatus.Unknown));
        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        await using var provider = BuildProvider(new RateLimitingSettings { Distributed = true }, connection.Object);
        using var limiter = new McpToolRateLimiter(provider);

        var first = await limiter.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);
        var second = await limiter.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);

        first.Should().BeTrue();
        second.Should().BeFalse("the limit holds per instance while Redis is down");
    }

    [Fact]
    public async Task InMemory_EachInstanceCountsOnItsOwn()
    {
        await using var provider = BuildProvider(new RateLimitingSettings(), connection: null);
        using var replicaA = new McpToolRateLimiter(provider);
        using var replicaB = new McpToolRateLimiter(provider);

        var first = await replicaA.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);
        var again = await replicaA.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);
        var otherInstance = await replicaB.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);

        first.Should().BeTrue();
        again.Should().BeFalse();
        otherInstance.Should().BeTrue("without the shared counter each instance keeps its own window");
    }

    [Fact]
    public async Task WithoutAddCommonRateLimiting_CountsInMemory()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var limiter = new McpToolRateLimiter(provider);

        var first = await limiter.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);
        var second = await limiter.TryAcquireAsync("report", "alice", permitsPerMinute: 1, TestContext.Current.CancellationToken);

        first.Should().BeTrue();
        second.Should().BeFalse();
    }

    private static ServiceProvider BuildProvider(RateLimitingSettings settings, IConnectionMultiplexer? connection)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (connection is not null)
        {
            services.AddSingleton(connection);
        }

        services.AddCommonRateLimiting(settings);
        return services.BuildServiceProvider();
    }
}
