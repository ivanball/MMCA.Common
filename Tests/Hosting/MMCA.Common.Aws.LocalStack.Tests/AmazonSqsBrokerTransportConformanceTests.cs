using System.Text;
using System.Text.Json;
using Amazon.SQS.Model;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Tests.Shared.Messaging;

namespace MMCA.Common.Aws.LocalStack.Tests;

/// <summary>
/// The SQS/SNS broker transport against LocalStack through the shared transport conformance scenarios
/// the built-in RabbitMQ and PostgreSQL tiers run: round trip with every header intact, fan-out to
/// every queue subscribed to a topic, a publish nobody consumes, a delayed redelivery with its count,
/// dead-lettering into <c>{queue}-error</c> with reason and detail, and competing receivers on one
/// queue seeing each message once. The transport is the instance <c>AddAmazonSqsTransport()</c>
/// registers, driven directly with a scripted receive pipeline (no consumer, inbox or database), so
/// the transport's own disposition handling is what is under test. The vendor-specific facts
/// (topology, the packed header attribute, the missing topic) stay in
/// <see cref="AmazonSqsTransportLocalStackTests"/>.
/// </summary>
public sealed class AmazonSqsBrokerTransportConformanceTests(LocalStackFixture localStack) : BrokerTransportConformanceTestsBase
{
    /// <summary>SNS caps a topic name at 256 characters and SQS a queue name at 80 (AmazonSqsEntityNames).</summary>
    private const int MaxTopicNameLength = 256;

    private const int MaxQueueNameLength = 80;

    private const string PackedHeadersAttribute = "mmca-headers";

    private static readonly IBrokerTransport Transport = (IBrokerTransport)new ServiceCollection()
        .AddAmazonSqsTransport()
        .Single(descriptor => descriptor.ServiceType == typeof(IBrokerTransport))
        .ImplementationInstance!;

    protected override void RegisterTransport(IServiceCollection services, MessageBusSettings settings, IConfiguration configuration, BrokerTopology topology) =>
        Transport.Register(
            services,
            new BrokerTransportContext(
                settings,
                connectionString: null,
                LocalStackFixture.ConfigurationWith(localStack.MessageBusSettings(topology.QueueName)),
                topology));

    protected override async Task WaitUntilReceivingAsync(string queue, IReadOnlyList<string> topics, int receivers)
    {
        // SQS has no consumer count to read; a queue subscribed to every topic is what makes a publish
        // that follows land, and a receiver that starts polling later still finds the message waiting.
        using var sns = localStack.CreateSnsClient();
        var queueSuffix = ":" + BrokerNaming.Fit(queue, MaxQueueNameLength);
        var deadline = DateTimeOffset.UtcNow + Timeout;
        foreach (var topic in topics.Select(topic => BrokerNaming.Fit(topic, MaxTopicNameLength)))
        {
            while (true)
            {
                var topicArn = (await sns.FindTopicAsync(topic))?.TopicArn;
                if (topicArn is not null
                    && (await sns.ListSubscriptionsByTopicAsync(topicArn, Ct)).Subscriptions?.Exists(s => s.Endpoint.EndsWith(queueSuffix, StringComparison.Ordinal)) == true)
                {
                    break;
                }

                DateTimeOffset.UtcNow.Should().BeBefore(deadline, "the receiver subscribes its queue to every topic it consumes");
                await Task.Delay(250, Ct);
            }
        }
    }

    protected override async Task AssertSettledAsync(string queue)
    {
        using var sqs = localStack.CreateSqsClient();
        var queueUrl = (await sqs.GetQueueUrlAsync(BrokerNaming.Fit(queue, MaxQueueNameLength), Ct)).QueueUrl;
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (true)
        {
            var attributes = await sqs.GetQueueAttributesAsync(
                new GetQueueAttributesRequest
                {
                    QueueUrl = queueUrl,
                    AttributeNames = ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible", "ApproximateNumberOfMessagesDelayed"],
                },
                Ct);
            if (attributes.ApproximateNumberOfMessages == 0
                && attributes.ApproximateNumberOfMessagesNotVisible == 0
                && attributes.ApproximateNumberOfMessagesDelayed == 0)
            {
                return;
            }

            DateTimeOffset.UtcNow.Should().BeBefore(deadline, "every message on the queue should be settled (deleted)");
            await Task.Delay(250, Ct);
        }
    }

    protected override async Task<IReadOnlyList<DeadLetteredMessage>> ReadDeadLettersAsync(string queue)
    {
        using var sqs = localStack.CreateSqsClient();
        var errorQueueUrl = (await sqs.GetQueueUrlAsync(BrokerNaming.Fit(queue + "-error", MaxQueueNameLength), Ct)).QueueUrl;
        var response = await sqs.ReceiveMessageAsync(
            new ReceiveMessageRequest { QueueUrl = errorQueueUrl, MaxNumberOfMessages = 10, WaitTimeSeconds = 1, MessageAttributeNames = ["All"] },
            Ct);

        List<DeadLetteredMessage> deadLetters = [];
        foreach (var message in response.Messages ?? [])
        {
            var headers = Unpack(message);
            deadLetters.Add(new DeadLetteredMessage(
                headers.GetValueOrDefault("mmca-dead-letter-reason") ?? string.Empty,
                headers.GetValueOrDefault("mmca-dead-letter-detail"),
                Encoding.UTF8.GetBytes(message.Body ?? string.Empty)));
            await sqs.DeleteMessageAsync(errorQueueUrl, message.ReceiptHandle, Ct);
        }

        return deadLetters;
    }

    private static Dictionary<string, string> Unpack(Message message)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (message.MessageAttributes?.TryGetValue(PackedHeadersAttribute, out var packed) != true)
        {
            return headers;
        }

        using var document = JsonDocument.Parse(packed!.StringValue);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            headers[property.Name] = property.Value.GetString()!;
        }

        return headers;
    }
}
