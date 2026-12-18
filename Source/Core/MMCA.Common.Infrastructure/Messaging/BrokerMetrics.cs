using System.Diagnostics.Metrics;

namespace MMCA.Common.Infrastructure.Messaging;

/// <summary>
/// OpenTelemetry instruments for the broker transport: dead-lettered messages counted by the
/// broker receive pipeline (and by the PostgreSQL receiver at its delivery limit), failed settles
/// counted by the built-in RabbitMQ and PostgreSQL receivers, the dead-letter depth the PostgreSQL
/// transport records on each retention sweep, and publishes rejected by the open circuit breaker of
/// the outbox publish path. A host exports them by registering the <see cref="MeterName"/> meter:
/// the Aspire service defaults (<c>ConfigureOpenTelemetry</c>) already do. The meter name is
/// duplicated as a literal in MMCA.Common.Aspire because that package has no reference to
/// Infrastructure.
/// <para>
/// One meter serves every broker instrument. Never create a second <see cref="Meter"/> with this
/// name: a duplicate instance publishes a parallel set of instruments under the same meter name,
/// and a listener enabling one of them silently misses the measurements recorded on the other.
/// </para>
/// </summary>
internal static class BrokerMetrics
{
    /// <summary>OpenTelemetry meter name for broker transport metrics.</summary>
    internal const string MeterName = "MMCA.Common.Broker";

    private static readonly Meter Meter = new(MeterName);

    /// <summary>The <c>event_type</c> tag of a dead letter whose event this host does not consume.</summary>
    internal const string UnknownEventType = "unknown";

    /// <summary>
    /// Every message the framework dead-letters, tagged by <c>event_type</c>, <c>queue</c> and
    /// <c>reason</c> (the dead-letter reason written on the message): handlers that failed every retry
    /// and redelivery, a message refused before any handler ran (unknown event, undeserializable body,
    /// past the inbox horizon, unverified origin), and (PostgreSQL) too many claims without a decision.
    /// A non-zero rate here means events are being lost to the dead-letter location, so it is the
    /// natural alert target for consumer health. Record it through <see cref="CountDeadLetter"/> only.
    /// </summary>
    private static readonly Counter<long> FaultCounter = Meter.CreateCounter<long>(
        "broker.fault.count",
        unit: "messages",
        description: "Number of broker messages dead-lettered by the framework, tagged by event type, queue and reason.");

    /// <summary>
    /// Messages whose settle failed after the pipeline decided (the ack, delete, redelivery or
    /// dead-letter write did not go through), tagged by <c>transport</c> and <c>queue</c>. Each is
    /// offered again after <c>BrokerTransportPolicies.SettleFailureBackoff</c>; a steady rate means the
    /// transport cannot settle at all (a permission or dead-letter location problem), so the same
    /// messages keep coming back.
    /// </summary>
    internal static readonly Counter<long> SettleFailureCounter = Meter.CreateCounter<long>(
        "broker.settle.failure.count",
        unit: "messages",
        description: "Number of broker messages whose settle failed after the pipeline decided, tagged by transport and queue.");

    /// <summary>
    /// Dead letters held for a queue, tagged by <c>transport</c> and <c>queue</c>, recorded once per
    /// retention sweep by a transport that keeps its own dead-letter store (the PostgreSQL transport's
    /// <c>dead_letters</c> table). A depth that keeps rising is events nobody has triaged.
    /// </summary>
    internal static readonly Gauge<long> DeadLetterDepthGauge = Meter.CreateGauge<long>(
        "broker.dead_letter.depth",
        unit: "messages",
        description: "Dead letters held for a queue, recorded on each retention sweep, tagged by transport and queue.");

    /// <summary>
    /// Times the outbox broker-publish circuit breaker rejected a publish because the circuit was
    /// open, tagged by <c>event_type</c>. Distinct from a publish failure: these attempts never
    /// reached the broker at all, which is the whole point of the breaker (fail fast rather than
    /// stack publish timeouts against a dead broker). The affected rows stay leased and are
    /// retried on a later cycle.
    /// </summary>
    internal static readonly Counter<long> CircuitOpenCounter = Meter.CreateCounter<long>(
        "broker.circuit.open.count",
        unit: "messages",
        description: "Number of outbox publishes short-circuited by the open broker circuit breaker, tagged by event type.");

    /// <summary>Counts one dead-lettered message on <c>broker.fault.count</c>.</summary>
    /// <param name="eventType">
    /// The subscribed event's CLR type name, or <see langword="null"/> when this host does not consume
    /// the event. Never the event name a message carries: a publisher controls that header, so as a tag
    /// value it would make the number of metric series unbounded.
    /// </param>
    /// <param name="queue">The host's queue.</param>
    /// <param name="reason">The dead-letter reason, one of the framework's fixed values.</param>
    internal static void CountDeadLetter(string? eventType, string queue, string reason) =>
        FaultCounter.Add(
            1,
            new KeyValuePair<string, object?>("event_type", eventType ?? UnknownEventType),
            new KeyValuePair<string, object?>("queue", queue),
            new KeyValuePair<string, object?>("reason", reason));
}
