using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Services.Notifications;

/// <summary>
/// Manages the client-side SignalR connection to the notification hub.
/// Establishes a connection after authentication and invokes a callback when
/// notifications are received for display via MudBlazor snackbar.
/// If the initial connection fails, retries with exponential backoff up to
/// <see cref="MaxRetries"/> times so that transient startup-order issues
/// (token not yet available, API still starting) are handled gracefully.
/// <para>
/// The same connection also carries ephemeral live channel events: components join a channel via
/// <see cref="JoinChannelAsync"/> and subscribe handlers via <see cref="OnChannelEvent"/> (multicast,
/// so an invisible listener and a page can observe the same channel concurrently). Channel membership
/// is reference-counted per key: the server is told to join on the first join and to leave only on the
/// last matching leave, so one subscriber leaving never cuts the channel off for the others still
/// holding it. Held channels are re-joined automatically after an automatic reconnect, because
/// SignalR group membership does not survive a new connection. Joins, leaves and rejoins of one channel
/// reach the server one at a time, each deciding from the count of that moment, so pages that open and
/// close while a call is unanswered still leave the server agreeing with them.
/// </para>
/// <para>
/// A dropped connection reconnects for as long as the service is alive: the automatic reconnect
/// schedule (<see cref="UnboundedReconnectPolicy"/>) never gives up and waits at most 30 seconds
/// between attempts. If the connection still closes with an error (the server refused the reconnect),
/// the service keeps running a fresh <see cref="StartAsync"/> (rebuild, backoff retries, channel
/// re-join) with the same 30-second cap until one connects, so live notifications do not stay dead
/// for the rest of the session. A close without an error is a deliberate stop or dispose and is never
/// restarted; <see cref="StopAsync"/> and <see cref="DisposeAsync"/> also end every start and restart
/// loop in flight, and once they return none of them builds or starts a connection. A server that
/// refuses authentication (401 or 403) ends both the automatic reconnect and the restart loop, since
/// an expired session cannot recover by retrying; the next <see cref="StartAsync"/> tries again.
/// </para>
/// </summary>
public sealed partial class NotificationHubService : IAsyncDisposable
{
    private const int MaxRetries = 3;
    private const string ReceiveNotificationMethodName = "ReceiveNotification";
    private const string ReceiveChannelEventMethodName = "ReceiveChannelEvent";
    private const string JoinChannelMethodName = "JoinChannel";
    private const string LeaveChannelMethodName = "LeaveChannel";
    private readonly ITokenStorageService _tokenStorageService;
    private readonly string _hubUrl;
    private readonly string? _sameOriginProxyEndpoint;
    private readonly ILogger<NotificationHubService> _logger;
    private readonly Lock _channelSync = new();
    private readonly Lock _lifetimeSync = new();

    // Serializes StartAsync. A SemaphoreSlim rather than _channelSync because the guarded body
    // awaits, and a System.Threading.Lock cannot be held across an await.
    private readonly SemaphoreSlim _startSync = new(1, 1);

    private readonly ChannelReferenceCounter _channelRefs = new();

    // One gate per channel: its join, leave and rejoin calls run one at a time. Never held across
    // StartAsync, which runs the rejoin and so takes the gates itself.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _channelGates = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<ChannelSubscription>> _channelSubscriptions = [];
    private readonly List<ConnectionRestoredSubscription> _connectionRestoredSubscriptions = [];
    private HubConnection? _hubConnection;
    private bool _disposed;

    // Canceled and replaced by StopAsync (and so by DisposeAsync). Every start and restart loop runs
    // under the token of the lifetime it began in and checks it, under _startSync, before building or
    // starting a connection, so nothing begun before a stop connects after it; the cancellation also
    // cuts short the backoffs and an in-flight connect, which keeps StopAsync's wait for _startSync short.
    private CancellationTokenSource _lifetime = new();

    // The connection a restored signal was last raised for: a restart loop that finds a connection
    // already signalled stays quiet, so overlapping loops report one restored connection once.
    private HubConnection? _restoredConnection;

    /// <summary>
    /// Callback invoked when a push notification is received.
    /// Parameters: (title, body).
    /// </summary>
    public Func<string, string, Task>? NotificationCallback { get; set; }

