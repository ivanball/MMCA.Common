using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR.Client;

namespace MMCA.Common.UI.Services.Notifications;

// The calls that make the server agree with the channels this client holds.
public sealed partial class NotificationHubService
{
    // One gate per channel: its join, leave and rejoin calls run one at a time. Never held across
    // StartAsync, which runs the rejoin and so takes the gates itself.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _channelGates = new(StringComparer.Ordinal);

    private async Task RejoinChannelsAsync()
    {
        // Runs for a new (or restored) connection, which holds no server group membership: every
        // joined flag from the previous connection is stale.
        _channelRefs.ResetJoined();

        // Distinct keys with at least one outstanding join: a channel held twice is re-joined once.
        string[] channels = _channelRefs.Snapshot();

        foreach (string channelKey in channels)
        {
            // Whoever still holds it, whatever the joined flag says: a join answered on the previous
            // connection may have set the flag after the reset above.
            await JoinOnServerAsync(channelKey, () => _channelRefs.RefCountFor(channelKey) > 0).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends one join under the channel's gate, when it is still wanted once the gate is taken.
    /// </summary>
    /// <param name="channelKey">The channel key.</param>
    /// <param name="isWanted">Whether the server has to be told to join; asked under the gate.</param>
    private async Task JoinOnServerAsync(string channelKey, Func<bool> isWanted)
    {
        SemaphoreSlim gate = ChannelGate(channelKey);
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_hubConnection is { State: HubConnectionState.Connected } connection && isWanted())
            {
                await connection.InvokeAsync(JoinChannelMethodName, channelKey, CancellationToken.None).ConfigureAwait(false);
                _channelRefs.MarkJoined(channelKey);
                LogChannelJoined(channelKey);
            }
        }
#pragma warning disable CA1031 // A failed channel join is logged; the next join of the key or the next reconnect retries it
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogChannelJoinFailed(ex, channelKey);
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim ChannelGate(string channelKey) =>
        _channelGates.GetOrAdd(channelKey, static _ => new SemaphoreSlim(1, 1));
}
