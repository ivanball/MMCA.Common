namespace MMCA.Common.Infrastructure.Messaging.Transports.PostgreSql;

/// <summary>The resolved knobs of one <see cref="PostgreSqlReceiver"/>.</summary>
/// <param name="Concurrency">How many rows are processed at once.</param>
/// <param name="ClaimBatchSize">The most rows one claim takes (never more than the free slots).</param>
/// <param name="MigrateOnStartup">Whether to wait for the schema migration before receiving.</param>
/// <param name="ProvisionTopology">Whether to bind the queue's topics in <c>subscriptions</c> at start.</param>
/// <param name="Lease">How long a claim holds.</param>
/// <param name="RenewInterval">How often the leases of in-flight rows are renewed; shorter than <paramref name="Lease"/>.</param>
/// <param name="PollInterval">The longest the receiver sleeps without a notification before it looks again.</param>
internal sealed record PostgreSqlReceiverOptions(
    int Concurrency,
    int ClaimBatchSize,
    bool MigrateOnStartup,
    bool ProvisionTopology,
    TimeSpan Lease,
    TimeSpan RenewInterval,
    TimeSpan PollInterval)
{
    /// <summary>
    /// The most claims of one row that no redelivery explains before the row is dead-lettered with
    /// <see cref="PostgreSqlReceiver.DeliveryLimitReason"/>. A claim is explained when the pipeline asked
    /// for a second-level redelivery (counted in <c>mmca-redelivery-count</c>); every other re-claim
    /// means the previous claim ended without a decision: the process died or hung on the message (a
    /// poison message that kills the host is re-claimed forever otherwise), the host stopped mid-message,
    /// or a settle failed. Ten leaves room for a run of deploys and settle blips, which a healthy
    /// message also sees.
    /// </summary>
    internal const int MaxUnexplainedClaims = 10;

    /// <summary>The default lease: long enough to ride out a renewal missed to a database blip.</summary>
    internal static readonly TimeSpan DefaultLease = TimeSpan.FromSeconds(60);

    /// <summary>The default renewal: every third of the default lease, so one missed renewal does not lose the claim.</summary>
    internal static readonly TimeSpan DefaultRenewInterval = TimeSpan.FromSeconds(20);

    /// <summary>The default polling fallback when no notification arrives.</summary>
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Resolves the options from the shared settings: concurrency from
    /// <c>MessageBus:ConcurrentMessageLimit</c> (else the processor count), the claim batch from
    /// <c>MessageBus:PrefetchCount</c> (else the concurrency, and never above it).
    /// </summary>
    /// <param name="settings">The bound <c>MessageBus</c> section.</param>
    /// <param name="migrateOnStartup">Whether the host migrates the schema at startup.</param>
    /// <returns>The receiver options.</returns>
    internal static PostgreSqlReceiverOptions From(MessageBusSettings settings, bool migrateOnStartup)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var concurrency = Math.Max(1, settings.ConcurrentMessageLimit ?? Environment.ProcessorCount);
        var batch = Math.Clamp(settings.PrefetchCount ?? concurrency, 1, concurrency);

        return new PostgreSqlReceiverOptions(
            concurrency,
            batch,
            migrateOnStartup,
            settings.ProvisionTopology,
            DefaultLease,
            DefaultRenewInterval,
            DefaultPollInterval);
    }
}
