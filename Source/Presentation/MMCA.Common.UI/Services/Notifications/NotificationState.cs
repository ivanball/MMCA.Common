namespace MMCA.Common.UI.Services.Notifications;

/// <summary>
/// Shared state for notification unread count. Components subscribe to <see cref="OnChange"/>
/// to react when the count changes (e.g., new notification received, notification marked as read).
/// Registered as scoped so each Blazor circuit gets its own instance.
/// <para>
/// It also records WHEN the count was last established (<see cref="LastFetchedUtc"/>), which is the
/// state half of the client's staleness policy: a subscriber can ask <see cref="IsStale"/> instead of
/// re-fetching on every trigger it sees, and a subscriber that knows the data moved calls
/// <see cref="MarkStale"/> to force the next read.
/// </para>
/// </summary>
/// <param name="timeProvider">
/// Clock used to stamp and age <see cref="LastFetchedUtc"/>; defaults to
/// <see cref="TimeProvider.System"/> so an existing host keeps the previous constructor shape.
/// </param>
public sealed class NotificationState(TimeProvider? timeProvider = null)
{
    private readonly Lock _pollerSync = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// The component that currently holds the single active-poller slot, or <see langword="null"/>
    /// when the slot is free. An owner reference (rather than a counter) is what makes register and
    /// unregister symmetric: a counter leaks one increment per teardown that never unregisters, and
    /// once it leaks no bell can ever win the slot again for the life of the circuit.
    /// </summary>
    private object? _pollerOwner;

    /// <summary>The component that receives real-time pushes, with its probe for whether they are arriving.</summary>
    private (object Owner, Func<bool> IsLive)? _pushSource;

    /// <summary>The instant after which a read must have landed before the poll may relax.</summary>
    private DateTimeOffset _readRequiredAfterUtc = DateTimeOffset.MinValue;

    /// <summary>Gets the current unread notification count.</summary>
    public int UnreadCount { get; private set; }

    /// <summary>
    /// When the count was last established from the API, or <see langword="null"/> when it never has
    /// been (or <see cref="MarkStale"/> discarded the stamp). Stamped by every
    /// <see cref="SetUnreadCount"/> call, INCLUDING one that re-confirms the value already held: the
    /// question the stamp answers is "how old is this number", and a confirmed number is fresh even
    /// though nothing changed.
    /// </summary>
    public DateTimeOffset? LastFetchedUtc { get; private set; }

    /// <summary>Raised when <see cref="UnreadCount"/> changes.</summary>
    public event EventHandler? OnChange;

    /// <summary>
    /// Raised when a real-time notification arrives and the badge should refresh from the API.
    /// Subscribers (e.g., <c>NotificationBell</c>) use this to fetch the authoritative count.
    /// </summary>
    public event EventHandler? OnRefreshRequested;

    /// <summary>
    /// Raised when the active-poller slot becomes free. A surviving <c>NotificationBell</c> uses this
    /// to take over polling when the bell that held the slot is torn down (the desktop and mobile
    /// placements are rebuilt independently whenever the authentication state changes).
    /// </summary>
    public event EventHandler? OnPollerSlotFreed;

