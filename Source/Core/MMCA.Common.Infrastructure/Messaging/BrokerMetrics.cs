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

    /// <summary>
    /// Messages dead-lettered after exhausting their in-process retries and second-level redeliveries,
    /// or (PostgreSQL) after too many claims without a decision, tagged by <c>event_type</c> and <c>queue</c>. A non-zero rate here means events
    /// are being lost to the dead-letter location, so it is the natural alert target for consumer health.
    /// </summary>
    internal static readonly Counter<long> FaultCounter = Meter.CreateCounter<long>(
        "broker.fault.count",
        unit: "messages",
        description: "Number of integration events that exhausted retries and redeliveries and were dead-lettered, tagged by event type and queue.");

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
}
