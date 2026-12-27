using System.Globalization;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Aspire;
using MMCA.Common.Aspire.Caching;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Caching;
using StackExchange.Redis;

namespace MMCA.Common.Azure.Tests.Redis;

/// <summary>
/// Every Redis connection the framework opens gives up on a command after two seconds, well under
/// the five-second deadline of an internal call, unless the connection string (or the host's
/// configurator) names its own value. The connections are the ones
/// <see cref="RedisConfiguratorConnectionPathTests"/> lists. Only the health-check test
/// connects, to a closed local port.
/// </summary>
public sealed class RedisConnectionTimeoutTests
{
    private const string Endpoint = "127.0.0.1:1,abortConnect=false,connectTimeout=500,connectRetry=1";
    private const int FrameworkTimeout = 2000;

    [Fact]
    public void RedisClient_GetsTheFrameworkTimeouts()
    {
        using var provider = Build(Endpoint, builder => builder.AddRedisCaching());

        AssertTimeouts(ClientOptions(provider), FrameworkTimeout, FrameworkTimeout);
    }

    [Fact]
    public void RedisClientOfTheOutputCacheAlone_GetsTheFrameworkTimeouts()
    {
        using var provider = Build(Endpoint, builder => builder.AddRedisOutputCaching());

        AssertTimeouts(ClientOptions(provider), FrameworkTimeout, FrameworkTimeout);
    }

    [Fact]
    public void SignalRBackplane_GetsTheFrameworkTimeouts()
    {
        using var provider = Build(Endpoint, AddBackplane);

        AssertTimeouts(BackplaneOptions(provider), FrameworkTimeout, FrameworkTimeout);
    }

    // 5000 is the client library's own default, so a check on the parsed value alone cannot tell
    // that the connection string asked for it.
    [Theory]
    [InlineData(700)]
    [InlineData(5000)]
    public void RedisClient_AnAsyncTimeoutInTheConnectionStringWins(int asyncTimeout)
    {
        using var provider = Build(WithAsyncTimeout(asyncTimeout), builder => builder.AddRedisCaching());

        AssertTimeouts(ClientOptions(provider), asyncTimeout, FrameworkTimeout);
    }

    [Theory]
    [InlineData(700)]
    [InlineData(5000)]
    public void SignalRBackplane_AnAsyncTimeoutInTheConnectionStringWins(int asyncTimeout)
    {
        using var provider = Build(WithAsyncTimeout(asyncTimeout), AddBackplane);

        AssertTimeouts(BackplaneOptions(provider), asyncTimeout, FrameworkTimeout);
    }

    // The library lets the asynchronous timeout follow the synchronous one, so the value counts for both.
    [Theory]
    [InlineData(4000)]
    [InlineData(5000)]
    public void OnlyASyncTimeoutInTheConnectionString_KeepsBothValues(int syncTimeout)
    {
        var connectionString = string.Create(CultureInfo.InvariantCulture, $"{Endpoint},syncTimeout={syncTimeout}");
        using var client = Build(connectionString, builder => builder.AddRedisCaching());
        using var backplane = Build(connectionString, AddBackplane);

        AssertTimeouts(ClientOptions(client), syncTimeout, syncTimeout);
        AssertTimeouts(BackplaneOptions(backplane), syncTimeout, syncTimeout);
    }

    [Fact]
    public async Task HealthCheckOwnConnection_GivesUpAfterTheFrameworkTimeout()
    {
        // No AddRedisCaching, so the PING check opens its own connection from the connection string.
        await using var provider = Build(Endpoint, builder => builder.AddInfrastructureHealthChecks());
        var registration = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
            .Single(r => r.Name == "redis");
        var check = registration.Factory(provider);
        var context = new HealthCheckContext { Registration = registration };

        var result = await check.CheckHealthAsync(context, TestContext.Current.CancellationToken);

        // The library names the timeout it gave up after, so the check needs no clock of its own: an
        // elapsed-time bound also measures how busy the machine is.
        result.Exception.Should().NotBeNull("nothing listens on the port");
        result.Exception!.Message.Should().Contain("(2000ms)", "the PING waits the framework's two seconds, not the library's five");
    }

    // -- Controls --
    [Fact]
    public void RedisClient_BothTimeoutsInTheConnectionStringWin()
    {
        using var provider = Build($"{Endpoint},syncTimeout=4000,asyncTimeout=3000", builder => builder.AddRedisCaching());

        AssertTimeouts(ClientOptions(provider), 3000, 4000);
    }

    [Fact]
    public void RedisClient_AHostConfiguratorHasTheLastWord()
    {
        using var provider = Build(Endpoint, builder =>
        {
            builder.Services.AddRedisConfigurationOptionsConfigurator(new SlowLinkConfigurator());
            builder.AddRedisCaching();
        });

        AssertTimeouts(ClientOptions(provider), SlowLinkConfigurator.Timeout, SlowLinkConfigurator.Timeout);
    }

    private static ServiceProvider Build(string connectionString, Action<HostApplicationBuilder> register)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:redis"] = connectionString,
            ["PushNotifications:Enabled"] = "true",
            ["PushNotifications:HubPath"] = "/hubs/test",
        });
        register(builder);
        return builder.Services.BuildServiceProvider();
    }

    private static string WithAsyncTimeout(int milliseconds) =>
        string.Create(CultureInfo.InvariantCulture, $"{Endpoint},asyncTimeout={milliseconds}");

    private static void AddBackplane(HostApplicationBuilder builder) =>
        builder.Services.AddPushNotifications(builder.Configuration);

    private static ConfigurationOptions ClientOptions(IServiceProvider provider) =>
        provider.GetRequiredService<IOptions<ConfigurationOptions>>().Value;

    private static ConfigurationOptions BackplaneOptions(IServiceProvider provider) =>
        provider.GetRequiredService<IOptions<RedisOptions>>().Value.Configuration;

    private static void AssertTimeouts(ConfigurationOptions options, int asyncTimeout, int syncTimeout) =>
        (options.AsyncTimeout, options.SyncTimeout).Should().Be((asyncTimeout, syncTimeout));

    /// <summary>A host that asks for more time than the framework's default.</summary>
    private sealed class SlowLinkConfigurator : IRedisConfigurationOptionsConfigurator
    {
        public const int Timeout = 3500;

        public void Configure(ConfigurationOptions options)
        {
            options.AsyncTimeout = Timeout;
            options.SyncTimeout = Timeout;
        }
    }
}
