using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Notifications;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Notifications;

/// <summary>
/// Verifies the testable surface of <see cref="NotificationHubService"/>: constructor endpoint
/// validation, the idle lifecycle (not connected before start; stop/dispose are safe no-ops), and
/// the channel API's argument validation, subscription registry, and disconnected no-op paths.
/// The terminal-failure path of the retry loop IS covered, via the internal
/// <c>InitialRetryDelay</c> override plus an unroutable endpoint: it is the path that regressed
/// (H20), and a failed start used to leave the connection field populated so every later start
/// no-opped forever.
/// PARTIAL BY DESIGN: the successful <c>StartAsync</c>, the ReceiveNotification and
/// ReceiveChannelEvent wiring, and the join/re-join invocations build a real SignalR
/// <c>HubConnection</c> internally via <c>HubConnectionBuilder</c> with no injectable extension point, so
/// exercising them would need a live hub. Left uncovered rather than changing Source (covered end
/// to end by the consuming apps' E2E suites).
/// The reference-counted channel membership that decides WHETHER those invocations happen is
/// covered directly in <see cref="ChannelReferenceCounterTests"/>, since the decision is the part
/// that regressed and it is reachable without a connection.
/// </summary>
public sealed class NotificationHubServiceTests
{
    private static NotificationHubService CreateSut(IOptions<ApiSettings>? apiSettings = null) =>
        new(
            new Mock<ITokenStorageService>().Object,
            apiSettings ?? Options.Create(new ApiSettings { ApiEndpoint = "https://api.example.com/" }),
            NullLogger<NotificationHubService>.Instance);

