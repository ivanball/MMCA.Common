using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Infrastructure.Webhooks;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// The default hold: it reads the <c>BackgroundWork</c> section, holds nothing without it, follows a
/// reload, fails the start on anything it does not know, and gives way to an application's own hold.
/// The last test pins that the container hands the hold to every service that has to ask.
/// </summary>
public sealed class BackgroundWorkHoldRegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IConfigurationRoot ConfigurationWith(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:SQLServerConnectionString"] = "Server=test;Database=test",
            ["Jwt:SecretForKey"] = "dGVzdGtleXRoYXRpc2xvbmdlbm91Z2hmb3JiYXNlNjQ=",
            ["Jwt:Issuer"] = "https://test",
            ["Jwt:Audience"] = "test",
        };

        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static (string Key, string? Value)[] BrokerSettings() =>
    [
        ("MessageBus:Provider", "RabbitMq"),
        ("MessageBus:ConnectionString", "amqps://app:secret@localhost:5671"),
        ("MessageBus:QueueName", "demo-billing"),
        ("Application:Namespace", "demo"),
    ];

    private static ServiceProvider Build(IConfiguration configuration, Action<IServiceCollection>? before = null, Action<IServiceCollection>? after = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        before?.Invoke(services);
        services.AddInfrastructure(configuration);
        after?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task WithoutTheSection_NothingIsHeld()
    {
        await using var provider = Build(ConfigurationWith());
        var hold = provider.GetRequiredService<IBackgroundWorkHold>();

        (await hold.GetHeldAsync(Ct)).Should().Be(BackgroundWorkKinds.None);
        hold.CommandsAllowedWhileHeld.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSection_SetsTheHold_AndAReloadLiftsItWithoutARestart()
    {
        var configuration = ConfigurationWith(
            ("BackgroundWork:Held", "Outbox, Receivers"),
            ("BackgroundWork:AllowedCommands:0", "orders.repair"));
        await using var provider = Build(configuration);
        var hold = provider.GetRequiredService<IBackgroundWorkHold>();

        (await hold.GetHeldAsync(Ct)).Should().Be(BackgroundWorkKinds.Outbox | BackgroundWorkKinds.Receivers);
        hold.CommandsAllowedWhileHeld.Should().Equal("orders.repair");

        configuration["BackgroundWork:Held"] = "Receivers";
        configuration.Reload();
        (await hold.GetHeldAsync(Ct)).Should().Be(BackgroundWorkKinds.Receivers, "one kind can go on before the others");

        configuration["BackgroundWork:Held"] = "None";
        configuration.Reload();
        (await hold.GetHeldAsync(Ct)).Should().Be(BackgroundWorkKinds.None);
    }

    [Theory]
    [InlineData("BackgroundWork:Held", "Outbax", "Outbax")]
    [InlineData("BackgroundWork:Held", "Outbox, Recievers", "Recievers")]
    [InlineData("BackgroundWork:Held", "64", "BackgroundWork:Held names an unknown kind")]
    [InlineData("BackgroundWork:Held:0", "Outbox", "BackgroundWorkKinds: '0'")]
    [InlineData("BackgroundWork:Hold", "All", "'Hold'")]
    public async Task AnUnknownSetting_FailsTheStart(string key, string value, string named)
    {
        await using var provider = Build(ConfigurationWith((key, value)));

        var start = () => provider.GetRequiredService<IStartupValidator>().Validate();

        start.Should().Throw<Exception>().Which.Message.Should().Contain(named);
    }

    [Fact]
    public async Task AReloadWithAnUnknownValue_HoldsUntilItIsCorrected()
    {
        var configuration = ConfigurationWith(("BackgroundWork:Held", "Outbox"));
        await using var provider = Build(configuration);
        var hold = provider.GetRequiredService<IBackgroundWorkHold>();
        (await hold.GetHeldAsync(Ct)).Should().Be(BackgroundWorkKinds.Outbox);

        configuration["BackgroundWork:Held"] = "Nonne";
        try
        {
            configuration.Reload();
        }
        catch (AggregateException)
        {
            // The options monitor binds inside the reload; a reload by a file watcher swallows this.
        }

        var reading = await BackgroundWorkHoldReading.ReadAsync(() => hold, Ct);
        reading.Failure.Should().NotBeNull();
        reading.Held.Should().Be(BackgroundWorkKinds.All);

        configuration["BackgroundWork:Held"] = "None";
        configuration.Reload();
        (await BackgroundWorkHoldReading.ReadAsync(() => hold, Ct)).Held.Should().Be(BackgroundWorkKinds.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApplicationsOwnHold_WinsWhicheverIsRegisteredFirst(bool registeredFirst)
    {
        var own = new HoldSwitch(BackgroundWorkKinds.Sweeps);
        void AddOwn(IServiceCollection services) => services.AddSingleton<IBackgroundWorkHold>(own);

        await using var provider = Build(
            ConfigurationWith(),
            before: registeredFirst ? AddOwn : null,
            after: registeredFirst ? null : AddOwn);

        provider.GetRequiredService<IBackgroundWorkHold>().Should().BeSameAs(own);
    }

    [Fact]
    public async Task AddInfrastructureAndAddBrokerMessaging_RegisterTheNoticeOnce_AndEachAllowedCommandOnce()
    {
        var configuration = ConfigurationWith([.. BrokerSettings(), ("BackgroundWork:AllowedCommands:0", "orders.repair")]);
        await using var provider = Build(configuration, after: services =>
        {
            services.AddBrokerMessaging(configuration);
            services.Count(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(BackgroundWorkHoldNoticeService))
                .Should().Be(1);
        });

        provider.GetRequiredService<IBackgroundWorkHold>().CommandsAllowedWhileHeld.Should().Equal("orders.repair");
    }

    [Fact]
    public async Task ABrokerHostWithoutAddInfrastructure_HasTheHoldToo()
    {
        var configuration = ConfigurationWith([.. BrokerSettings(), ("BackgroundWork:Held", "Receivers")]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBrokerMessaging(configuration);
        await using var provider = services.BuildServiceProvider();

        (await provider.GetRequiredService<IBackgroundWorkHold>().GetHeldAsync(Ct)).Should().Be(BackgroundWorkKinds.Receivers);
    }

    // A service that is not handed the hold would build, start and simply never be held.
    [Theory]
    [InlineData("RabbitMq", "amqps://app:secret@localhost:5671", "RabbitMqReceiver")]
    [InlineData("PostgreSql", "Host=localhost;Database=broker", "PostgreSqlReceiver", "PostgreSqlDeadLetterCleanupService")]
    public async Task EveryServiceThatHasToAsk_IsHandedTheApplicationsHold(string broker, string connectionString, params string[] brokerServices)
    {
        var own = new HoldSwitch(BackgroundWorkKinds.All);
        var configuration = ConfigurationWith(
        [
            .. BrokerSettings(),
            ("MessageBus:Provider", broker),
            ("MessageBus:ConnectionString", connectionString),
            ("InternalCommands:Enabled", "true"),
            ("Webhooks:Enabled", "true"),
            ("Scheduler:Enabled", "true"),
            ("RefreshSessions:Enabled", "true"),
            ("Notifications:RetentionEnabled", "true"),
        ]);
        await using var provider = Build(configuration, after: services =>
        {
            services.AddApplication();
            services.AddServices();
            services.AddScheduledJobs(configuration);
            services.AddWebhooks(configuration);
            services.AddNotificationInfrastructure(configuration);
            services.AddBrokerMessaging(configuration, consumers => consumers.RegisterIntegrationEventConsumer<HeldIntegrationEvent>());
            services.AddSingleton<IBackgroundWorkHold>(own);
        });

        var asking = provider.GetServices<IHostedService>()
            .Select(service => (service.GetType().Name, Hold: HoldOf(service)))
            .Where(service => service.Hold is not null)
            .ToArray();

        asking.Should().OnlyContain(service => ReferenceEquals(service.Hold, own));
        asking.Select(service => service.Name).Should().BeEquivalentTo(
        [
            .. brokerServices,
            "OutboxProcessor",
            "InternalCommandProcessor",
            "InternalCommandLaneProcessor",
            "ScheduledJobRunner",
            "OutboxCleanupService",
            "InternalCommandCleanupService",
            "RefreshSessionCleanupService",
            "NotificationCleanupService",
        ]);
    }

    /// <summary>The hold a service asks: its <c>WorkHold</c>, or the one its gate finds.</summary>
    private static object? HoldOf(IHostedService service)
    {
        const BindingFlags fieldFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        if (service.GetType().GetProperty("WorkHold", fieldFlags) is { } workHold)
        {
            return workHold.GetValue(service);
        }

        // The field of a loop, or the backing field of a receiver's StartGate.
        var gate = service.GetType().GetFields(fieldFlags)
            .SingleOrDefault(field => field.FieldType == typeof(BackgroundWorkGate))?.GetValue(service);
        return gate is null
            ? null
            : ((Func<IBackgroundWorkHold?>)typeof(BackgroundWorkGate).GetFields(fieldFlags)
                .Single(field => field.FieldType == typeof(Func<IBackgroundWorkHold?>)).GetValue(gate)!)();
    }

    public sealed record HeldIntegrationEvent : BaseIntegrationEvent;
}
