using System.Diagnostics;
using System.Text.Json;
using MMCA.Common.Infrastructure.Persistence.Outbox;

namespace MMCA.Common.Infrastructure.Messaging;

/// <summary>
/// The pieces of the broker wire format the publish side (<see cref="BrokerMessageBus"/>) and the
/// receive side (the receive pipeline) must agree on: the JSON options the body is written and read
/// with, and the trace source both hops report on.
/// </summary>
internal static class BrokerWire
{
    /// <summary>
    /// The trace source of the broker hop: one Producer span per publish and one Consumer span per
    /// delivery, parented across the broker through the W3C <c>traceparent</c> header. Subscribed by
    /// name in MMCA.Common.Aspire, which has no reference to this package.
    /// </summary>
    internal const string ActivitySourceName = "MMCA.Common.Messaging";

    /// <summary>The <c>messaging.system</c> value stamped on both spans.</summary>
    internal const string MessagingSystem = "mmca";

    /// <summary>The shared trace source (see <see cref="ActivitySourceName"/>).</summary>
    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    /// <summary>
    /// The body serializer options: the very instance <c>OutboxMessage</c> serializes its payload with
    /// (the System.Text.Json defaults, so a reference cycle throws), so an event that round-trips
    /// through the outbox round-trips through the broker in exactly the same shape. A shared reference
    /// rather than a copy, so a change to one hop's options cannot leave the other behind.
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOptions = OutboxMessage.SerializerOptions;
}