    /// <summary>
    /// Optional gate consulted with a received notification's live metadata (null for an unscoped
    /// send) before <see cref="NotificationCallback"/> runs; <see langword="false"/> drops the
    /// notification for this client. The listener uses it to leave another scope's notifications
    /// out of the toast and the badge.
    /// </summary>
    public Func<IReadOnlyDictionary<string, string>?, Task<bool>>? NotificationFilter { get; set; }

    public NotificationHubService(
        ITokenStorageService tokenStorageService,
        IOptions<ApiSettings> apiSettings,
        ILogger<NotificationHubService> logger)
    {
        _tokenStorageService = tokenStorageService;
        _logger = logger;
        ArgumentNullException.ThrowIfNull(apiSettings);

        // Same-origin proxy (WebAssembly client of an opted-in host): the hub is reached through the UI
        // host's /api path, whose proxy attaches the bearer from the HttpOnly session cookie on the
        // WebSocket upgrade (the only request, since negotiation is skipped), so the connection carries
        // no client-held token.
        _sameOriginProxyEndpoint = apiSettings.Value.SameOriginApiEndpoint;
        string endpoint = _sameOriginProxyEndpoint ?? apiSettings.Value.ApiEndpoint ?? throw new ArgumentNullException(nameof(apiSettings));
        // The default PushNotificationSettings.HubPath; see that setting's doc for what moving it takes.
        _hubUrl = endpoint.TrimEnd('/') + "/hubs/notifications";
    }

    /// <summary>
    /// Gets a value indicating whether the connection goes through the same-origin API proxy
    /// (<see cref="ApiSettings.SameOriginApiEndpoint"/>), in which case it sends no access token.
    /// </summary>
    internal bool UsesSameOriginProxy => _sameOriginProxyEndpoint is not null;

    /// <summary>Gets a value indicating whether the hub connection is active.</summary>
    public bool IsConnected => _hubConnection?.State == HubConnectionState.Connected;

    /// <summary>
    /// Backoff before the first connection retry, doubling on each subsequent attempt. Settable so a
    /// test can exercise the terminal-failure path without waiting out the real multi-second backoff.
    /// </summary>
    internal TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest backoff between two restart attempts after the connection closed with an error.
    /// Settable so a test can run the unbounded restart loop without waiting out the real cap.
    /// </summary>
    internal TimeSpan MaxRetryDelay { get; set; } = UnboundedReconnectPolicy.MaxDelay;

#pragma warning disable CA5394 // Random only spaces reconnect attempts apart (jitter); it feeds no security, token, key or cryptographic decision.
    /// <summary>
    /// The uniform [0, 1) samples the reconnect, start-retry and restart delays are jittered with
    /// (<see cref="UnboundedReconnectPolicy.Jitter"/>), so clients dropped by one event do not retry in
    /// lockstep. Settable so a test can pin the schedule.
    /// </summary>
    internal Func<double> JitterSample { get; set; } = Random.Shared.NextDouble;
#pragma warning restore CA5394

    /// <summary>
    /// Test-only hook that replaces the <see cref="HubConnectionBuilder"/> call, so a test can hand the
    /// service a connection over an in-memory transport. Null in production.
    /// </summary>
    internal Func<HubConnection>? ConnectionFactory { get; set; }

