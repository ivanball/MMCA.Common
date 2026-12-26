using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Transports.PostgreSql;
using MMCA.Common.Infrastructure.Messaging.Transports.RabbitMq;
using MMCA.Common.Infrastructure.Tests.Messaging.Transports.PostgreSql;
using MMCA.Common.Infrastructure.Tests.Scheduling;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using RabbitMQ.Client;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// The PostgreSQL and RabbitMQ receivers under a hold: the queue is prepared, so messages sent meanwhile
/// are kept, none is taken, and the same running receiver starts to take them once the hold ends. The
/// receivers of the cloud packages are covered in their own test projects.
/// </summary>
public sealed class HeldReceiverTests
{
    private static readonly BrokerTopology Topology = new(
        "demo", "demo-billing", [new BrokerSubscription("order-placed", typeof(object), "demo-order-placed", BrokerConsumerKind.Current)]);

    private readonly FakeTimeProvider _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PostgreSql_WhileHeld_TakesNothing_AndAfterwardsReceivesWithoutARestart()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Receivers);
        var store = new FakePostgreSqlMessageStore();
        var row = store.Enqueue();
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new Mock<IBrokerReceivePipeline>();
        pipeline.Setup(p => p.ProcessAsync(It.IsAny<IncomingBrokerMessage>(), It.IsAny<CancellationToken>()))
            .Callback(() => processed.TrySetResult())
            .ReturnsAsync(BrokerDisposition.Complete);
        using var receiver = new PostgreSqlReceiver(
            Topology,
            pipeline.Object,
            store,
            new PostgreSqlReceiverOptions(1, 1, true, true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(50)),
            NullLogger<PostgreSqlReceiver>.Instance)
        {
            StartGate = Gate(hold),
        };

        await receiver.StartAsync(Ct);
        await AskedOrProcessedAsync(hold, processed.Task);

        pipeline.Invocations.Should().BeEmpty("a held receiver takes no message");
        store.PendingCount.Should().Be(1, "the message waits in the queue");
        store.Subscriptions.Should().ContainSingle("the queue is subscribed, so messages sent meanwhile are kept");

        hold.Held = BackgroundWorkKinds.All & ~BackgroundWorkKinds.Receivers;
        await FakeClockLoop.AdvanceUntilAsync(_clock, TimeSpan.FromSeconds(5), processed.Task);
        await receiver.StopAsync(Ct);

        store.Completed.Concat(store.Released).Should().ContainSingle().Which.Should().BeSameAs(row);
    }

    [Fact]
    public async Task RabbitMq_WhileHeld_OpensNoConsumer_AndAfterwardsConsumesWithoutARestart()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Receivers);
        var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(true);
        channel.Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>?>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback(() => consuming.TrySetResult())
            .ReturnsAsync("consumer");
        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>())).ReturnsAsync(channel.Object);
        var factory = new Mock<IConnectionFactory>();
        factory.Setup(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        using var receiver = new RabbitMqReceiver(
            Topology,
            Mock.Of<IBrokerReceivePipeline>(),
            new RabbitMqConnectionSource(factory.Object),
            new RabbitMqProvisioner(provisionTopology: true),
            prefetchCount: 1,
            concurrency: 1,
            NullLogger<RabbitMqReceiver>.Instance)
        {
            StartGate = Gate(hold),
        };

        await receiver.StartAsync(Ct);
        await AskedOrProcessedAsync(hold, consuming.Task);

        Calls(channel, nameof(IChannel.BasicConsumeAsync)).Should().Be(0, "a held receiver registers no consumer");
        Calls(channel, nameof(IChannel.QueueBindAsync)).Should().Be(1, "the queue is bound, so messages sent meanwhile are kept");

        hold.Held = BackgroundWorkKinds.None;
        await FakeClockLoop.AdvanceUntilAsync(_clock, TimeSpan.FromSeconds(5), consuming.Task);
        await receiver.StopAsync(Ct);

        Calls(channel, nameof(IChannel.BasicConsumeAsync)).Should().Be(1);
    }

    private BackgroundWorkGate Gate(HoldSwitch hold) =>
        new(() => hold, BackgroundWorkKinds.Receivers, "Receiver", _clock, NullLogger.Instance);

    private static int Calls(Mock<IChannel> channel, string method) =>
        channel.Invocations.Count(i => string.Equals(i.Method.Name, method, StringComparison.Ordinal));

    /// <summary>Waits until the receiver asked three times, or took a message although it is held.</summary>
    private Task AskedOrProcessedAsync(HoldSwitch hold, Task took) =>
        FakeClockLoop.AdvanceUntilAsync(_clock, TimeSpan.FromSeconds(5), Task.WhenAny(hold.WhenReadAsync(3), took));
}
