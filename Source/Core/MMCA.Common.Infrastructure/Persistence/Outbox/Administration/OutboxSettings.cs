using System.ComponentModel.DataAnnotations;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Administration;

/// <summary>
/// Configuration for the outbox background processor, bound from the <c>Outbox</c> section.
/// All properties have sensible defaults so the section is optional in <c>appsettings.json</c>.
/// </summary>
public sealed class OutboxSettings
{
    /// <summary>Configuration section name used for options binding.</summary>
    public static readonly string SectionName = "Outbox";

    /// <summary>Gets the maximum number of outbox messages to process per polling cycle.</summary>
    [Range(1, 1000)]
    public int BatchSize { get; init; } = 50;

    /// <summary>
    /// Gets the maximum number of delivery attempts before a failing message is dead-lettered. The
    /// setting decides only WHEN a failing row is abandoned: the abandonment itself is recorded on
    /// the row (<c>OutboxMessage.DeadLetteredOn</c>), so changing this value neither replays existing
    /// dead letters nor abandons rows that are still pending.
    /// </summary>
    [Range(1, 20)]
    public int MaxRetries { get; init; } = 5;

    /// <summary>
    /// Gets the fallback polling interval in seconds. With signal-based wakeup, this acts as
    /// a safety net — the outbox processor normally wakes immediately on new entries, and when
    /// it sees pending-but-not-yet-eligible messages it smart-waits only until the earliest one
    /// becomes eligible. Deployed environments can therefore set this high (e.g. 300) to cut
    /// idle polling without adding latency for real messages.
    /// </summary>
    [Range(1, 3600)]
    public int PollingIntervalSeconds { get; init; } = 2;

    /// <summary>
    /// Gets the delay in seconds after message creation before it becomes eligible for processing.
    /// Defaults to 0, so an integration event is published as soon as the post-save signal wakes the
    /// processor (tens of milliseconds) instead of several seconds later. The delay does not bound the
    /// duplicate-dispatch window: on the async save path local domain-event rows are inserted under
    /// the <see cref="LeaseSeconds"/> lease, so the in-process pipeline (save -> dispatch -> mark
    /// processed) races the processor only once that lease expires, and sync-path rows never dispatch
    /// in-process. Handlers are required to be idempotent regardless (at-least-once delivery). Set it
    /// above 0 only to hold rows back deliberately, for example to give a failed in-process local
    /// dispatch a pause before the processor retries it.
    /// </summary>
    [Range(0, 600)]
    public int ProcessingDelaySeconds { get; init; }

    /// <summary>
    /// Gets the engine of the data source where integration events published via
    /// <c>IEventBus</c> are written to the outbox. Must be a relational provider that
    /// supports the outbox table (SQL Server, PostgreSQL or SQLite).
    /// Defaults to <see cref="DataSource.SQLServer"/>.
    /// </summary>
    public DataSource DataSource { get; init; } = DataSource.SQLServer;

    /// <summary>
    /// Gets the <b>logical</b> data source name (paired with <see cref="DataSource"/>) where
    /// integration events published via <c>IEventBus</c> are written to the outbox.
    /// Defaults to <see cref="DataSourceKey.DefaultName"/> (the top-level connection strings),
    /// preserving single-database behavior. The outbox <em>processor</em> is not limited to this
    /// source — it drains the outbox table of every relational physical source in use.
    /// </summary>
    public string DatabaseName { get; init; } = DataSourceKey.DefaultName;

    /// <summary>
    /// Gets the number of days a <b>processed</b> outbox message is retained before
    /// <c>OutboxCleanupService</c> purges it. Set to <c>0</c> to keep processed rows indefinitely;
    /// that switches off only this sweep, not the dead-letter or inbox sweeps, which run on their
    /// own windows (<see cref="DeadLetterRetentionDays"/>, <c>Inbox:RetentionDays</c>). Defaults to
    /// <c>7</c>.
    /// </summary>
    [Range(0, 3650)]
    public int RetentionDays { get; init; } = 7;

    /// <summary>
    /// Gets how often, in hours, <c>OutboxCleanupService</c> runs its purge sweep across every
    /// relational data source in use. Ignored when every retention window is off
    /// (<see cref="RetentionDays"/>, the dead-letter window and, where the host has an inbox,
    /// <c>Inbox:RetentionDays</c>), because the service then does not run.
    /// Defaults to <c>6</c>.
    /// </summary>
    [Range(1, 168)]
    public int CleanupIntervalHours { get; init; } = 6;

    /// <summary>
    /// Gets how long, in seconds, a processor replica's claim on a batch of outbox rows lasts.
    /// Other replicas skip rows with an unexpired lease, so concurrent replicas never
    /// double-dispatch; if a replica dies mid-batch, its rows become claimable again once the
    /// lease expires. The lease is checked before each row is dispatched and renewed for the rows
    /// not yet dispatched only once less than half of it remains, so half the lease must
    /// comfortably exceed the time to dispatch one message. Local domain-event rows, and the rows
    /// <c>InProcessEventBus</c> publishes, are also inserted under this lease while their in-process
    /// dispatch runs. Defaults to <c>300</c>.
    /// </summary>
    [Range(10, 3600)]
    public int LeaseSeconds { get; init; } = 300;

    /// <summary>
    /// Gets the base, in seconds, of the exponential backoff applied to a FAILED message before it
    /// is retried (attempt <c>n</c> waits <c>RetryBackoffBaseSeconds * 2^(n-1)</c>, multiplied by a
    /// random jitter factor in [0.8, 1.2] so rows that failed together do not retry in lockstep,
    /// then capped at <see cref="LeaseSeconds"/>). Defaults to <c>10</c>.
    /// </summary>
    /// <remarks>
    /// A failed message keeps its claim until this backoff elapses. Before this setting existed the
    /// claim was simply never cleared, so a failure was retried only after the FULL
    /// <see cref="LeaseSeconds"/> (300s by default) regardless of <see cref="PollingIntervalSeconds"/>
    /// or an explicit signal: the real retry cadence was an accident of the lease rather than a
    /// decision. Making it explicit both shortens the first retries and keeps a permanently failing
    /// message from spinning.
    /// </remarks>
    [Range(1, 3600)]
    public int RetryBackoffBaseSeconds { get; init; } = 10;

    /// <summary>
    /// Gets the number of days a <b>dead-lettered</b> outbox message (retries exhausted or event type
    /// unresolvable, never delivered) is retained before <c>OutboxCleanupService</c> purges it.
    /// <c>0</c> (the default) falls back to <see cref="RetentionDays"/>, so dead letters are kept
    /// forever only when both are 0. Set it higher than <see cref="RetentionDays"/> to keep failed
    /// payloads around longer for diagnosis and manual replay; it is honoured even when
    /// <see cref="RetentionDays"/> is 0. The window runs from the moment the row was dead-lettered
    /// (its <c>DeadLetteredOn</c> stamp), which a replay clears and the next dead-lettering stamps
    /// again.
    /// </summary>
    [Range(0, 3650)]
    public int DeadLetterRetentionDays { get; init; }
}