    /// <summary>Sets the unread count to an absolute value (e.g., after fetching from API).</summary>
    /// <param name="count">The authoritative count just read.</param>
    public void SetUnreadCount(int count)
    {
        // Stamped BEFORE the unchanged-count early return: an API read that came back with the same
        // number is still a read, and treating it as one is what stops a subscriber from re-fetching
        // forever on a quiet inbox (the count almost never changes, so almost every read is this one).
        LastFetchedUtc = _timeProvider.GetUtcNow();

        if (UnreadCount == count)
        {
            return;
        }

        UnreadCount = count;
        OnChange?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Whether the count is older than <paramref name="maxAge"/>, or was never established at all.
    /// A subscriber that fires on an ambient trigger (navigation, a re-render) asks this instead of
    /// re-reading the API every time the trigger happens to fire.
    /// </summary>
    /// <param name="maxAge">How old the count may be before it counts as stale.</param>
    /// <returns><see langword="true"/> when the count should be re-read.</returns>
    public bool IsStale(TimeSpan maxAge) =>
        LastFetchedUtc is not { } lastFetched || _timeProvider.GetUtcNow() - lastFetched > maxAge;

    /// <summary>
    /// Discards the freshness stamp, so the next <see cref="IsStale"/> answers <see langword="true"/>
    /// whatever the clock says. Called by a subscriber that learned the data moved (a real-time push),
    /// where age is no longer evidence of freshness.
    /// </summary>
    public void MarkStale() => LastFetchedUtc = null;

    /// <summary>
    /// Gets a value indicating whether real-time pushes are reaching this client now. The component
    /// that handles them answers, not the connection alone: a connection opened for something else
    /// delivers no notification, and the badge must not rely on it.
    /// </summary>
    internal bool IsPushLive => _pushSource?.IsLive() ?? false;

    /// <summary>Records <paramref name="owner"/> as the component receiving pushes; a later call replaces it.</summary>
    /// <param name="owner">The component that handles pushes.</param>
    /// <param name="isLive">Answers whether its connection is up.</param>
    internal void AttachPushSource(object owner, Func<bool> isLive) => _pushSource = (owner, isLive);

    /// <summary>
    /// Forgets the push source, but only when <paramref name="owner"/> is the current one, so a listener
    /// torn down after its replacement was built does not detach the replacement.
    /// </summary>
    /// <param name="owner">The component that stopped handling pushes.</param>
    internal void DetachPushSource(object owner)
    {
        if (ReferenceEquals(_pushSource?.Owner, owner))
        {
            _pushSource = null;
        }
    }

    /// <summary>
    /// Keeps the periodic poll reading until a read lands later than now plus <paramref name="delay"/>.
    /// Called when the count may be about to change without a push to say so: the connection was down,
    /// or a push arrived before the rows it announces were committed.
    /// </summary>
    /// <param name="delay">How long after now the confirming read must land.</param>
    internal void RequireReadAfter(TimeSpan delay)
    {
        var instant = _timeProvider.GetUtcNow() + delay;
        if (instant > _readRequiredAfterUtc)
        {
            _readRequiredAfterUtc = instant;
        }
    }

    /// <summary>
    /// Whether a periodic tick may keep the count it has: pushes are arriving, the count was read after
    /// the last moment one could have been missed, and it is younger than <paramref name="maxAge"/>.
    /// </summary>
    /// <param name="maxAge">How old the count may be while pushes are arriving.</param>
    /// <returns><see langword="true"/> when the tick needs no read.</returns>
    internal bool IsConfirmedByPush(TimeSpan maxAge) =>
        IsPushLive && LastFetchedUtc > _readRequiredAfterUtc && !IsStale(maxAge);

    /// <summary>Increments the unread count by one (e.g., real-time notification received).</summary>
    public void IncrementUnreadCount()
    {
        UnreadCount++;
        OnChange?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Signals that a real-time notification arrived and the count should be refreshed from the API.</summary>
    public void RequestRefresh() => OnRefreshRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Claims the single active-poller slot for <paramref name="owner"/>. Returns
    /// <see langword="true"/> when the caller now holds the slot (including a caller that already
    /// held it, so the call is idempotent) and should poll; <see langword="false"/> when another
    /// owner holds it, which is how duplicate <c>NotificationBell</c> placements avoid double-polling.
    /// </summary>
    /// <param name="owner">The claiming component instance.</param>
    public bool TryRegisterPoller(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        lock (_pollerSync)
        {
            if (_pollerOwner is not null && !ReferenceEquals(_pollerOwner, owner))
            {
                return false;
            }

            _pollerOwner = owner;
            return true;
        }
    }

    /// <summary>
    /// Releases the active-poller slot, but only when <paramref name="owner"/> is the component that
    /// holds it, so a non-owner disposing cannot evict the live poller. Freeing the slot raises
    /// <see cref="OnPollerSlotFreed"/> so a surviving bell can take polling over.
    /// </summary>
    /// <param name="owner">The component releasing the slot.</param>
    public void UnregisterPoller(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        lock (_pollerSync)
        {
            if (!ReferenceEquals(_pollerOwner, owner))
            {
                return;
            }

            _pollerOwner = null;
        }

        // Raised outside the lock: a subscriber claims the slot from its handler, which would
        // otherwise re-enter the lock on the disposing component's thread.
        OnPollerSlotFreed?.Invoke(this, EventArgs.Empty);
    }
}