    [Fact]
    public void Ctor_WithNullApiSettings_ThrowsArgumentNull()
    {
        var act = () => new NotificationHubService(
            new Mock<ITokenStorageService>().Object,
            null!,
            NullLogger<NotificationHubService>.Instance);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Ctor_WithMissingApiEndpoint_ThrowsArgumentNull()
    {
        var act = () => CreateSut(Options.Create(new ApiSettings()));

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task IsConnected_BeforeStart_IsFalse()
    {
        await using var sut = CreateSut();

        sut.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task StopAsync_WithoutStart_DoesNotThrow()
    {
        await using var sut = CreateSut();

        var act = () => sut.StopAsync();

        await act.Should().NotThrowAsync();
        sut.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task DisposeAsync_WithoutStart_DoesNotThrowAndIsIdempotent()
    {
        var sut = CreateSut();

        var act = async () =>
        {
            await sut.DisposeAsync();
            await sut.DisposeAsync();
        };

        await act.Should().NotThrowAsync();
    }

    // ── Channel API: argument validation ──
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task JoinChannelAsync_WithBlankChannel_ThrowsArgumentException(string channelKey)
    {
        await using var sut = CreateSut();

        var act = () => sut.JoinChannelAsync(channelKey);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task LeaveChannelAsync_WithBlankChannel_ThrowsArgumentException(string channelKey)
    {
        await using var sut = CreateSut();

        var act = () => sut.LeaveChannelAsync(channelKey);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task OnChannelEvent_WithBlankChannel_ThrowsArgumentException()
    {
        await using var sut = CreateSut();

        var act = () => sut.OnChannelEvent(" ", (_, _) => Task.CompletedTask);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task OnChannelEvent_WithNullHandler_ThrowsArgumentNull()
    {
        await using var sut = CreateSut();

        var act = () => sut.OnChannelEvent("event:1", null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // ── Channel API: subscription lifecycle ──
    [Fact]
    public async Task OnChannelEvent_ReturnsSubscription_WhoseDisposeIsIdempotent()
    {
        await using var sut = CreateSut();

        IDisposable subscription = sut.OnChannelEvent("event:1", (_, _) => Task.CompletedTask);

        var act = () =>
        {
            subscription.Dispose();
            subscription.Dispose();
        };

        act.Should().NotThrow();
    }

    [Fact]
    public async Task OnChannelEvent_AllowsMultipleSubscribersOnSameChannel()
    {
        await using var sut = CreateSut();

        IDisposable first = sut.OnChannelEvent("event:1", (_, _) => Task.CompletedTask);
        IDisposable second = sut.OnChannelEvent("event:1", (_, _) => Task.CompletedTask);

        var act = () =>
        {
            first.Dispose();
            second.Dispose();
        };

        act.Should().NotThrow();
    }

    // ── Channel API: disconnected no-op ──
    [Fact]
    public async Task LeaveChannelAsync_WithoutConnection_DoesNotThrow()
    {
        await using var sut = CreateSut();

        var act = () => sut.LeaveChannelAsync("event:1");

        await act.Should().NotThrowAsync();
        sut.IsConnected.Should().BeFalse();
    }

    // ── Terminal connection failure must not poison later starts (H20) ──
    [Fact]
    public async Task StartAsync_AfterExhaustedRetries_RetriesOnNextCall()
    {
        var logger = new CapturingLogger();
        var tokenStorage = new Mock<ITokenStorageService>();

        // The access-token provider runs before the negotiate request, so throwing here fails every
        // attempt without any network wait.
        tokenStorage.Setup(t => t.GetAccessTokenAsync()).ThrowsAsync(new InvalidOperationException("no session"));

        await using var sut = new NotificationHubService(
            tokenStorage.Object,
            Options.Create(new ApiSettings { ApiEndpoint = "http://127.0.0.1:1" }),
            logger)
        {
            InitialRetryDelay = TimeSpan.Zero,
        };

        await sut.StartAsync();
        await sut.StartAsync();

        logger.FailureCount.Should().Be(
            2,
            "a start that never connected must leave no connection behind, or the second call no-ops forever");
        sut.IsConnected.Should().BeFalse();
    }

    // -- A connection whose reconnect gave up must not satisfy the start guard forever (M125) --
    [Fact]
    public async Task StartAsync_WithADisconnectedConnectionInTheField_RebuildsInsteadOfNoOping()
    {
        var server = new InMemoryHubServer();
        var built = 0;
        await using var sut = CreateInMemorySut(server, () => Interlocked.Increment(ref built));

        await sut.StartAsync();
        sut.IsConnected.Should().BeTrue();

        // A close with no error raises no restart, so the dead connection stays in the field.
        server.DropAll(error: null);
        await WaitUntilAsync(() => !sut.IsConnected);

        await sut.StartAsync();

        Volatile.Read(ref built).Should().Be(2, "a Disconnected connection must be discarded and rebuilt");
        sut.IsConnected.Should().BeTrue();
    }

    [Fact]
    public async Task WhenTheConnectionClosesWithAnError_TheServiceStartsANewOne()
    {
        var server = new InMemoryHubServer();
        var built = 0;
        await using var sut = CreateInMemorySut(server, () => Interlocked.Increment(ref built));

        await sut.StartAsync();
        sut.IsConnected.Should().BeTrue();

        // What HubConnection raises once its automatic reconnect schedule is exhausted.
        server.DropAll(new IOException("reconnect attempts exhausted"));

        await WaitUntilAsync(() => Volatile.Read(ref built) == 2 && sut.IsConnected);
    }

    // -- A drop of any length is recovered without a page reload (X-08) --
    [Fact]
    public async Task WhenTheNetworkStaysDownPastEveryStartRetry_TheServiceKeepsTryingAndRejoinsItsChannels()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });

        await sut.JoinChannelAsync("event:1");
        sut.IsConnected.Should().BeTrue();
        int joinsBeforeDrop = server.JoinCount("event:1");
        joinsBeforeDrop.Should().BePositive();

        // The network goes away and stays away well past one start's four attempts (the old code
        // discarded the connection after them and never tried again until a page reload).
        server.RefuseConnections = true;
        int attemptsBeforeDrop = server.ConnectAttempts;
        server.DropAll(new IOException("network down"));
        await WaitUntilAsync(() => server.ConnectAttempts >= attemptsBeforeDrop + 12);
        sut.IsConnected.Should().BeFalse();

        server.RefuseConnections = false;

        await WaitUntilAsync(() => sut.IsConnected && server.JoinCount("event:1") > joinsBeforeDrop);
    }

    // -- OnConnectionRestored: a subscriber is told when a connection has been restored --
    [Fact]
    public async Task ConnectionRestored_IsNotRaisedForTheFirstStart()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });
        var raised = 0;
        using var subscription = sut.OnConnectionRestored(() => CountAsync(ref raised));

        await sut.JoinChannelAsync("event:1");
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);

        Volatile.Read(ref raised).Should().Be(0, "nothing was missed before the first connection");
    }

    [Fact]
    public async Task ConnectionRestored_IsRaisedExactlyOnceAfterTheRejoin_OnTheAutomaticReconnectPath()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { }, new ImmediateRetryPolicy());
        var raised = 0;
        var joinsAtSignal = -1;
        using var subscription = sut.OnConnectionRestored(() =>
        {
            Volatile.Write(ref joinsAtSignal, server.JoinCount("event:1"));
            return CountAsync(ref raised);
        });

        await sut.JoinChannelAsync("event:1");
        int joinsBeforeDrop = server.JoinCount("event:1");
        server.DropAll(new IOException("connection lost"));

        await WaitUntilAsync(() => Volatile.Read(ref raised) > 0);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        Volatile.Read(ref raised).Should().Be(1);
        Volatile.Read(ref joinsAtSignal).Should().BeGreaterThan(joinsBeforeDrop, "the rejoin runs before the signal");
    }

