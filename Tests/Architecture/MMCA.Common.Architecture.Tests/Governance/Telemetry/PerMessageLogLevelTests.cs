using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Telemetry;

/// <summary>
/// Runs the per-message log-level rule (<see cref="PerMessageLogLevelTestsBase"/>) over the
/// framework's own messaging pipeline: the outbox, the inbox, internal commands and the broker
/// consumers and transports. The outbox success line (<c>OutboxProcessor.LogMessageProcessed</c>) is
/// the model: Debug, because it fires once per dispatched message. The allow list holds the lines that
/// fire per message but only on misconfiguration, where Information is what makes the
/// misconfiguration visible.
/// </summary>
public sealed class PerMessageLogLevelTests : PerMessageLogLevelTestsBase
{
    private const string Consumers = "MMCA.Common.Infrastructure.Messaging.Consumers";

    protected override IReadOnlyCollection<Assembly> PipelineAssemblies { get; } =
        [typeof(AuditTrailSettings).Assembly];

    protected override IReadOnlyCollection<string> PipelineNamespaces { get; } =
    [
        "MMCA.Common.Infrastructure.Messaging",
        "MMCA.Common.Infrastructure.Persistence.Outbox",
        "MMCA.Common.Infrastructure.Persistence.Inbox",
        "MMCA.Common.Infrastructure.Persistence.InternalCommands",
    ];

    protected override IReadOnlyDictionary<string, string> AllowedInformationLogs { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [$"{Consumers}.IntegrationEventConsumer`1.LogNoHandlers"] =
                "Fires only when this process subscribes to an event but registers no handler for it: a "
                + "misconfigured consumer service, whose message the broker then completes without action. "
                + "At Debug the misconfiguration would be invisible in every deployment.",
            [$"{Consumers}.UpcastingIntegrationEventConsumer`1.LogNoUpcaster"] =
                "Fires only when a host registers an upcasting consumer for a retired contract but no "
                + "IEventUpcaster for it, so handlers of the original contract run instead: a "
                + "misconfiguration that must be visible.",
            [$"{Consumers}.UpcastingIntegrationEventConsumer`1.LogNoHandlers"] =
                "The upcasting twin of IntegrationEventConsumer.LogNoHandlers: no handler for the terminal "
                + "contract is registered in this process, so the message completes without action. Fires "
                + "only on that misconfiguration.",
        };
}