    /// <summary>
    /// Starts the SignalR connection if not already connected. Called after user login.
    /// Retries with exponential backoff if the initial attempt fails.
    /// <para>
    /// Serialized: without it, two concurrent callers (two components calling
    /// <see cref="JoinChannelAsync"/> at once on Blazor Server, which has no single
    /// synchronization context) could both see a null connection, both build one, and leak the
    /// loser socket with duplicate server registrations. A second caller now waits for the first
    /// attempt to finish; if that attempt fails terminally the connection is discarded, so the
    /// second caller runs its own attempt exactly as a sequential caller would.
    /// </para>
    /// </summary>
    public async Task StartAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StartForLifetimeAsync(CurrentLifetime()).ConfigureAwait(false);
    }

    /// <summary>
    /// The serialized start, bound to the lifetime it was requested in.
    /// </summary>
    /// <param name="lifetime">The lifetime token; once canceled, nothing is built or started.</param>
    /// <returns>
    /// <see langword="false"/> when the server refused authentication, so a restart loop stops;
    /// otherwise <see langword="true"/>.
    /// </returns>
    private async Task<bool> StartForLifetimeAsync(CancellationToken lifetime)
    {
        if (IsLifetimeOver(lifetime))
        {
            return true;
        }

        try
        {
            await _startSync.WaitAsync(lifetime).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Disposed while this caller was waiting: there is nothing left to start.
            return true;
        }
        catch (OperationCanceledException)
        {
            // Stopped while this caller was waiting: the lifetime it asked to start in is over.
            return true;
        }

        try
        {
            // Checked again under the gate: a stop that ran while this caller waited ended its lifetime.
            return IsLifetimeOver(lifetime) || await StartCoreAsync(lifetime).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _startSync.Release();
            }
            catch (ObjectDisposedException)
            {
                // The service was disposed while this start was running. Nothing to release.
            }
        }
    }

    private HubConnection BuildConnection(CancellationToken lifetime)
    {
        HubConnection connection = ConnectionFactory?.Invoke() ?? new HubConnectionBuilder()
            .WithUrl(_hubUrl, ConfigureConnection)
            .WithAutomaticReconnect(new UnboundedReconnectPolicy(() => JitterSample()))
            .Build();

        connection.On<string, string, Dictionary<string, string>?>(ReceiveNotificationMethodName, async (title, body, metadata) =>
        {
            if (NotificationFilter is not null && !await NotificationFilter.Invoke(metadata).ConfigureAwait(false))
            {
                return;
            }

            if (NotificationCallback is not null)
            {
                await NotificationCallback.Invoke(title, body).ConfigureAwait(false);
            }
        });

        connection.On<string, string, string>(ReceiveChannelEventMethodName, DispatchChannelEventAsync);

        // Group membership lives on the server connection; a new connection after an automatic
        // reconnect starts with no groups, so every tracked channel must be re-joined.
        connection.Reconnected += _ => RejoinAndRaiseAsync(connection, lifetime);

        // Raised with an error when a reconnect is refused or the schedule stopped on a refused
        // authentication; a null error is a deliberate StopAsync or dispose and must not restart. The
        // restart is bound to this connection's lifetime, so a close handled after a stop does nothing.
        connection.Closed += error => error is null ? Task.CompletedTask : RestartAfterCloseAsync(lifetime);

        return connection;
    }

    private async Task<bool> StartCoreAsync(CancellationToken lifetime)
    {
        // A connected, connecting or reconnecting connection is left alone. A Disconnected one is dead:
        // its automatic reconnect schedule gave up, so it is discarded and rebuilt rather than
        // satisfying the guard forever.
        if (_hubConnection is { State: not HubConnectionState.Disconnected })
        {
            return true;
        }

        if (_hubConnection is not null)
        {
            await DiscardUnstartedConnectionAsync().ConfigureAwait(false);
        }

        _hubConnection = BuildConnection(lifetime);

        var delay = InitialRetryDelay;
        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            if (IsLifetimeOver(lifetime))
            {
                await DiscardUnstartedConnectionAsync().ConfigureAwait(false);
                return true;
            }

            try
            {
                await _hubConnection.StartAsync(lifetime).ConfigureAwait(false);
                LogConnected(_hubUrl);

                // Apply any channel joins requested before the connection came up.
                await RejoinChannelsAsync().ConfigureAwait(false);
                return true;
            }
#pragma warning disable CA1031 // A failed connect is retried by the reconnect loop; a stop during connect is not a failure
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (IsLifetimeOver(lifetime))
                {
                    // Stopped or disposed while connecting (the stop cancels the connect): not a failure.
                    await DiscardUnstartedConnectionAsync().ConfigureAwait(false);
                    return true;
                }

                if (UnboundedReconnectPolicy.IsAuthenticationRefused(ex))
                {
                    // The session expired or lost access: retrying with the same credentials cannot
                    // succeed, so this start and any restart loop end until StartAsync is called again.
                    LogAuthenticationRefused(ex, _hubUrl);
                    await DiscardUnstartedConnectionAsync().ConfigureAwait(false);
                    return false;
                }

                if (attempt == MaxRetries)
                {
                    LogConnectionFailed(ex, _hubUrl);

                    // A connection that never started must not satisfy the null guard above, or every
                    // later StartAsync (including one reached through JoinChannelAsync) no-ops
                    // forever; automatic reconnect only covers drops after a successful start.
                    await DiscardUnstartedConnectionAsync().ConfigureAwait(false);
                    return true;
                }

                var jittered = UnboundedReconnectPolicy.Jitter(delay, JitterSample());
                LogRetrying(attempt + 1, MaxRetries, jittered, _hubUrl);
                await DelayUnlessStoppedAsync(jittered, lifetime).ConfigureAwait(false);
                delay *= 2;
            }
        }

        // Unreachable: the last attempt either connects or fails terminally above.
        return true;
    }

    /// <summary>
    /// Joins a live channel so <see cref="OnChannelEvent"/> handlers receive its events. Starts the
    /// hub connection if needed, tracks the membership, and re-joins automatically after reconnects.
    /// Join failures are logged, never thrown: live updates are best-effort by design.
    /// Safe to call more than once for the same channel: membership is reference-counted, so the
    /// server is told to join only while it has not confirmed joining the channel on this connection
    /// (normally the first join; a later join retries one the server refused). Pair every call with
    /// one <see cref="LeaveChannelAsync"/>.
    /// </summary>
    /// <param name="channelKey">The channel key (e.g. <c>event:1</c>).</param>
    public async Task JoinChannelAsync(string channelKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelKey);

        // Counted before the connection is started, so the rejoin replay inside StartAsync sees it.
        _channelRefs.AddRef(channelKey);

        await StartAsync().ConfigureAwait(false);

        // Not "first join only": a first join the hub refused leaves the key counted but not joined,
        // and the count is never rolled back (another holder may share it), so any later join of a
        // counted, unjoined key invokes again. A key the start's rejoin replay just joined is skipped.
        await JoinOnServerAsync(channelKey, () => _channelRefs.NeedsServerJoin(channelKey)).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases one <see cref="JoinChannelAsync"/> for a live channel. Membership is
    /// reference-counted, so the server is told to leave (and the channel stops being re-joined
    /// after reconnects) only when the last outstanding join is released; until then the channel
    /// keeps delivering events to the remaining subscribers. A leave with no matching join is a
    /// no-op. Leave failures are logged, never thrown. Subscriptions registered via
    /// <see cref="OnChannelEvent"/> are not removed; dispose those individually.
    /// </summary>
    /// <param name="channelKey">The channel key (e.g. <c>event:1</c>).</param>
    public async Task LeaveChannelAsync(string channelKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelKey);

        if (!_channelRefs.Release(channelKey))
        {
            return;
        }

        SemaphoreSlim gate = ChannelGate(channelKey);
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // Counted again under the gate: a page that opened while this leave waited holds the channel.
            if (_channelRefs.RefCountFor(channelKey) == 0
                && _hubConnection is { State: HubConnectionState.Connected } connection)
            {
                await connection.InvokeAsync(LeaveChannelMethodName, channelKey, CancellationToken.None).ConfigureAwait(false);
                LogChannelLeft(channelKey);
            }
        }