    [Fact]
    public async Task ConnectionRestored_IsRaisedExactlyOnceAfterTheRejoin_OnTheRestartAfterAClose()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });
        var raised = 0;
        var joinsAtSignal = -1;
        using var subscription = sut.OnConnectionRestored(() =>
        {
            Volatile.Write(ref joinsAtSignal, server.JoinCount("event:1"));
            return CountAsync(ref raised);
        });

        await sut.JoinChannelAsync("event:1");
        int joinsBeforeDrop = server.JoinCount("event:1");
        server.DropAll(new IOException("reconnect attempts exhausted"));

        await WaitUntilAsync(() => Volatile.Read(ref raised) > 0);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        Volatile.Read(ref raised).Should().Be(1);
        Volatile.Read(ref joinsAtSignal).Should().BeGreaterThan(joinsBeforeDrop, "the rejoin runs before the signal");
    }

    // A second outage on the same connection is a second restoration, so the latch must not swallow it.
    [Fact]
    public async Task ConnectionRestored_IsRaisedAgainForASecondOutage()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { }, new ImmediateRetryPolicy());
        var raised = 0;
        using var subscription = sut.OnConnectionRestored(() => CountAsync(ref raised));

        await sut.JoinChannelAsync("event:1");
        server.DropAll(new IOException("connection lost"));
        await WaitUntilAsync(() => Volatile.Read(ref raised) == 1);

        server.DropAll(new IOException("connection lost again"));
        await WaitUntilAsync(() => Volatile.Read(ref raised) == 2);
    }

    [Fact]
    public async Task ConnectionRestored_IsStillRaisedWhenAJoinFails()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { }, new ImmediateRetryPolicy());
        var raised = 0;
        using var subscription = sut.OnConnectionRestored(() => CountAsync(ref raised));

        await sut.JoinChannelAsync("event:1");
        server.FailJoins = true;
        server.DropAll(new IOException("connection lost"));

        await WaitUntilAsync(() => Volatile.Read(ref raised) == 1);
    }

    // UI-306: a refused first join used to stay unjoined until a full reconnect, because a later
    // overlapping join saw a count above zero and never invoked the server again.
    [Fact]
    public async Task JoinChannelAsync_AfterARefusedFirstJoin_TheNextOverlappingJoinRetries_ThenStops()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });
        await sut.StartAsync();

        server.FailJoins = true;
        await sut.JoinChannelAsync("event:1");
        server.JoinCount("event:1").Should().Be(1, "the first join reached the server and was refused");

        server.FailJoins = false;
        await sut.JoinChannelAsync("event:1");
        server.JoinCount("event:1").Should().Be(2, "a counted but unjoined key is joined again by the next holder");

        await sut.JoinChannelAsync("event:1");
        server.JoinCount("event:1").Should().Be(2, "once the server confirmed the join, more holders only count");
    }

    [Fact]
    public async Task JoinChannelAsync_BeforeTheFirstStart_JoinsOnceThroughTheStartReplay()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });

        await sut.JoinChannelAsync("event:1");

        sut.IsConnected.Should().BeTrue();
        server.JoinCount("event:1").Should().Be(1, "the start's rejoin replay joined the key, so the join itself does not repeat it");
    }

    // UI-301: the start retry and the restart loop draw their jitter from the injected sample.
    [Fact]
    public async Task WhenTheNetworkStaysDown_TheRestartBackoffIsJittered()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });
        var samples = 0;
        sut.JitterSample = () =>
        {
            Interlocked.Increment(ref samples);
            return 0.5;
        };

        await sut.StartAsync();
        server.RefuseConnections = true;
        int attemptsBeforeDrop = server.ConnectAttempts;
        server.DropAll(new IOException("network down"));
        await WaitUntilAsync(() => server.ConnectAttempts >= attemptsBeforeDrop + 6);

        Volatile.Read(ref samples).Should().BePositive("every backoff between attempts is jittered");
    }

    [Fact]
    public async Task ConnectionRestored_IsNotRaisedAfterDispose_OnTheReconnectPath()
    {
        var server = new InMemoryHubServer();
        var sut = CreateInMemorySut(server, () => { }, new ImmediateRetryPolicy());
        var raised = 0;
        using var subscription = sut.OnConnectionRestored(() => CountAsync(ref raised));
        var joinGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await sut.JoinChannelAsync("event:1");
        int joinsBeforeDrop = server.JoinCount("event:1");
        server.JoinGate = joinGate.Task;
        server.DropAll(new IOException("connection lost"));

        // The rejoin is now in flight on the restored connection, held open by the server.
        await WaitUntilAsync(() => server.JoinCount("event:1") > joinsBeforeDrop);
        await sut.DisposeAsync();
        joinGate.TrySetResult();
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        Volatile.Read(ref raised).Should().Be(0, "a disposed service must not call its subscribers");
    }

    [Fact]
    public async Task ConnectionRestored_AHandlerThatThrows_DoesNotBreakTheRejoinOrOtherHandlers()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { }, new ImmediateRetryPolicy());
        var other = 0;
        using var failing = sut.OnConnectionRestored(async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("subscriber failed");
        });
        using var counting = sut.OnConnectionRestored(() => CountAsync(ref other));

        await sut.JoinChannelAsync("event:1");
        int joinsBeforeDrop = server.JoinCount("event:1");
        server.DropAll(new IOException("connection lost"));

        await WaitUntilAsync(() => Volatile.Read(ref other) == 1);
        sut.IsConnected.Should().BeTrue("the connection must survive a handler that throws");
        server.JoinCount("event:1").Should().BeGreaterThan(joinsBeforeDrop, "the rejoin ran before the handlers were told");
    }

    [Fact]
    public async Task ConnectionRestored_ADisposedSubscription_IsNotCalled()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { }, new ImmediateRetryPolicy());
        var removed = 0;
        var kept = 0;
        sut.OnConnectionRestored(() => CountAsync(ref removed)).Dispose();
        using var subscription = sut.OnConnectionRestored(() => CountAsync(ref kept));

        await sut.JoinChannelAsync("event:1");
        server.DropAll(new IOException("connection lost"));

        await WaitUntilAsync(() => Volatile.Read(ref kept) == 1);
        Volatile.Read(ref removed).Should().Be(0);
    }

    private static Task CountAsync(ref int counter)
    {
        Interlocked.Increment(ref counter);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task DisposeAsync_StopsTheRestartLoop()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });

        await sut.StartAsync();
        server.RefuseConnections = true;
        server.DropAll(new IOException("network down"));
        int attemptsBeforeDrop = server.ConnectAttempts;
        await WaitUntilAsync(() => server.ConnectAttempts >= attemptsBeforeDrop + 6);

        await sut.DisposeAsync();
        int attemptsAtDispose = server.ConnectAttempts;
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        // At most the attempt already in flight when disposal began may still land.
        server.ConnectAttempts.Should().BeLessThanOrEqualTo(attemptsAtDispose + 1);
        sut.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void UnboundedReconnectPolicy_NeverGivesUp_AndWaitsAtMostThirtySeconds()
    {
        var policy = new UnboundedReconnectPolicy(static () => 0);
        var delays = new List<TimeSpan>();

        for (long retry = 0; retry < 500; retry++)
        {
            TimeSpan? delay = policy.NextRetryDelay(
                new Microsoft.AspNetCore.SignalR.Client.RetryContext
                {
                    PreviousRetryCount = retry,
                    ElapsedTime = TimeSpan.FromSeconds(retry * 30),
                    RetryReason = new IOException("network down"),
                });

            delay.Should().NotBeNull("a null delay ends automatic reconnect, which must never happen while the service lives");
            delays.Add(delay!.Value);
        }

        delays.Should().OnlyContain(d => d >= TimeSpan.Zero && d <= TimeSpan.FromSeconds(30));
        delays[0].Should().Be(TimeSpan.Zero, "the first reconnect is immediate");
        delays[^1].Should().Be(TimeSpan.FromSeconds(30), "a long outage settles on the 30-second cap");
    }

    // UI-301: clients dropped by one event must not retry in lockstep against the recovering replica.
    [Fact]
    public void UnboundedReconnectPolicy_JittersEveryDelay_WithinSeventyToOneHundredPercent_NeverPastTheCap()
    {
        var policy = new UnboundedReconnectPolicy(static () => 0.999);

        TimeSpan Delay(long retry) => policy.NextRetryDelay(new Microsoft.AspNetCore.SignalR.Client.RetryContext
        {
            PreviousRetryCount = retry,
            ElapsedTime = TimeSpan.Zero,
            RetryReason = new IOException("network down"),
        })!.Value;

        Delay(0).Should().BeCloseTo(UnboundedReconnectPolicy.FirstRetrySpread * 0.999, TimeSpan.FromMilliseconds(1),
            "the first retry is spread over a window instead of being immediate for every client");
        Delay(1).Should().BeCloseTo(TimeSpan.FromSeconds(2) * 0.7003, TimeSpan.FromMilliseconds(1));
        Delay(400).Should().BeCloseTo(TimeSpan.FromSeconds(30) * 0.7003, TimeSpan.FromMilliseconds(1));
        Delay(400).Should().BeLessThanOrEqualTo(UnboundedReconnectPolicy.MaxDelay);
    }

    [Fact]
    public void UnboundedReconnectPolicy_WithTheSharedRandom_SpreadsTheCappedDelay()
    {
        var policy = new UnboundedReconnectPolicy();
        var delays = Enumerable.Range(0, 200)
            .Select(_ => policy.NextRetryDelay(new Microsoft.AspNetCore.SignalR.Client.RetryContext
            {
                PreviousRetryCount = 100,
                ElapsedTime = TimeSpan.Zero,
                RetryReason = new IOException("network down"),
            })!.Value)
            .ToList();

        delays.Should().OnlyContain(d => d >= TimeSpan.FromSeconds(21) && d <= TimeSpan.FromSeconds(30));
        delays.Distinct().Count().Should().BeGreaterThan(1, "a constant delay would keep every client in lockstep");
    }

    [Theory]
    [InlineData(0.0, 10_000)]
    [InlineData(0.5, 8_500)]
    [InlineData(1.0, 7_000)]
    public void Jitter_ShortensADelayByUpToThirtyPercent(double sample, int expectedMilliseconds) =>
        UnboundedReconnectPolicy.Jitter(TimeSpan.FromSeconds(10), sample)
            .Should().Be(TimeSpan.FromMilliseconds(expectedMilliseconds));

    // -- A stop during an outage is final until the next start (review R2) --
    [Fact]
    public async Task StopAsync_DuringAnOutage_NoRetryLoopStartsAConnectionWhenTheNetworkReturns()
    {
        var server = new InMemoryHubServer();
        NotificationHubService? service = null;
        var stopCall = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var built = 0;

        // Build 1 is the first start, build 2 the restart loop's first pass (refused four times), build
        // 3 its second pass: the user signs out right there, and the network comes back at that moment.
        await using var sut = CreateInMemorySut(server, () =>
        {
            if (Interlocked.Increment(ref built) == 3)
            {
                stopCall.TrySetResult(service!.StopAsync());
                server.RefuseConnections = false;
            }
        });
        service = sut;

        await sut.StartAsync();
        sut.IsConnected.Should().BeTrue();
        server.RefuseConnections = true;
        server.DropAll(new IOException("network down"));

        Task stop = await stopCall.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        int attemptsAtStop = server.ConnectAttempts;
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        sut.IsConnected.Should().BeFalse("a stop is final until StartAsync is called again");
        server.ConnectAttempts.Should().Be(attemptsAtStop, "no start or restart loop may connect after StopAsync returned");
    }

    // -- An expired session stops reconnecting (review R3) --
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void UnboundedReconnectPolicy_WhenNegotiateRefusesAuthentication_Stops(HttpStatusCode status)
    {
        var policy = new UnboundedReconnectPolicy();

        TimeSpan? delay = policy.NextRetryDelay(new Microsoft.AspNetCore.SignalR.Client.RetryContext
        {
            PreviousRetryCount = 1,
            ElapsedTime = TimeSpan.FromSeconds(2),
            RetryReason = new HttpRequestException("negotiate refused", null, status),
        });

        delay.Should().BeNull("retrying with the credentials the server just refused cannot succeed");
    }

    // With negotiation skipped there is no negotiate response to carry the status: the hub's own
    // WebSocket factory rethrows the refused handshake as HttpRequestException(status) around the
    // WebSocketException, and the policy must still stop on it.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void UnboundedReconnectPolicy_WhenTheWebSocketHandshakeIsRefused_Stops(HttpStatusCode status)
    {
        var policy = new UnboundedReconnectPolicy();
        var refusal = new HttpRequestException(
            "handshake refused",
            new System.Net.WebSockets.WebSocketException("The server returned status code '401' when status code '101' was expected."),
            status);

        TimeSpan? delay = policy.NextRetryDelay(new Microsoft.AspNetCore.SignalR.Client.RetryContext
        {
            PreviousRetryCount = 1,
            ElapsedTime = TimeSpan.FromSeconds(2),
            RetryReason = refusal,
        });

        delay.Should().BeNull("a refused WebSocket handshake is the same expired session a refused negotiate was");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadGateway)]
    public void UnboundedReconnectPolicy_WhenNegotiateFailsTransiently_KeepsRetryingWithinTheCap(HttpStatusCode status)
    {
        var policy = new UnboundedReconnectPolicy(static () => 0);

        TimeSpan? delay = policy.NextRetryDelay(new Microsoft.AspNetCore.SignalR.Client.RetryContext
        {
            PreviousRetryCount = 400,
            ElapsedTime = TimeSpan.FromHours(3),
            RetryReason = new HttpRequestException("gateway down", null, status),
        });

        delay.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task WhenTheServerRefusesAuthentication_TheRestartLoopStops()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });

        await sut.StartAsync();
        sut.IsConnected.Should().BeTrue();

        // The session expired while connected: every new negotiate is answered 401.
        server.RefuseAuthentication = true;
        int attemptsBeforeDrop = server.ConnectAttempts;
        server.DropAll(new IOException("connection lost"));

        await WaitUntilAsync(() => server.ConnectAttempts > attemptsBeforeDrop);
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        server.ConnectAttempts.Should().Be(attemptsBeforeDrop + 1, "a refused authentication ends the restart loop at once");
        sut.IsConnected.Should().BeFalse();
    }

    // -- ReceiveChannelEvent: delivery to the channel's subscribers --
    [Fact]
    public async Task ChannelEvent_IsDeliveredToEverySubscriberOfItsChannel_EvenWhenOneThrows()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });
        var delivered = new TaskCompletionSource<(string EventName, string Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherChannel = 0;
        using var failing = sut.OnChannelEvent("event:1", (_, _) => throw new InvalidOperationException("subscriber bug"));
        using var healthy = sut.OnChannelEvent("event:1", (name, payload) =>
        {
            delivered.TrySetResult((name, payload));
            return Task.CompletedTask;
        });
        using var other = sut.OnChannelEvent("event:2", (_, _) => CountAsync(ref otherChannel));
        await sut.JoinChannelAsync("event:1");

        await server.SendChannelEventAsync("event:1", "SessionStarted", """{"id":7}""");

        var received = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        received.Should().Be(("SessionStarted", """{"id":7}"""));
        Volatile.Read(ref otherChannel).Should().Be(0, "an event reaches only its own channel's subscribers");
        sut.IsConnected.Should().BeTrue("a throwing subscriber must not fault the connection");
    }

    [Fact]
    public async Task ChannelEvent_ForAChannelWithNoSubscriber_IsDropped()
    {
        var server = new InMemoryHubServer();
        await using var sut = CreateInMemorySut(server, () => { });
        var unsubscribed = 0;
        var gone = sut.OnChannelEvent("event:gone", (_, _) => CountAsync(ref unsubscribed));
        gone.Dispose();
        var delivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var marker = sut.OnChannelEvent("event:marker", (name, _) =>
        {
            delivered.TrySetResult(name);
            return Task.CompletedTask;
        });
        await sut.StartAsync();

        // The connection dispatches invocations in order, so once the marker arrives the earlier
        // events have been handled.
        await server.SendChannelEventAsync("event:gone", "Ignored", "{}");
        await server.SendChannelEventAsync("event:never-subscribed", "Ignored", "{}");
        await server.SendChannelEventAsync("event:marker", "Marker", "{}");

        (await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Should().Be("Marker");
        Volatile.Read(ref unsubscribed).Should().Be(0, "a disposed subscription receives nothing");
        sut.IsConnected.Should().BeTrue();
    }

    private static NotificationHubService CreateInMemorySut(
        InMemoryHubServer server,
        Action onBuild,
        Microsoft.AspNetCore.SignalR.Client.IRetryPolicy? retryPolicy = null) =>
        new(
            new Mock<ITokenStorageService>().Object,
            Options.Create(new ApiSettings { ApiEndpoint = "http://in-memory" }),
            NullLogger<NotificationHubService>.Instance)
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(1),
            MaxRetryDelay = TimeSpan.FromMilliseconds(10),
            ConnectionFactory = () =>
            {
                onBuild();
                return server.CreateConnection(retryPolicy);
            },
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should hold within five seconds");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A reconnect schedule with no wait, so the automatic reconnect path runs at once.</summary>
    private sealed class ImmediateRetryPolicy : Microsoft.AspNetCore.SignalR.Client.IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(Microsoft.AspNetCore.SignalR.Client.RetryContext retryContext) => TimeSpan.Zero;
    }

    // ── Concurrent starts must not each build a connection (L11) ──
    [Fact]
    public async Task StartAsync_CalledConcurrently_NeverRunsTwoStartsAtOnce()
    {
        // Two components calling JoinChannelAsync at the same time both used to see a null
        // connection field, both build one, and start both: the loser's socket leaked with
        // duplicate server registrations. Blazor Server has no single synchronization context,
        // so nothing else serialized them.
        var tokenStorage = new ConcurrencyTrackingTokenStorage();

        await using var sut = new NotificationHubService(
            tokenStorage,
            Options.Create(new ApiSettings { ApiEndpoint = "http://127.0.0.1:1" }),
            NullLogger<NotificationHubService>.Instance)
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(1),
        };

        await Task.WhenAll(
            Task.Run(async () => await sut.StartAsync()),
            Task.Run(async () => await sut.StartAsync()));

        // The access-token provider runs inside the guarded body, so overlapping entries there mean
        // overlapping starts. Reverting the fix lets both callers in, and this reads 2.
        tokenStorage.MaxConcurrentCalls.Should().Be(1, "StartAsync must be serialized");
    }

    /// <summary>
    /// A token provider that records how many callers are inside it at once and then fails the
    /// attempt fast (the provider runs before the negotiate request, so no network wait). The short
    /// hold widens the overlap window: without it a revert could slip through unobserved. The
    /// flakiness is one-sided, so a false pass is only ever possible on the reverted code.
    /// </summary>
    private sealed class ConcurrencyTrackingTokenStorage : ITokenStorageService
    {
        private int _current;
        private int _max;

        public int MaxConcurrentCalls => Volatile.Read(ref _max);

        public async Task<string?> GetAccessTokenAsync()
        {
            var inside = Interlocked.Increment(ref _current);
            RecordMax(inside);
            try
            {
                await Task.Delay(50).ConfigureAwait(false);
                throw new InvalidOperationException("no session");
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }

        public Task<string?> GetRefreshTokenAsync() => Task.FromResult<string?>(null);

        public Task SetTokensAsync(string accessToken, string refreshToken) => Task.CompletedTask;

        public Task ClearTokensAsync() => Task.CompletedTask;

        private void RecordMax(int inside)
        {
            int observed = Volatile.Read(ref _max);
            while (inside > observed)
            {
                int previous = Interlocked.CompareExchange(ref _max, inside, observed);
                if (previous == observed)
                {
                    return;
                }

                observed = previous;
            }
        }
    }

    /// <summary>Counts the terminal "Failed to connect" warning; the retry loop's own messages are ignored.</summary>
    private sealed class CapturingLogger : ILogger<NotificationHubService>
    {
        private int _failureCount;

        public int FailureCount => Volatile.Read(ref _failureCount);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (formatter(state, exception).Contains("Failed to connect", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _failureCount);
            }
        }
    }
}

