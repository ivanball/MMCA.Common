using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications.Push;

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
[Authorize]
public sealed partial class NotificationHub(
    IOptions<PushNotificationSettings> settings,
    ILogger<NotificationHub> logger,
    IChannelJoinAuthorizer? joinAuthorizer = null) : Hub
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
    public override Task OnConnectedAsync()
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

        return base.OnConnectedAsync();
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
    /// <exception cref="HubException">The channel key does not match the configured pattern.</exception>
    [HubMethodName(JoinChannelMethod)]
    public async Task JoinChannelAsync(string channelKey)
    {
        EnsureValidChannelKey(channelKey);
        await EnsureAuthorizedForChannelAsync(channelKey).ConfigureAwait(false);

        // The cancellation token comes from the connection rather than a method parameter: the hub
        // method signature is the client-visible RPC contract, bound by SignalR's dispatcher, so it
        // carries no CancellationToken argument (see CancellationTokenConventionTests' exemption).
        await Groups.AddToGroupAsync(Context.ConnectionId, channelKey, Context.ConnectionAborted)
            .ConfigureAwait(false);
    }

    /// <summary>Removes the calling connection from a channel (SignalR group).</summary>
    /// <param name="channelKey">The channel key, validated against <see cref="PushNotificationSettings.ChannelKeyPattern"/>.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="HubException">The channel key does not match the configured pattern.</exception>
    [HubMethodName(LeaveChannelMethod)]
    public Task LeaveChannelAsync(string channelKey)
    {
        EnsureValidChannelKey(channelKey);

        // Same as JoinChannelAsync: the token is the connection's, not a parameter on the RPC contract.
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, channelKey, Context.ConnectionAborted);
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

        if (string.IsNullOrEmpty(channelKey) || !regex.IsMatch(channelKey))
        {
            throw new HubException("Invalid channel key.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Channel join to {ChannelKey} refused: no IChannelJoinAuthorizer is registered, so channel joins fail closed")]
    private static partial void LogJoinRefusedNoAuthorizer(ILogger logger, string channelKey);
}
