namespace MMCA.Common.UI.Common.Settings;

/// <summary>
/// Strongly-typed options bound to the <c>"NotificationBell"</c> configuration section: how often the
/// unread badge re-reads the API, and how old its count may be before a navigation re-reads it.
/// <para>
/// Stating these numbers here makes the badge's staleness a host decision: a deployment paying
/// per API call widens the poll, a deployment where an unread count must feel instant narrows it.
/// </para>
/// </summary>
public sealed class NotificationBellOptions
{
    /// <summary>Configuration section name used for binding.</summary>
    public static readonly string SectionName = "NotificationBell";

    /// <summary>
    /// How often the single active bell re-reads the authoritative unread count. The periodic read is
    /// the backstop behind the real-time push, not the primary path, so this is the budget for "how
    /// long a missed push may go unnoticed". Zero or a negative value disables periodic polling; the
    /// push refresh and the navigation refresh keep working. While the real-time connection is up, a
    /// tick reads only when <see cref="ConnectedPollInterval"/> says the count is due.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How old the count may grow while the real-time connection is up, because every new notification
    /// then arrives as a push. Checked on each <see cref="PollInterval"/> tick, so a dropped connection
    /// returns to the plain interval by itself. It is also how long a change with no push (a
    /// notification read on another device) may go unnoticed on a page nobody navigates. Zero or a
    /// negative value reads on every tick, connected or not.
    /// </summary>
    public TimeSpan ConnectedPollInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The longest wait between a real-time push and the API read it triggers. Each client waits a
    /// random time between half of this and all of it, so a broadcast does not bring every recipient
    /// back to the API at once, and the read does not overtake the commit of the rows it counts.
    /// Pushes that arrive during the wait share its one read. The toast and the badge increment are
    /// immediate either way. Zero or a negative value reads at once.
    /// </summary>
    public TimeSpan PushRefreshWindow { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How old the count may be for a navigation to accept it. A page change used to force an
    /// unconditional read, so a user clicking through five pages in ten seconds issued five reads for
    /// a number that had not moved; within this window the badge now keeps the count it has.
    /// </summary>
    public TimeSpan NavigationRefreshMaxAge { get; init; } = TimeSpan.FromSeconds(30);
}