/// <summary>
/// Covers the reference-counted channel membership behind
/// <see cref="NotificationHubService.JoinChannelAsync"/> / <see cref="NotificationHubService.LeaveChannelAsync"/>.
/// The regression these lock down (H13): with the previous <c>HashSet</c> the first leaver removed the
/// only entry, so a page leaving a channel cut an invisible listener off from the same channel.
/// </summary>
public sealed class ChannelReferenceCounterTests
{
    [Fact]
    public void AddRef_FirstJoin_SignalsServerJoin_SecondDoesNot()
    {
        var sut = new ChannelReferenceCounter();

        sut.AddRef("event:1").Should().BeTrue("the server must be told to join on the 0 to 1 transition");
        sut.AddRef("event:1").Should().BeFalse("the connection is already in the group");
        sut.RefCountFor("event:1").Should().Be(2);
    }

    [Fact]
    public void Release_WithOutstandingRefs_DoesNotSignalServerLeave()
    {
        var sut = new ChannelReferenceCounter();
        sut.AddRef("event:1");
        sut.AddRef("event:1");

        bool shouldLeave = sut.Release("event:1");

        shouldLeave.Should().BeFalse("a second subscriber still holds the channel");
        sut.RefCountFor("event:1").Should().Be(1);
        sut.Snapshot().Should().Contain("event:1", "membership must survive one of two subscribers leaving");
    }