#pragma warning disable CA1031 // A failed channel leave is logged; the server drops membership with the connection
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogChannelLeaveFailed(ex, channelKey);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Subscribes a handler to events received on a channel. Multiple handlers may observe the same
    /// channel concurrently. Handler parameters: (eventName, payloadJson). Dispose the returned
    /// subscription to unsubscribe. Subscribing does not join the channel on the server; call
    /// <see cref="JoinChannelAsync"/> as well.
    /// </summary>
    /// <param name="channelKey">The channel key (e.g. <c>event:1</c>).</param>
    /// <param name="handler">Invoked for every event received on the channel.</param>
    /// <returns>A subscription that unsubscribes the handler when disposed.</returns>
    public IDisposable OnChannelEvent(string channelKey, Func<string, string, Task> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelKey);
        ArgumentNullException.ThrowIfNull(handler);

        var subscription = new ChannelSubscription(this, channelKey, handler);
        lock (_channelSync)
        {
            if (!_channelSubscriptions.TryGetValue(channelKey, out List<ChannelSubscription>? subscriptions))
            {
                subscriptions = [];
                _channelSubscriptions[channelKey] = subscriptions;
            }

            subscriptions.Add(subscription);
        }

        return subscription;
    }

    /// <summary>
    /// Subscribes a handler invoked once for each restored connection, after the rejoin of its held
    /// channels was attempted: on the automatic reconnect path and on the restart that follows a
    /// close. It runs even if a join failed, because a page should still refresh once. SignalR delivers
    /// nothing that was sent while the connection was down, so a subscriber re-reads whatever it shows
    /// live. Not invoked for the first successful start of a connection, nor once the service has been
    /// stopped or disposed. Handlers are awaited one after another; one that throws, synchronously or
    /// after its first await, is logged and does not affect the rejoin or the other handlers. A method
    /// rather than an event so a handler is awaited instead of escaping as <c>async void</c>.
    /// </summary>
    /// <param name="handler">Invoked when a connection has been restored.</param>
    /// <returns>A subscription that unsubscribes the handler when disposed.</returns>
    public IDisposable OnConnectionRestored(Func<Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var subscription = new ConnectionRestoredSubscription(this, handler);
        lock (_channelSync)
        {
            _connectionRestoredSubscriptions.Add(subscription);
        }

        return subscription;
    }

    /// <summary>
    /// Stops the SignalR connection. Called on logout or disposal.
    /// </summary>
    /// <remarks>
    /// Ends the current lifetime: once this returns, no start or restart loop begun before it builds
    /// or starts a connection; only a later <see cref="StartAsync"/> (or <see cref="JoinChannelAsync"/>)
    /// connects again.
    /// </remarks>
    public Task StopAsync() => _disposed ? Task.CompletedTask : StopCoreAsync();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopCoreAsync().ConfigureAwait(false);

        // The stop above canceled any start in flight (its backoff and its connect) and waited for it
        // to release the gate, so nothing is left running against these.
        _startSync.Dispose();
        CancellationTokenSource final;
        lock (_lifetimeSync)
        {
            final = _lifetime;
        }

        await final.CancelAsync().ConfigureAwait(false);
        final.Dispose();
    }

    private async Task StopCoreAsync()
    {
        // End the lifetime first, so a start holding the gate gives up at its next check (and its
        // backoff or connect is canceled), then wait for the gate so it cannot start anything after
        // this returns.
        CancellationTokenSource ended;
        lock (_lifetimeSync)
        {
            ended = _lifetime;
            _lifetime = new CancellationTokenSource();
        }

        await ended.CancelAsync().ConfigureAwait(false);
        ended.Dispose();

        try
        {
            await _startSync.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // A concurrent dispose already stopped the connection.
            return;
        }

        try
        {
            if (_hubConnection is not null)
            {
                await _hubConnection.DisposeAsync().ConfigureAwait(false);
                _hubConnection = null;
            }

            Volatile.Write(ref _restoredConnection, null);
        }
        finally
        {
            try
            {
                _startSync.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently. Nothing to release.
            }
        }
    }

    private CancellationToken CurrentLifetime()
    {
        lock (_lifetimeSync)
        {
            try
            {
                return _lifetime.Token;
            }
            catch (ObjectDisposedException)
            {
                // Only the final lifetime is disposed, by DisposeAsync, after canceling it.
                return new CancellationToken(canceled: true);
            }
        }
    }

    private static async Task DelayUnlessStoppedAsync(TimeSpan delay, CancellationToken lifetime)
    {
        try
        {
            await Task.Delay(delay, lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped during the backoff: the caller's lifetime check ends its loop.
        }
    }

    /// <summary>
    /// Applies the transport options. Both modes skip negotiation and connect over WebSockets only:
    /// negotiate and connect are two separate requests, and behind a non-sticky ingress with more than
    /// one hub replica the connect can land on a replica that never issued the connection id and is
    /// refused with a 404. Without negotiation the connection is the single WebSocket request, so there
    /// is nothing to pin to a replica. WebSockets are therefore required; there is no Server-Sent Events
    /// or long-polling fallback.
    /// <para>
    /// Through the same-origin proxy (the browser path) the connection carries no token and no extra
    /// header: the browser cannot add headers to the WebSocket upgrade, a GET over HTTP/1.1 or an
    /// extended CONNECT over HTTP/2, which the proxy instead accepts only with the page's own
    /// <c>Origin</c> and authenticates with the bearer from the HttpOnly session cookie. A browser cannot
    /// read the status of a refused handshake either, so a refusal there looks like any other failure
    /// and the reconnect schedule keeps retrying until the user signs in again.
    /// </para>
    /// <para>
    /// A direct gateway connection (server-side Blazor, MAUI) builds its own socket
    /// (<see cref="ConnectWebSocketAsync"/>) carrying the client-held bearer, because a refused
    /// handshake otherwise surfaces as a bare <see cref="WebSocketException"/> with no status code. The
    /// factory rethrows it as <see cref="HttpRequestException"/> with the handshake status, which
    /// <see cref="UnboundedReconnectPolicy.IsAuthenticationRefused"/> recognises as a 401 or 403.
    /// </para>
    /// </summary>
    internal void ConfigureConnection(HttpConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.SkipNegotiation = true;
        options.Transports = HttpTransportType.WebSockets;

        if (UsesSameOriginProxy)
        {
            return;
        }

        options.AccessTokenProvider = _tokenStorageService.GetAccessTokenAsync;

        if (!OperatingSystem.IsBrowser())
        {
            options.WebSocketFactory = ConnectWebSocketAsync;
        }
    }

    /// <summary>
    /// Maps an http or https address to its WebSocket scheme. The transport hands the factory a ws or
    /// wss address already; this keeps the socket from ever receiving a scheme it rejects.
    /// </summary>
    private static Uri ToWebSocketUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return uri;
        }

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs,
        };
        return builder.Uri;
    }

    /// <summary>
    /// Opens the hub WebSocket for a direct (non-browser) connection: applies the configured headers
    /// and the bearer from token storage, and keeps the handshake response details so a refused upgrade
    /// is rethrown as <see cref="HttpRequestException"/> carrying its HTTP status.
    /// </summary>
    [UnsupportedOSPlatform("browser")]
    private async ValueTask<WebSocket> ConnectWebSocketAsync(WebSocketConnectionContext context, CancellationToken cancellationToken)
    {
        var webSocket = new ClientWebSocket();
        string? accessToken = null;
        try
        {
            webSocket.Options.CollectHttpResponseDetails = true;
            foreach (KeyValuePair<string, string> header in context.Options.Headers)
            {
                webSocket.Options.SetRequestHeader(header.Key, header.Value);
            }

            context.Options.WebSocketConfiguration?.Invoke(webSocket.Options);

            accessToken = await _tokenStorageService.GetAccessTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrEmpty(accessToken))
            {
                webSocket.Options.SetRequestHeader("Authorization", $"Bearer {accessToken}");
            }

            await webSocket.ConnectAsync(ToWebSocketUri(context.Uri), cancellationToken).ConfigureAwait(false);
            return webSocket;
        }
        catch (WebSocketException ex) when (webSocket.HttpStatusCode >= HttpStatusCode.Continue)
        {
            // The server answered the upgrade with a status other than 101 (a status of zero means no
            // answer arrived at all, which is a network failure and is rethrown as it is below).
            HttpStatusCode statusCode = webSocket.HttpStatusCode;
            webSocket.Dispose();
            await ReportRefusedHandshakeAsync(statusCode, accessToken).ConfigureAwait(false);
            throw new HttpRequestException(
                $"The notification hub refused the WebSocket handshake with HTTP {((int)statusCode).ToString(CultureInfo.InvariantCulture)}.",
                ex,
                statusCode);
        }
        catch
        {
            webSocket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gives a handshake the hub refused with <c>401</c> the API client's 401 handling (Store Run 5 R6a):
    /// the bearer it carried goes to the storage it came from for ONE renewal, and a refused renewal ends
    /// the session, so a locked or revoked user's shell signs out instead of keeping a hub that only
    /// reconnects into 401s. A 403 (signed in, not allowed) and a handshake that carried no bearer change
    /// nothing.
    /// </summary>
    /// <param name="statusCode">The status the hub answered the upgrade with.</param>
    /// <param name="accessToken">The bearer the handshake carried, or <see langword="null"/> when none.</param>
    /// <returns>A task that completes when the renewal attempt has finished.</returns>
    internal Task ReportRefusedHandshakeAsync(HttpStatusCode statusCode, string? accessToken) =>
        statusCode == HttpStatusCode.Unauthorized && !string.IsNullOrEmpty(accessToken)
            ? AuthDelegatingHandler.ReportRejectedAsync(accessToken, _tokenStorageService)
            : Task.CompletedTask;

    /// <summary>
    /// Clears and disposes the connection built for a start attempt that never succeeded, leaving the
    /// field null so the next <see cref="StartAsync"/> builds a fresh one. Tolerates
    /// <see cref="StopAsync"/> having already cleared the field.
    /// </summary>
    private async Task DiscardUnstartedConnectionAsync()
    {
        HubConnection? failed = _hubConnection;
        _hubConnection = null;

        if (failed is not null)
        {
            await failed.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RestartAfterCloseAsync(CancellationToken lifetime)
    {
        if (IsLifetimeOver(lifetime))
        {
            return;
        }

        LogReconnectExhausted(_hubUrl);

        // The serialized start rebuilds, retries with backoff, re-joins channels on success and
        // discards on terminal failure. A terminal failure is not the end: the loop starts again after
        // a capped backoff for as long as this lifetime lasts, so an outage of any length is recovered
        // within MaxRetryDelay of the network returning. Stop and dispose end the lifetime, and every
        // pass starts under that same lifetime, so a pass that begins after a stop builds nothing. A
        // refused authentication ends the loop: retrying with the same credentials cannot succeed.
        TimeSpan delay = InitialRetryDelay;
        while (true)
        {
            bool keepTrying = await StartForLifetimeAsync(lifetime).ConfigureAwait(false);

            if (!keepTrying || IsLifetimeOver(lifetime))
            {
                return;
            }

            if (_hubConnection is { State: not HubConnectionState.Disconnected })
            {
                // The rejoin ran inside the start. Only a connection that is really up reports it (a
                // Reconnecting one will reach the Reconnected handler, which raises its own signal),
                // and only the first loop to find it does.
                if (_hubConnection is { State: HubConnectionState.Connected } restored
                    && !ReferenceEquals(Interlocked.Exchange(ref _restoredConnection, restored), restored))
                {
                    await RaiseConnectionRestoredAsync().ConfigureAwait(false);
                }

                return;
            }

            var jittered = UnboundedReconnectPolicy.Jitter(delay, JitterSample());
            LogRestartRetrying(jittered, _hubUrl);
            await DelayUnlessStoppedAsync(jittered, lifetime).ConfigureAwait(false);
            if (IsLifetimeOver(lifetime))
            {
                return;
            }

            delay = delay * 2 > MaxRetryDelay ? MaxRetryDelay : delay * 2;
        }
    }

    private bool IsLifetimeOver(CancellationToken lifetime) => _disposed || lifetime.IsCancellationRequested;

    private async Task DispatchChannelEventAsync(string channelKey, string eventName, string payloadJson)
    {
        ChannelSubscription[] subscriptions;
        lock (_channelSync)
        {
            if (!_channelSubscriptions.TryGetValue(channelKey, out List<ChannelSubscription>? registered) || registered.Count == 0)
            {
                return;
            }

            subscriptions = [.. registered];
        }

        // Handlers are isolated: one failing subscriber must not starve the others.
        foreach (ChannelSubscription subscription in subscriptions)
        {
            try
            {
                await subscription.Handler.Invoke(eventName, payloadJson).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One subscriber's handler failure must not stop delivery to the others
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogChannelHandlerFailed(ex, channelKey, eventName);
            }
        }
    }

    /// <summary>
    /// The automatic reconnect path: one Reconnected is one restoration, so it always signals, unless a
    /// stop or dispose ended this connection's lifetime during the rejoin. It also takes the latch, so
    /// a restart loop still running does not report the same connection again.
    /// </summary>
    private async Task RejoinAndRaiseAsync(HubConnection connection, CancellationToken lifetime)
    {
        await RejoinChannelsAsync().ConfigureAwait(false);

        if (!IsLifetimeOver(lifetime) && connection.State == HubConnectionState.Connected)
        {
            Volatile.Write(ref _restoredConnection, connection);
            await RaiseConnectionRestoredAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Awaits each <see cref="OnConnectionRestored"/> handler in its own guard, so one that throws
    /// neither stops the others nor reaches the connection callback that raised the signal.
    /// </summary>
    private async Task RaiseConnectionRestoredAsync()
    {
        ConnectionRestoredSubscription[] subscriptions;
        lock (_channelSync)
        {
            subscriptions = [.. _connectionRestoredSubscriptions];
        }

        foreach (ConnectionRestoredSubscription subscription in subscriptions)
        {
            try
            {
                await subscription.Handler().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One connection-restored handler's failure must not stop the others
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogConnectionRestoredHandlerFailed(ex);
            }
        }
    }

    private void RemoveConnectionRestoredSubscription(ConnectionRestoredSubscription subscription)
    {
        lock (_channelSync)
        {
            _connectionRestoredSubscriptions.Remove(subscription);
        }
    }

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

    private void RemoveSubscription(ChannelSubscription subscription)
    {
        lock (_channelSync)
        {
            if (_channelSubscriptions.TryGetValue(subscription.ChannelKey, out List<ChannelSubscription>? subscriptions))
            {
                subscriptions.Remove(subscription);
                if (subscriptions.Count == 0)
                {
                    _channelSubscriptions.Remove(subscription.ChannelKey);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to notification hub at {HubUrl}")]
    private partial void LogConnected(string hubUrl);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to connect to notification hub at {HubUrl}")]
    private partial void LogConnectionFailed(Exception exception, string hubUrl);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification hub at {HubUrl} refused authentication; not retrying until the next start")]
    private partial void LogAuthenticationRefused(Exception exception, string hubUrl);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification hub automatic reconnect gave up, starting a new connection to {HubUrl}")]
    private partial void LogReconnectExhausted(string hubUrl);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification hub is still unreachable, starting again in {Delay} at {HubUrl}")]
    private partial void LogRestartRetrying(TimeSpan delay, string hubUrl);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification hub connection attempt {Attempt}/{MaxAttempts} failed, retrying in {Delay} — {HubUrl}")]
    private partial void LogRetrying(int attempt, int maxAttempts, TimeSpan delay, string hubUrl);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Joined live channel {ChannelKey}")]
    private partial void LogChannelJoined(string channelKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to join live channel {ChannelKey}")]
    private partial void LogChannelJoinFailed(Exception exception, string channelKey);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Left live channel {ChannelKey}")]
    private partial void LogChannelLeft(string channelKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to leave live channel {ChannelKey}")]
    private partial void LogChannelLeaveFailed(Exception exception, string channelKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Channel event handler failed for {ChannelKey}/{EventName}")]
    private partial void LogChannelHandlerFailed(Exception exception, string channelKey, string eventName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A ConnectionRestored handler failed after the notification hub reconnected")]
    private partial void LogConnectionRestoredHandlerFailed(Exception exception);

    private sealed class ChannelSubscription(NotificationHubService owner, string channelKey, Func<string, string, Task> handler) : IDisposable
    {
        public string ChannelKey { get; } = channelKey;

        public Func<string, string, Task> Handler { get; } = handler;

        public void Dispose() => owner.RemoveSubscription(this);
    }

    private sealed class ConnectionRestoredSubscription(NotificationHubService owner, Func<Task> handler) : IDisposable
    {
        public Func<Task> Handler { get; } = handler;

        public void Dispose() => owner.RemoveConnectionRestoredSubscription(this);
    }
}
