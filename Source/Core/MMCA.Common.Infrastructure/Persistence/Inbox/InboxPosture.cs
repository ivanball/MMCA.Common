using MMCA.Common.Infrastructure.Messaging;

namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// The consumer inbox as this host actually runs it: whether it is wired at all
/// (<see cref="MessageBusSettings.IsInboxEnabled"/>) and, if it is, how long its rows dedupe
/// (<see cref="InboxSettings.RetentionDays"/>). Every reader of the inbox horizon (the cleanup sweep,
/// the republish guard, the broker receive pipeline) resolves it through this one rule, so they
/// cannot disagree: a host with no inbox has no inbox rows to purge and no horizon to enforce,
/// whatever <c>Inbox:RetentionDays</c> says.
/// </summary>
public sealed class InboxPosture
{
    /// <summary>Initializes a new instance of the <see cref="InboxPosture"/> class.</summary>
    /// <param name="messageBus">Message-bus settings supplying <see cref="MessageBusSettings.IsInboxEnabled"/>.</param>
    /// <param name="inbox">Inbox settings supplying <see cref="InboxSettings.RetentionDays"/>.</param>
    public InboxPosture(MessageBusSettings messageBus, InboxSettings inbox)
    {
        ArgumentNullException.ThrowIfNull(messageBus);
        ArgumentNullException.ThrowIfNull(inbox);

        IsEnabled = messageBus.IsInboxEnabled;
        RetentionDays = IsEnabled ? inbox.RetentionDays : 0;
    }

    /// <summary>Gets a value indicating whether this host wires the consumer inbox.</summary>
    public bool IsEnabled { get; }

    /// <summary>
    /// Gets the number of days inbox rows are kept: <see cref="InboxSettings.RetentionDays"/> when the
    /// inbox is enabled, otherwise <c>0</c>. <c>0</c> means no inbox sweep runs.
    /// </summary>
    public int RetentionDays { get; }

    /// <summary>
    /// Gets the deduplication horizon, or <see langword="null"/> when there is none: no inbox, or an
    /// inbox that keeps its rows forever (<see cref="RetentionDays"/> <c>0</c>). An event older than
    /// the horizon may have had its inbox rows purged, so it cannot be proven not to have run.
    /// </summary>
    public TimeSpan? Horizon => RetentionDays > 0 ? TimeSpan.FromDays(RetentionDays) : null;
}
