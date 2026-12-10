using System.Diagnostics.Metrics;

namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// The origin verification counter. A host exports it by registering the <see cref="MeterName"/>
/// meter: the Aspire service defaults (<c>ConfigureOpenTelemetry</c>) do.
/// </summary>
internal static class OriginSigningMetrics
{
    /// <summary>The meter name.</summary>
    internal const string MeterName = "MMCA.Common.OriginSigning";

    private static readonly Meter Meter = new(MeterName);

    /// <summary>
    /// One count per verified origin, tagged <c>hop</c> (broker, outbox, internal-command),
    /// <c>outcome</c> (verified, unsigned, malformed, unknown-key, mismatch) and <c>action</c>
    /// (accepted, rejected). A non-zero unsigned or mismatch rate after a rollout's cutoff is the
    /// signal to look at.
    /// </summary>
    internal static readonly Counter<long> Verifications = Meter.CreateCounter<long>(
        "mmca.origin.verifications",
        unit: "{origin}",
        description: "Origins verified by a background hop, by hop, outcome and action.");

    internal static string WireName(this OriginHop hop) => hop switch
    {
        OriginHop.Broker => "broker",
        OriginHop.Outbox => "outbox",
        OriginHop.InternalCommand => "internal-command",
        _ => "unknown",
    };
}
