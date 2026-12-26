using AwesomeAssertions;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Azure.Messaging;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Transports;
using Moq;

namespace MMCA.Common.Azure.Tests.Messaging;

/// <summary>
/// The Azure Service Bus receiver under a hold on receivers: no processor is created while it is held,
/// and the same running receiver starts one once the hold ends. The clock shortens the five seconds
/// between two questions; nothing here opens a connection.
/// </summary>
public sealed class AzureServiceBusReceiverHoldTests
{
    private const string ConnectionString =
        "Endpoint=sb://mmca-test.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cmVkYWN0ZWQ=";

    private static readonly BrokerTopology Topology = new(
        "demo", "orders", [new BrokerSubscription("a", typeof(object), "demo-a", BrokerConsumerKind.Current)]);

    private readonly TaskCompletionSource _askedOften = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile BackgroundWorkKinds _held = BackgroundWorkKinds.Receivers;
    private int _asked;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WhileHeld_CreatesNoProcessor_AndAfterwardsProcessesWithoutARestart()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = new Mock<ServiceBusProcessor>();
        processor.Setup(p => p.StartProcessingAsync(It.IsAny<CancellationToken>()))
            .Callback(() => started.TrySetResult())
            .Returns(Task.CompletedTask);
        var client = new Mock<ServiceBusClient>();
        client.Setup(c => c.CreateSender(It.IsAny<string>())).Returns(Mock.Of<ServiceBusSender>());
        client.Setup(c => c.CreateProcessor(It.IsAny<string>(), It.IsAny<ServiceBusProcessorOptions>())).Returns(processor.Object);
        await using var connection = new AzureServiceBusConnection(
            new AzureServiceBusEndpoint(null, null, ConnectionString, ConnectionString, isEmulator: false), client.Object);
        using var receiver = new AzureServiceBusReceiver(
            connection,
            Topology,
            new AzureServiceBusDeliveryHandler(Mock.Of<IBrokerReceivePipeline>(), TimeProvider.System, NullLogger.Instance),
            provisioner: null,
            new MessageBusSettings(),
            NullLogger.Instance,
            Hold(),
            new ShortTimers());

        await receiver.StartAsync(Ct);
        await Task.WhenAny(_askedOften.Task, started.Task).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        client.Verify(
            c => c.CreateProcessor(It.IsAny<string>(), It.IsAny<ServiceBusProcessorOptions>()), Times.Never, "a held receiver takes no message");

        _held = BackgroundWorkKinds.None;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await receiver.StopAsync(Ct);
    }

    [Fact]
    public async Task TheTransport_HandsTheReceiverTheRegisteredHold()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<TimeProvider>(new ShortTimers());
        services.AddSingleton(Mock.Of<IBrokerReceivePipeline>());
        services.AddSingleton(Hold());
        new AzureServiceBusTransport().Register(services, new BrokerTransportContext(
            new MessageBusSettings { ProvisionTopology = false }, ConnectionString, new ConfigurationBuilder().Build(), Topology));
        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetServices<IHostedService>().OfType<AzureServiceBusReceiver>().Single();

        await receiver.StartAsync(Ct);
        await _askedOften.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await receiver.StopAsync(Ct);

        Volatile.Read(ref _asked).Should().BeGreaterThanOrEqualTo(3);
    }

    private IBackgroundWorkHold Hold()
    {
        var hold = new Mock<IBackgroundWorkHold>();
        hold.Setup(h => h.GetHeldAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (Interlocked.Increment(ref _asked) >= 3)
            {
                _askedOften.TrySetResult();
            }

            return ValueTask.FromResult(_held);
        });
        hold.SetupGet(h => h.CommandsAllowedWhileHeld).Returns([]);
        return hold.Object;
    }

    /// <summary>A clock whose timers fire after 10 milliseconds, whatever they were asked for.</summary>
    private sealed class ShortTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(10), period);
    }
}