    [Fact]
    public void Release_OnLastRef_SignalsServerLeaveExactlyOnce()
    {
        var sut = new ChannelReferenceCounter();
        sut.AddRef("event:1");
        sut.AddRef("event:1");

        sut.Release("event:1").Should().BeFalse();
        sut.Release("event:1").Should().BeTrue("the last outstanding join releases the group membership");
        sut.Release("event:1").Should().BeFalse("an extra leave must not re-signal the server");

        sut.RefCountFor("event:1").Should().Be(0);
        sut.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public void Release_WithoutJoin_IsSafeNoOpAndNeverNegative()
    {
        var sut = new ChannelReferenceCounter();

        bool shouldLeave = sut.Release("never-joined");

        shouldLeave.Should().BeFalse();
        sut.RefCountFor("never-joined").Should().Be(0, "the count must never go negative");
        sut.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public void Snapshot_ReturnsDistinctKeysWithOutstandingRefs()
    {
        var sut = new ChannelReferenceCounter();
        sut.AddRef("event:1");
        sut.AddRef("event:1");
        sut.AddRef("event:2");
        sut.AddRef("event:3");
        sut.Release("event:3");

        // Reconnect replay: one re-join per held channel, regardless of how many subscribers hold it.
        sut.Snapshot().Should().BeEquivalentTo("event:1", "event:2");
    }

    [Fact]
    public void NeedsServerJoin_IsTrueForAHeldKeyUntilMarkedJoined()
    {
        var sut = new ChannelReferenceCounter();
        sut.NeedsServerJoin("event:1").Should().BeFalse("a key nobody holds needs no join");

        sut.AddRef("event:1");
        sut.NeedsServerJoin("event:1").Should().BeTrue();

        sut.AddRef("event:1");
        sut.NeedsServerJoin("event:1").Should().BeTrue("a refused first join stays retryable for an overlapping holder");

        sut.MarkJoined("event:1");
        sut.NeedsServerJoin("event:1").Should().BeFalse();
        sut.RefCountFor("event:1").Should().Be(2, "the count is never rolled back by a failed join");
    }

    [Fact]
    public void ARefusedJoin_DoesNotBreakThePairing_OneLeaveKeepsTheOtherHolder()
    {
        var sut = new ChannelReferenceCounter();
        sut.AddRef("event:1"); // holder A, the server refuses
        sut.AddRef("event:1"); // holder B retries and succeeds
        sut.MarkJoined("event:1");

        sut.Release("event:1").Should().BeFalse("holder A leaving must not drop holder B's live channel");
        sut.NeedsServerJoin("event:1").Should().BeFalse("B's join still stands");
        sut.Release("event:1").Should().BeTrue();
    }

    [Fact]
    public void MarkJoined_AfterTheLastLeave_IsIgnored_AndALaterJoinNeedsTheServerAgain()
    {
        var sut = new ChannelReferenceCounter();
        sut.AddRef("event:1");
        sut.Release("event:1");

        sut.MarkJoined("event:1");
        sut.AddRef("event:1");

        sut.NeedsServerJoin("event:1").Should().BeTrue("a join answered after its leave must not mark a later hold joined");
    }

    [Fact]
    public void ResetJoined_KeepsTheCounts_AndMakesEveryHeldKeyNeedAJoin()
    {
        var sut = new ChannelReferenceCounter();
        sut.AddRef("event:1");
        sut.MarkJoined("event:1");

        sut.ResetJoined();

        sut.NeedsServerJoin("event:1").Should().BeTrue("a new connection holds no server group membership");
        sut.RefCountFor("event:1").Should().Be(1);
    }
}
