using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Aws.Messaging;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Transports;
using Moq;

namespace MMCA.Common.Aws.Tests.Messaging;

/// <summary>
/// The SQS receiver under a hold on receivers: the queue and its subscriptions are prepared, so messages
/// sent meanwhile are kept, no receive call is made, and the same running receiver starts to receive once
/// the hold ends.
/// </summary>
public sealed class AmazonSqsReceiverHoldTests
{
    private const string QueueUrl = "https://sqs.us-east-1.amazonaws.com/000000000000/orders";

    private static readonly BrokerTopology Topology = new(
        "shop", "orders", [new BrokerSubscription("a", typeof(object), BrokerNaming.Topic("shop", "a"), BrokerConsumerKind.Current)]);

    private readonly FakeTimeProvider _clock = new();
    private readonly Mock<IAmazonSQS> _sqs = new();
    private readonly Mock<IAmazonSimpleNotificationService> _sns = new();
    private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile BackgroundWorkKinds _held = BackgroundWorkKinds.Receivers;
    private int _asked;

    public AmazonSqsReceiverHoldTests()
    {
        _sqs.Setup(c => c.CreateQueueAsync(It.IsAny<CreateQueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateQueueResponse { QueueUrl = QueueUrl });
        _sqs.Setup(c => c.GetQueueAttributesAsync(It.IsAny<GetQueueAttributesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetQueueAttributesResponse
            {
                Attributes = new Dictionary<string, string> { ["QueueArn"] = "arn:aws:sqs:us-east-1:000000000000:orders" },
            });
        _sqs.Setup(c => c.SetQueueAttributesAsync(It.IsAny<SetQueueAttributesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SetQueueAttributesResponse());
        _sqs.Setup(c => c.ReceiveMessageAsync(It.IsAny<ReceiveMessageRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ReceiveMessageRequest _, CancellationToken token) =>
            {
                _received.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new ReceiveMessageResponse();
            });
        _sns.Setup(c => c.CreateTopicAsync(It.IsAny<CreateTopicRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateTopicResponse { TopicArn = "arn:aws:sns:us-east-1:000000000000:shop-a" });
        _sns.Setup(c => c.SubscribeAsync(It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscribeResponse());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WhileHeld_ReceivesNothing_AndAfterwardsReceivesWithoutARestart()
    {
        using var receiver = new AmazonSqsReceiver(
            _sqs.Object,
            Topology,
            new AmazonSqsDeliveryHandler(Mock.Of<IBrokerReceivePipeline>(), _clock, NullLogger.Instance),
            new AmazonSqsTopologyProvisioner(_sqs.Object, _sns.Object, provision: true, NullLogger.Instance),
            new MessageBusSettings(),
            NullLogger.Instance,
            Hold(),
            _clock);

        await receiver.StartAsync(Ct);
        await AdvanceUntilAsync(() => Volatile.Read(ref _asked) >= 3 || _received.Task.IsCompleted);

        _received.Task.IsCompleted.Should().BeFalse("a held receiver takes no message");
        _sns.Verify(c => c.SubscribeAsync(It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()), Times.Once, "messages sent meanwhile are kept");

        _held = BackgroundWorkKinds.None;
        await AdvanceUntilAsync(() => _received.Task.IsCompleted);
        await receiver.StopAsync(Ct);
    }

    [Fact]
    public async Task TheTransport_HandsTheReceiverTheRegisteredHold()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(Mock.Of<IBrokerReceivePipeline>());
        services.AddSingleton(Hold());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MessageBus:AmazonSqs:Region"] = "eu-west-1",
            ["MessageBus:AmazonSqs:AccessKeyId"] = "test",
            ["MessageBus:AmazonSqs:SecretAccessKey"] = "test",
        }).Build();
        new AmazonSqsTransport().Register(services, new BrokerTransportContext(new MessageBusSettings(), null, configuration, Topology));
        services.AddSingleton(new AmazonSqsTopologyProvisioner(_sqs.Object, _sns.Object, provision: true, NullLogger.Instance));
        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetServices<IHostedService>().OfType<AmazonSqsReceiver>().Single();

        await receiver.StartAsync(Ct);
        await AdvanceUntilAsync(() => Volatile.Read(ref _asked) >= 1);
        await receiver.StopAsync(Ct);
    }

    private IBackgroundWorkHold Hold()
    {
        var hold = new Mock<IBackgroundWorkHold>();
        hold.Setup(h => h.GetHeldAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            Interlocked.Increment(ref _asked);
            return ValueTask.FromResult(_held);
        });
        hold.SetupGet(h => h.CommandsAllowedWhileHeld).Returns([]);
        return hold.Object;
    }

    private async Task AdvanceUntilAsync(Func<bool> reached)
    {
        for (var i = 0; i < 200 && !reached(); i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, Ct);
        }

        reached().Should().BeTrue("the receiver should have reached the expected state");
    }
}
