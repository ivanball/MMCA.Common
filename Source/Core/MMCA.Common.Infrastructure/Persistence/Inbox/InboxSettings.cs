using System.ComponentModel.DataAnnotations;

namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// Configuration for the consumer-side idempotency inbox (<see cref="InboxMessage"/>), bound from the
/// <c>Inbox</c> section. Read only where the inbox is enabled (<c>MessageBusSettings.IsInboxEnabled</c>,
/// a broker transport), through <see cref="InboxPosture"/>; the section is optional.
/// </summary>
public sealed class InboxSettings
{
    /// <summary>Configuration section name used for options binding.</summary>
    public static readonly string SectionName = "Inbox";

    /// <summary>
    /// Gets the number of days an <see cref="InboxMessage"/> row is kept before
    /// <c>OutboxCleanupService</c> purges it, which is also this host's deduplication HORIZON: a
    /// redelivery of an event whose rows were already purged would run its handlers again. Defaults
    /// to <c>30</c>, independent of <c>Outbox:RetentionDays</c>, so the dedup window and the outbox
    /// table size are two separate decisions.
    /// <para>
    /// The horizon is enforced on both sides. The broker receive pipeline dead-letters, with a
    /// Warning and without running any handler, an event whose <c>DateOccurred</c> is older than
    /// the horizon (a resubmit from a broker dead-letter queue, which brokers keep indefinitely by
    /// default, is the usual route), because its inbox rows may already be gone. And
    /// <c>IOutboxAdministration.RepublishProcessedAsync</c> refuses a window that starts before the
    /// horizon, since every event in it would meet that same refusal at the consumer. Set it at
    /// least as long as the longest delay after which a message can still be redelivered or
    /// resubmitted. <c>0</c> keeps inbox rows forever and turns both checks off.
    /// </para>
    /// </summary>
    [Range(0, 3650)]
    public int RetentionDays { get; init; } = 30;
}
