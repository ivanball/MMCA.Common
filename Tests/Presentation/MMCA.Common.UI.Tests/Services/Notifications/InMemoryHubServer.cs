using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.UI.Tests.Services.Notifications;

/// <summary>
/// A minimal in-memory SignalR "server" for <see cref="NotificationHubServiceTests"/>: it plays the JSON
/// hub handshake over a pair of pipes so a real <see cref="HubConnection"/> reaches
/// <see cref="HubConnectionState.Connected"/> with no network, and lets the test drop every live
/// connection, with or without an error, to drive the client's close path. It can also refuse new
/// connections (a network that is still down, or a server refusing authentication), counts connection attempts, and answers hub
/// invocations with an empty completion while recording each <c>JoinChannel</c> it receives. Like the real
/// hub it keeps the channel membership of each connection, handles a connection's invocations in the
/// order they arrive, and forgets the membership with the connection.
/// </summary>
internal sealed class InMemoryHubServer : IConnectionFactory
{
    private const byte RecordSeparator = 0x1e;
    private readonly Lock _sync = new();
    private readonly List<IDuplexPipe> _live = [];
    private readonly List<string> _joinedChannels = [];
    private readonly Dictionary<IDuplexPipe, HashSet<string>> _members = [];
    private int _connectAttempts;
    private volatile bool _refuseConnections;
    private volatile bool _refuseAuthentication;
    private volatile bool _failJoins;

    /// <summary>Gets or sets a value indicating whether new connections fail as if the network were down.</summary>
    public bool RefuseConnections
    {
        get => _refuseConnections;
        set => _refuseConnections = value;
    }

    /// <summary>Gets or sets a value indicating whether new connections fail as a negotiate answered 401 would.</summary>
    public bool RefuseAuthentication
    {
        get => _refuseAuthentication;
        set => _refuseAuthentication = value;
    }

    /// <summary>Gets or sets a value indicating whether a <c>JoinChannel</c> invocation is answered with an error.</summary>
    public bool FailJoins
    {
        get => _failJoins;
        set => _failJoins = value;
    }

    /// <summary>Gets or sets a task the answer to a <c>JoinChannel</c> invocation waits for; none when null.</summary>
    public Task? JoinGate { get; set; }

    /// <summary>Gets the number of connection attempts, refused ones included.</summary>
    public int ConnectAttempts => Volatile.Read(ref _connectAttempts);

    /// <summary>Gets how many <c>JoinChannel</c> invocations named <paramref name="channelKey"/>.</summary>
    /// <param name="channelKey">The channel key.</param>
    /// <returns>The join count.</returns>
    public int JoinCount(string channelKey)
    {
        lock (_sync)
        {
            return _joinedChannels.Count(c => string.Equals(c, channelKey, StringComparison.Ordinal));
        }
    }

    /// <summary>Gets whether a live connection is a member of <paramref name="channelKey"/>, so its events reach the client.</summary>
    /// <param name="channelKey">The channel key.</param>
    /// <returns><see langword="true"/> when the last join of the channel was not followed by a leave.</returns>
    public bool IsMember(string channelKey)
    {
        lock (_sync)
        {
            return _live.Exists(connection => _members.TryGetValue(connection, out var channels) && channels.Contains(channelKey));
        }
    }

    /// <summary>Builds a client connection bound to this server (no automatic reconnect).</summary>
    /// <returns>The client connection.</returns>
    public HubConnection CreateConnection() => CreateConnection(null);

    /// <summary>Builds a client connection bound to this server, with automatic reconnect when a policy is given.</summary>
    /// <param name="retryPolicy">The automatic reconnect policy; none when null.</param>
    /// <returns>The client connection.</returns>
    public HubConnection CreateConnection(IRetryPolicy? retryPolicy)
    {
        var builder = new HubConnectionBuilder();
        if (retryPolicy is not null)
        {
            builder.WithAutomaticReconnect(retryPolicy);
        }

        builder.Services.AddSingleton<IConnectionFactory>(this);
        builder.Services.AddSingleton<EndPoint>(new UriEndPoint(new Uri("http://in-memory/hubs/notifications")));
        return builder.Build();
    }

    /// <summary>Completes the server side of every live connection; a non-null error faults the client read.</summary>
    public void DropAll(Exception? error)
    {
        IDuplexPipe[] live;
        lock (_sync)
        {
            live = [.. _live];
            _live.Clear();
            _members.Clear();
        }

        foreach (var application in live)
        {
            application.Output.Complete(error);
        }
    }

    /// <summary>
    /// Pushes a <c>ReceiveNotification(title, body, metadata)</c> invocation to every live connection,
    /// exactly as <c>SignalRPushNotificationSender</c> sends it.
    /// </summary>
    /// <param name="title">The notification title.</param>
    /// <param name="body">The notification body.</param>
    /// <param name="metadata">The live metadata (null sends a JSON null, as an unscoped send does).</param>
    /// <returns>A task that completes once the record has been written to every live connection.</returns>
    public Task SendNotificationAsync(string title, string body, Dictionary<string, string>? metadata) =>
        SendToAllAsync("ReceiveNotification", [title, body, metadata]);

    /// <summary>
    /// Pushes a <c>ReceiveChannelEvent(channelKey, eventName, payloadJson)</c> invocation to every live
    /// connection, the shape the hub's channel broadcast sends.
    /// </summary>
    /// <param name="channelKey">The channel the event belongs to.</param>
    /// <param name="eventName">The event name.</param>
    /// <param name="payloadJson">The serialized payload.</param>
    /// <returns>A task that completes once the record has been written to every live connection.</returns>
    public Task SendChannelEventAsync(string channelKey, string eventName, string payloadJson) =>
        SendToAllAsync("ReceiveChannelEvent", [channelKey, eventName, payloadJson]);

