using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Infrastructure.Persistence.Tenancy;

namespace MMCA.Common.Infrastructure.Notifications;

/// <summary>
/// SignalR hub for push notifications and live channel events. The hub itself stays thin: it maps
/// authenticated user connections and manages channel (group) membership. Notification delivery is
/// handled by <see cref="Notifications.Push.SignalRPushNotificationSender"/> and channel event delivery by
/// <see cref="Notifications.Live.SignalRLiveChannelPublisher"/>, both using <see cref="IHubContext{THub}"/>.
/// </summary>
/// <param name="settings">Push settings, including the channel-key shape pattern.</param>
/// <param name="logger">Logs a channel join refused because no entitlement check is registered.</param>
/// <param name="joinAuthorizer">
/// The entitlement check consulted before a connection joins a channel. A host that uses channels
/// must register one: with none registered every join is refused (fail closed), because the shape
/// pattern alone would let any authenticated caller subscribe to any well-formed key. A host that
/// uses no channels needs none; user-targeted notifications do not go through channels.
/// </param>
/// <param name="timeProvider">The clock the per-connection join budget refills by; the system clock when omitted.</param>
/// <param name="tenancy">
/// The host's tenancy settings. With <c>Tenancy:Enabled</c> a connection whose principal carries the
/// tenant claim joins that tenant's group on connect, which is what a tenant's broadcast targets.
/// </param>
/// <remarks>
/// <para>
/// Under multi-tenancy the connection's user identifier is qualified by its tenant
/// (<see cref="Context.ClaimBasedUserIdProvider"/>), so the per-user connection cap counts per tenant
/// and user. Channel groups are NOT qualified: a channel key is the app's, and two tenants that use
/// the same key share the group, so a multi-tenant app puts the tenant in its channel keys and
/// checks it in its <see cref="IChannelJoinAuthorizer"/>.
/// </para>
/// <para>
/// Channel joins are bounded per connection on two axes (<see cref="PushNotificationSettings.MaxChannelsPerConnection"/>
/// and <see cref="PushNotificationSettings.ChannelJoinsPerMinute"/> with <see cref="PushNotificationSettings.ChannelJoinBurst"/>).
/// The join budget is spent before any other check, so a refused join costs the same as an
/// accepted one and a loop of refused joins cannot drive the entitlement check without bound.
/// Both live in the connection's <see cref="HubCallerContext.Items"/> bag and end with it.
/// </para>
/// </remarks>
[Authorize]
public sealed partial class NotificationHub(
    IOptions<PushNotificationSettings> settings,
    ILogger<NotificationHub> logger,
    IChannelJoinAuthorizer? joinAuthorizer = null,
    TimeProvider? timeProvider = null,
    IOptions<TenancySettings>? tenancy = null) : Hub
{
    /// <summary>The SignalR method name clients listen on to receive notifications.</summary>
    public const string ReceiveNotificationMethod = "ReceiveNotification";

    /// <summary>The SignalR method name clients listen on to receive ephemeral channel events.</summary>
    public const string ReceiveChannelEventMethod = "ReceiveChannelEvent";

    /// <summary>The hub method name clients invoke to join a channel.</summary>
    public const string JoinChannelMethod = "JoinChannel";

    /// <summary>The hub method name clients invoke to leave a channel.</summary>
    public const string LeaveChannelMethod = "LeaveChannel";

    /// <summary>The per-connection marker that this connection holds a counted slot.</summary>
    private const string SlotItemKey = "mmca.hub.slot";

    /// <summary>The per-connection channel memberships and join budget.</summary>
    private const string ChannelsItemKey = "mmca.hub.channels";

    private static readonly TimeSpan ChannelKeyMatchTimeout = TimeSpan.FromSeconds(1);

    // One pattern per host in practice; cached so join/leave do not recompile the regex per call.
    private static readonly ConcurrentDictionary<string, Regex> ChannelKeyRegexCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Live connection count per user identifier on THIS replica (SEC-ADC-25). Per replica, like the
    /// in-memory rate limiters: it bounds what one token can do to one process, which is the
    /// resource actually being exhausted. A connection that took a slot is marked in its
    /// <see cref="HubCallerContext.Items"/> bag, and only a marked connection gives one back on
    /// disconnect: SignalR also runs <see cref="OnDisconnectedAsync"/> for a connection whose
    /// <see cref="OnConnectedAsync"/> threw, and releasing a slot for that refused connection would
    /// erode the cap one refusal at a time.
    /// </summary>
    private static readonly ConcurrentDictionary<string, int> ConnectionsPerUser = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public override async Task OnConnectedAsync()
    {
        var cap = settings.Value.MaxConnectionsPerUser;
        var userId = Context.UserIdentifier;

        if (cap > 0 && !string.IsNullOrEmpty(userId))
        {
            var count = ConnectionsPerUser.AddOrUpdate(userId, 1, static (_, current) => current + 1);
            if (count > cap)
            {
                // Give the slot straight back: the connection is refused, so it must not keep
                // counting against the user and lock them out once the aborted ones drain.
                Decrement(userId);
                throw new HubException("Too many concurrent connections for this account.");
            }

            Context.Items[SlotItemKey] = true;
        }

        // The group a tenant's broadcast targets. A throw here is safe for the slot taken above:
        // SignalR still runs OnDisconnectedAsync, which gives it back.
        if (TenantDeliveryAddress.TenantOf(Context.User, tenancy?.Value) is { } tenantId)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, TenantDeliveryAddress.Group(tenantId), Context.ConnectionAborted)
                .ConfigureAwait(false);
        }

        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = Context.UserIdentifier;
        if (!string.IsNullOrEmpty(userId) && Context.Items.Remove(SlotItemKey))
        {
            Decrement(userId);
        }

        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Releases one connection slot, removing the entry entirely at zero so the dictionary tracks
    /// only users who are actually connected rather than everyone who ever was.
    /// </summary>
    private static void Decrement(string userId)
    {
        while (ConnectionsPerUser.TryGetValue(userId, out var current))
        {
            if (current <= 1)
            {
                if (ConnectionsPerUser.TryRemove(new KeyValuePair<string, int>(userId, current)))
                {
                    return;
                }

                continue;
            }

            if (ConnectionsPerUser.TryUpdate(userId, current - 1, current))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Adds the calling connection to a channel (SignalR group) so it receives events published via
    /// <see cref="Application.Interfaces.Infrastructure.Notifications.ILiveChannelPublisher"/> for that channel key.
    /// </summary>
    /// <param name="channelKey">The channel key, validated against <see cref="PushNotificationSettings.ChannelKeyPattern"/>.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="HubException">
    /// The join budget is spent, the key does not match the configured pattern, the connection is at its
    /// channel cap, or the caller is not entitled to the channel (or no <see cref="IChannelJoinAuthorizer"/>
    /// is registered).
    /// </exception>
    [HubMethodName(JoinChannelMethod)]
    public async Task JoinChannelAsync(string channelKey)
    {
        ConnectionChannels channels = ChannelsOfConnection();
        PushNotificationSettings current = settings.Value;

        // Spent first, so a refused join (bad shape, over the cap, not entitled) costs the same.
        if (!channels.TrySpendJoin(current, (timeProvider ?? TimeProvider.System).GetUtcNow()))
        {
            throw new HubException("Too many channel joins; try again shortly.");
        }

        EnsureValidChannelKey(channelKey);

        // Reserved before the entitlement check so concurrent joins on one connection cannot both
        // take the last slot; released again if the join does not complete.
        if (!channels.TryReserve(channelKey, current.MaxChannelsPerConnection, out var reserved))
        {
            throw new HubException("Too many channels joined on this connection.");
        }

        try
        {
            await EnsureAuthorizedForChannelAsync(channelKey).ConfigureAwait(false);

            // The cancellation token comes from the connection rather than a method parameter: the hub
            // method signature is the client-visible RPC contract, bound by SignalR's dispatcher, so it
            // carries no CancellationToken argument (see CancellationTokenConventionTests' exemption).
            await Groups.AddToGroupAsync(Context.ConnectionId, channelKey, Context.ConnectionAborted)
                .ConfigureAwait(false);
        }
        catch when (reserved)
        {
            channels.Release(channelKey);
            throw;
        }
    }

    /// <summary>Removes the calling connection from a channel (SignalR group).</summary>
    /// <param name="channelKey">The channel key, validated against <see cref="PushNotificationSettings.ChannelKeyPattern"/>.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="HubException">The channel key does not match the configured pattern.</exception>
    [HubMethodName(LeaveChannelMethod)]
    public async Task LeaveChannelAsync(string channelKey)
    {
        EnsureValidChannelKey(channelKey);

        // Same as JoinChannelAsync: the token is the connection's, not a parameter on the RPC contract.
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, channelKey, Context.ConnectionAborted)
            .ConfigureAwait(false);
        ChannelsOfConnection().Release(channelKey);
    }

    /// <summary>The calling connection's channel state, created on its first join or leave.</summary>
    private ConnectionChannels ChannelsOfConnection()
    {
        if (Context.Items.TryGetValue(ChannelsItemKey, out var existing) && existing is ConnectionChannels channels)
        {
            return channels;
        }

        channels = new ConnectionChannels();
        Context.Items[ChannelsItemKey] = channels;
        return channels;
    }

    // SECURITY: shape is not entitlement. Without an authorizer the join is refused (fail closed);
    // with one, a caller who is not entitled to the channel is refused before the group membership
    // is created, so it never receives a single published payload.
    private async Task EnsureAuthorizedForChannelAsync(string channelKey)
    {
        if (joinAuthorizer is null)
        {
            LogJoinRefusedNoAuthorizer(logger, channelKey);
            throw new HubException("Not authorized for this channel.");
        }

        var allowed = await joinAuthorizer
            .CanJoinAsync(Context.User, channelKey, Context.ConnectionAborted)
            .ConfigureAwait(false);

        if (!allowed)
        {
            throw new HubException("Not authorized for this channel.");
        }
    }

    private void EnsureValidChannelKey(string channelKey)
    {
        Regex regex = ChannelKeyRegexCache.GetOrAdd(
            settings.Value.ChannelKeyPattern,
            static pattern => new Regex(pattern, RegexOptions.None, ChannelKeyMatchTimeout));

        // The tenant group prefix is reserved whatever pattern the host configured: a client must
        // never be able to place itself in another tenant's broadcast group.
        if (string.IsNullOrEmpty(channelKey)
            || channelKey.StartsWith(TenantDeliveryAddress.TenantGroupPrefix, StringComparison.Ordinal)
            || !regex.IsMatch(channelKey))
        {
            throw new HubException("Invalid channel key.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Channel join to {ChannelKey} refused: no IChannelJoinAuthorizer is registered, so channel joins fail closed")]
    private static partial void LogJoinRefusedNoAuthorizer(ILogger logger, string channelKey);

    /// <summary>
    /// One connection's channel memberships and join budget. Locked, because a host may allow a
    /// client parallel hub invocations.
    /// </summary>
    private sealed class ConnectionChannels
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _joined = [with(StringComparer.Ordinal)];
        private double _tokens = -1;
        private DateTimeOffset _refilledAt;

        /// <summary>Spends one join attempt from the token bucket; always succeeds when the limit is off.</summary>
        public bool TrySpendJoin(PushNotificationSettings settings, DateTimeOffset now)
        {
            if (settings.ChannelJoinsPerMinute <= 0)
            {
                return true;
            }

            lock (_gate)
            {
                double burst = settings.ChannelJoinBurst;
                if (_tokens < 0)
                {
                    _tokens = burst;
                }
                else
                {
                    var elapsedMinutes = Math.Max(0, (now - _refilledAt).TotalMinutes);
                    _tokens = Math.Min(burst, _tokens + elapsedMinutes * settings.ChannelJoinsPerMinute);
                }

                _refilledAt = now;
                if (_tokens < 1)
                {
                    return false;
                }

                _tokens--;
                return true;
            }
        }

        /// <summary>
        /// Takes a membership slot for <paramref name="channelKey"/>. A channel already held needs no
        /// new slot (<paramref name="reserved"/> is then false, so a failed re-join keeps it).
        /// </summary>
        public bool TryReserve(string channelKey, int cap, out bool reserved)
        {
            lock (_gate)
            {
                reserved = false;
                if (_joined.Contains(channelKey))
                {
                    return true;
                }

                if (cap > 0 && _joined.Count >= cap)
                {
                    return false;
                }

                reserved = _joined.Add(channelKey);
                return true;
            }
        }

        /// <summary>Gives a membership slot back.</summary>
        public void Release(string channelKey)
        {
            lock (_gate)
            {
                _joined.Remove(channelKey);
            }
        }
    }
}
