using AwesomeAssertions;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Tests.Shared.Messaging;

namespace MMCA.Common.Azure.ServiceBusEmulator.Tests;

/// <summary>
/// The Azure Service Bus broker transport against the emulator through the shared transport
/// conformance scenarios the built-in RabbitMQ and PostgreSQL tiers run: round trip with every header
/// intact, fan-out to every queue whose subscription forwards from a topic, a publish nobody consumes,
/// a scheduled redelivery with its count, dead-lettering into the native dead-letter queue with reason
/// and detail, and competing receivers on one queue seeing each message once. The transport is the
/// instance <c>AddAzureServiceBusTransport()</c> registers, driven directly with a scripted receive
/// pipeline (no consumer, inbox or database), so the transport's own disposition handling is what is
/// under test. The vendor-specific facts (topology, an unknown event, the missing topic) stay in
/// <see cref="AzureServiceBusEmulatorTransportTests"/>.
/// <para>
/// Runs in the emulator collection, so it shares the one warm container and runs serially with the
/// other classes: each scenario provisions its own small topology through the throttled admin plane,
/// which is why <see cref="WaitUntilReceivingAsync"/> waits longer than the scenarios' own timeout.
/// </para>
/// </summary>
[Collection(ServiceBusEmulatorCollection.Name)]
public sealed class AzureServiceBusBrokerTransportConformanceTests(ServiceBusEmulatorFixture emulator) : BrokerTransportConformanceTestsBase
{
    /// <summary>A topic or queue path fits 260 characters and a subscription 50 (AzureServiceBusEntityNames).</summary>
    private const int MaxEntityPathLength = 260;

    private const int MaxSubscriptionNameLength = 50;

    private static readonly TimeSpan ProvisioningTimeout = TimeSpan.FromMinutes(2);

    private static readonly IBrokerTransport Transport = (IBrokerTransport)new ServiceCollection()
        .AddAzureServiceBusTransport()
        .Single(descriptor => descriptor.ServiceType == typeof(IBrokerTransport))
        .ImplementationInstance!;

    protected override void RegisterTransport(IServiceCollection services, MessageBusSettings settings, IConfiguration configuration, BrokerTopology topology) =>
        Transport.Register(
            services,
            new BrokerTransportContext(
                new MessageBusSettings
                {
                    ConcurrentMessageLimit = settings.ConcurrentMessageLimit,
                    EmulatorAdminEndpoint = emulator.AdminEndpoint,
                },
                emulator.ConnectionString,
                configuration,
                topology));

    protected override async Task WaitUntilReceivingAsync(string queue, IReadOnlyList<string> topics, int receivers)
    {
        // The admin plane has no receiver count to read; a forwarding subscription per topic is what
        // makes a publish that follows land, and a processor that connects later still finds the
        // message waiting on the queue.
        var subscription = BrokerNaming.Fit(queue, MaxSubscriptionNameLength);
        var deadline = DateTimeOffset.UtcNow + ProvisioningTimeout;
        foreach (var topic in topics.Select(topic => BrokerNaming.Fit(topic, MaxEntityPathLength)))
        {
            while (!(await emulator.AdminClient.SubscriptionExistsAsync(topic, subscription, Ct)).Value)
            {
                DateTimeOffset.UtcNow.Should().BeBefore(deadline, "the receiver provisions a forwarding subscription per consumed topic");
                await Task.Delay(500, Ct);
            }
        }
    }

    protected override async Task AssertSettledAsync(string queue)
    {
        // A peek sees active, locked and scheduled messages alike, so an empty peek means every
        // delivery was completed or dead-lettered.
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (true)
        {
            var receiver = emulator.Client.CreateReceiver(BrokerNaming.Fit(queue, MaxEntityPathLength));
            await using (receiver)
            {
                if (await receiver.PeekMessageAsync(cancellationToken: Ct) is null)
                {
                    return;
                }
            }

            DateTimeOffset.UtcNow.Should().BeBefore(deadline, "every message on the queue should be settled");
            await Task.Delay(250, Ct);
        }
    }

    protected override async Task<IReadOnlyList<DeadLetteredMessage>> ReadDeadLettersAsync(string queue)
    {
        var receiver = emulator.Client.CreateReceiver(
            BrokerNaming.Fit(queue, MaxEntityPathLength),
            new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter, ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete });
        await using (receiver)
        {
            var messages = await receiver.ReceiveMessagesAsync(maxMessages: 10, maxWaitTime: TimeSpan.FromSeconds(1), Ct);

            return
            [
                .. messages.Select(message => new DeadLetteredMessage(
                    message.DeadLetterReason ?? string.Empty,
                    message.DeadLetterErrorDescription,
                    message.Body.ToArray())),
            ];
        }
    }
}