    /// <summary>
    /// Pushes the same <c>ReceiveChannelEvent</c> invocation as the real hub does: only to a client whose
    /// connection is a member of the channel.
    /// </summary>
    /// <param name="channelKey">The channel the event belongs to.</param>
    /// <param name="eventName">The event name.</param>
    /// <param name="payloadJson">The serialized payload.</param>
    /// <returns>A task that completes once the record, if any, has been written.</returns>
    public Task PublishToMembersAsync(string channelKey, string eventName, string payloadJson) =>
        IsMember(channelKey) ? SendChannelEventAsync(channelKey, eventName, payloadJson) : Task.CompletedTask;

    public ValueTask<ConnectionContext> ConnectAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _connectAttempts);
        if (RefuseAuthentication)
        {
            return ValueTask.FromException<ConnectionContext>(
                new HttpRequestException("Response status code does not indicate success: 401 (Unauthorized).", null, HttpStatusCode.Unauthorized));
        }

        if (RefuseConnections)
        {
            return ValueTask.FromException<ConnectionContext>(new IOException("The in-memory network is down."));
        }

        var toClient = new Pipe();
        var toServer = new Pipe();
        var transport = new PipePair(toClient.Reader, toServer.Writer);
        var application = new PipePair(toServer.Reader, toClient.Writer);
        _ = RunServerAsync(application);
        return ValueTask.FromResult<ConnectionContext>(
            new DefaultConnectionContext(Guid.NewGuid().ToString("N"), transport, application));
    }

    private async Task SendToAllAsync(string target, object?[] arguments)
    {
        IDuplexPipe[] live;
        lock (_sync)
        {
            live = [.. _live];
        }

        var invocation = JsonSerializer.Serialize(new
        {
            type = 1,
            target,
            arguments,
        }) + "\u001e";
        var bytes = Encoding.UTF8.GetBytes(invocation);
        foreach (var application in live)
        {
            await application.Output.WriteAsync(bytes).ConfigureAwait(false);
        }
    }

    private async Task RunServerAsync(IDuplexPipe application)
    {
        // Handshake request: one JSON record terminated by the record separator.
        while (true)
        {
            var result = await application.Input.ReadAsync().ConfigureAwait(false);
            var buffer = result.Buffer;
            var separator = buffer.PositionOf(RecordSeparator);
            if (separator is not null)
            {
                application.Input.AdvanceTo(buffer.GetPosition(1, separator.Value));
                break;
            }

            application.Input.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted)
            {
                return;
            }
        }

        lock (_sync)
        {
            _live.Add(application);
        }

        await application.Output.WriteAsync(Encoding.UTF8.GetBytes("{}\u001e")).ConfigureAwait(false);

        // Read whatever the client sends next (pings, invocations) until it goes away, answering each
        // invocation with an empty completion so the client's InvokeAsync returns.
        while (true)
        {
            ReadResult result;
            try
            {
                result = await application.Input.ReadAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                return;
            }

            var buffer = result.Buffer;
            while (buffer.PositionOf(RecordSeparator) is { } separator)
            {
                var record = buffer.Slice(0, separator).ToArray();
                buffer = buffer.Slice(buffer.GetPosition(1, separator));
                if (!await AnswerAsync(application, record).ConfigureAwait(false))
                {
                    return;
                }
            }

            application.Input.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted || result.IsCanceled)
            {
                return;
            }
        }
    }

    private async Task<bool> AnswerAsync(IDuplexPipe application, byte[] record)
    {
        using var message = JsonDocument.Parse(record);
        var root = message.RootElement;
        if (!root.TryGetProperty("type", out var type) || type.GetInt32() != 1
            || !root.TryGetProperty("invocationId", out var invocationId))
        {
            return true;
        }

        var method = root.TryGetProperty("target", out var target) ? target.GetString() : null;
        var isJoin = string.Equals(method, "JoinChannel", StringComparison.Ordinal);
        if (root.TryGetProperty("arguments", out var arguments) && arguments.GetArrayLength() > 0)
        {
            Record(application, method, arguments[0]);
        }

        if (isJoin && JoinGate is { } gate)
        {
            await gate.ConfigureAwait(false);
        }

        try
        {
            var error = isJoin && FailJoins ? ",\"error\":\"join refused\"" : string.Empty;
            var completion = "{\"type\":3,\"invocationId\":\"" + invocationId.GetString() + "\"" + error + "}\u001e";
            await application.Output.WriteAsync(Encoding.UTF8.GetBytes(completion)).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException)
        {
            // DropAll completed the output underneath this write: the connection is gone.
            return false;
        }
    }

    private void Record(IDuplexPipe application, string? method, JsonElement argument)
    {
        lock (_sync)
        {
            if (string.Equals(method, "JoinChannel", StringComparison.Ordinal))
            {
                var channelKey = argument.GetString() ?? string.Empty;
                _joinedChannels.Add(channelKey);
                if (!FailJoins)
                {
                    if (!_members.TryGetValue(application, out var channels))
                    {
                        _members[application] = channels = new HashSet<string>(StringComparer.Ordinal);
                    }

                    channels.Add(channelKey);
                }
            }
            else if (string.Equals(method, "LeaveChannel", StringComparison.Ordinal) && _members.TryGetValue(application, out var channels))
            {
                channels.Remove(argument.GetString() ?? string.Empty);
            }
        }
    }

    private sealed class PipePair(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input { get; } = input;

        public PipeWriter Output { get; } = output;
    }
}
