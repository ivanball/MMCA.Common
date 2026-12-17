using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Components.Notifications;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Notifications;
using MMCA.Common.UI.Tests.Services.Notifications;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Notifications;

/// <summary>
/// Covers <see cref="NotificationListener"/>, the invisible component that turns hub notifications
/// into badge state and a toast. The regression these lock down (M54): the callback dispatched a
/// render without guarding the disposed-component race, so an event arriving after the page had
/// navigated away threw back into the hub service's own receive handler.
/// </summary>
public sealed class NotificationListenerTests : BunitTestBase
{
    private static readonly TimeSpan Window = new NotificationBellOptions().PushRefreshWindow;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly NotificationState _state;
    private readonly Mock<IToastService> _toast = new();
    private int _refreshRequests;

    public NotificationListenerTests()
    {
        _state = new NotificationState(_clock);
        _state.OnRefreshRequested += (_, _) => _refreshRequests++;
        Services.AddSingleton(_state);

        // The wait before a push asks for a refresh runs off this clock (last registration wins).
        Services.AddSingleton<TimeProvider>(_clock);

        // The listener reads the current notification scope; an unscoped host is the default
        // (AddNotificationUI registers this same provider).
        Services.AddSingleton<INotificationScopeProvider, NullNotificationScopeProvider>();

        // Registered after the base class's default facade, so this wins: it is the only way to make
        // the dispatched body throw the way a torn-down circuit does.
        Services.AddSingleton(_toast.Object);
        Services.AddSingleton(_ =>
        {
            var tokenStorage = new Mock<ITokenStorageService>();

            // The access-token provider runs before the negotiate request, so throwing here makes the
            // background connect attempt fail immediately instead of waiting on a real socket.
            tokenStorage
                .Setup(t => t.GetAccessTokenAsync())
                .ThrowsAsync(new InvalidOperationException("no session"));

            return new NotificationHubService(
                tokenStorage.Object,
                Options.Create(new ApiSettings { ApiEndpoint = "http://127.0.0.1:1" }),
                NullLogger<NotificationHubService>.Instance)
            {
                InitialRetryDelay = TimeSpan.Zero,
            };
        });
    }

    [Fact]
    public async Task NotificationWhileRendered_IncrementsUnreadAndRequestsRefresh()
    {
        Func<string, string, Task> callback = await RenderAndCaptureCallbackAsync();

        await callback("Title", "Body");

        _state.UnreadCount.Should().Be(1, "the badge updates optimistically, before any API round-trip");
        VerifyToasts(Times.Once());
        _refreshRequests.Should().Be(0, "the read waits, so a broadcast does not bring every client back at once");

        await AdvanceAsync(Window);

        _refreshRequests.Should().Be(1, "NotificationBell still fetches the authoritative count");
    }

    // Many pushes, because the delay is random: each must fall in the second half of the window. The
    // clock moves in 100 ms steps, so the step that raised the request also shows the delays differ.
    [Fact]
    public async Task EachRefreshRequest_WaitsARandomTimeInTheSecondHalfOfTheWindow()
    {
        Func<string, string, Task> callback = await RenderAndCaptureCallbackAsync();
        var step = TimeSpan.FromMilliseconds(100);
        TimeSpan justUnderHalf = (Window / 2).Subtract(TimeSpan.FromMilliseconds(1));
        var delays = new HashSet<TimeSpan>();

        for (var push = 1; push <= 25; push++)
        {
            await callback("Title", "Body");
            await AdvanceAsync(justUnderHalf);
            _refreshRequests.Should().Be(push - 1, "push {0} must wait at least half the window", push);

            await AdvanceAsync(TimeSpan.FromMilliseconds(1));
            TimeSpan waited = Window / 2;
            while (_refreshRequests < push && waited < Window)
            {
                await AdvanceAsync(step);
                waited += step;
            }

            _refreshRequests.Should().Be(push, "push {0} must be requested by the end of the window", push);
            delays.Add(waited);
        }

        delays.Should().HaveCountGreaterThan(1, "clients that wait the same time still arrive together");
    }

    [Fact]
    public async Task PushesDuringOneWait_ShareOneRequest_AndALaterPushRaisesAnother()
    {
        Func<string, string, Task> callback = await RenderAndCaptureCallbackAsync();

        await callback("First", "Body");
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await callback("Second", "Body");
        await callback("Third", "Body");
        _state.UnreadCount.Should().Be(3, "only the read is shared; every push counts at once");
        VerifyToasts(Times.Exactly(3));
        _refreshRequests.Should().Be(0);

        await AdvanceAsync(Window - TimeSpan.FromSeconds(1));
        _refreshRequests.Should().Be(1, "the wait began with the first push");
        await AdvanceAsync(Window * 2);
        _refreshRequests.Should().Be(1, "the later pushes queued no request of their own");

        await callback("Fourth", "Body");
        await AdvanceAsync(Window);
        _refreshRequests.Should().Be(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task WithoutARefreshWindow_TheRequestIsRaisedAtOnce(int windowSeconds)
    {
        Services.AddSingleton<IOptions<NotificationBellOptions>>(
            Options.Create(new NotificationBellOptions { PushRefreshWindow = TimeSpan.FromSeconds(windowSeconds) }));
        Func<string, string, Task> callback = await RenderAndCaptureCallbackAsync();

        await callback("Title", "Body");
        _refreshRequests.Should().Be(1);

        await callback("Title", "Body");
        _refreshRequests.Should().Be(2);
    }

    [Fact]
    public async Task DisposedDuringTheWait_RequestsNothingAndDoesNotThrow()
    {
        Func<string, string, Task> callback = await RenderAndCaptureCallbackAsync();
        await callback("Title", "Body");

        Func<Task> disposeAndOutlastTheWindow = async () =>
        {
            await DisposeComponentsAsync();
            await AdvanceAsync(Window);
        };

        await disposeAndOutlastTheWindow.Should().NotThrowAsync();
        Renderer.UnhandledException.IsCompleted.Should().BeFalse("the canceled wait is not a component failure");
        _refreshRequests.Should().Be(0, "no component is left to refresh");
    }

    // The hub service outlives the listener and another feature can keep or bring back its connection,
    // so the test reconnects it: pushes must still read as not live, because nothing handles them.
    [Fact]
    public async Task PushesAreLive_OnlyWhileARenderedListenerIsConnected()
    {
        var server = new InMemoryHubServer();
        UseHub(server);
        NotificationHubService hubService = Services.GetRequiredService<NotificationHubService>();
        await hubService.StartAsync();
        hubService.IsConnected.Should().BeTrue();
        _state.IsPushLive.Should().BeFalse("a connection with no listener delivers no notification");

        _ = RenderAs<NotificationListener>(TestPrincipal.AuthenticatedUser(), _ => { });
        await WaitUntilAsync(() => _state.IsPushLive);

        await DisposeComponentsAsync();
        await hubService.StartAsync();

        hubService.IsConnected.Should().BeTrue();
        _state.IsPushLive.Should().BeFalse("the disposed listener detached itself");
    }

    // A drop that heals between two ticks is invisible to the bell's own probe, yet whatever was sent
    // in the gap is in no push: the restored signal must make the next tick read.
    [Fact]
    public async Task ADropThatHealsBetweenTwoTicks_MakesTheNextTickReadOnce()
    {
        TimeSpan tick = new NotificationBellOptions().PollInterval;
        var server = new InMemoryHubServer();
        UseHub(server);
        var reads = 0;
        var inbox = new Mock<INotificationInboxUIService>();
        inbox.Setup(i => i.GetUnreadCountAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(Result.Success(Interlocked.Increment(ref reads))));
        Services.AddSingleton(inbox.Object);

        _ = RenderAs<NotificationBell>(TestPrincipal.AuthenticatedUser(), _ => { });
        _ = RenderAs<NotificationListener>(TestPrincipal.AuthenticatedUser(), _ => { });
        await WaitUntilAsync(() => _state.IsPushLive);
        await AdvanceAsync(tick);
        await AdvanceAsync(tick);
        reads.Should().Be(2, "pushes are live, so the second tick is quiet");

        // Registered after the listener's own handler and run after it, so this marks it as finished.
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = Services.GetRequiredService<NotificationHubService>().OnConnectionRestored(() =>
        {
            restored.TrySetResult();
            return Task.CompletedTask;
        });
        server.DropAll(new IOException("The connection was reset."));
        await WaitUntilAsync(() => restored.Task.IsCompleted);
        _state.IsPushLive.Should().BeTrue();

        await AdvanceAsync(tick);
        reads.Should().Be(3, "the gap may have hidden a notification");
        await AdvanceAsync(tick);
        reads.Should().Be(3, "one read covers the gap");
    }

    // bUnit's dispatcher keeps working after the components are disposed, so the disposed-renderer
    // race cannot be staged by disposal alone: the exception it raises is injected at the dispatched
    // body instead. Both types the guard names are exercised.
    [Fact]
    public Task NotificationDispatchThrowingObjectDisposed_DoesNotThrowBackAtTheHub() =>
        AssertDispatchExceptionIsSwallowedAsync(new ObjectDisposedException("Renderer"));

    [Fact]
    public Task NotificationDispatchThrowingInvalidOperation_DoesNotThrowBackAtTheHub() =>
        AssertDispatchExceptionIsSwallowedAsync(new InvalidOperationException("The renderer has been disposed."));

    // OBS-7: notifications are scoped (one conference event, one tenant), and the inbox and badge
    // count only the current scope. The live toast and the optimistic badge bump ignored the scope,
    // so a notification sent for another event toasted on this one. A notification whose live
    // metadata names a different scope must leave both alone; the current scope's still shows.
    [Fact]
    public async Task NotificationForAnotherScope_ShowsNoToastAndDoesNotBumpTheBadge()
    {
        var server = new InMemoryHubServer();
        var scope = new Mock<INotificationScopeProvider>();
        scope.Setup(s => s.GetCurrentScopeKeyAsync(It.IsAny<CancellationToken>())).ReturnsAsync("event:2");
        Services.AddSingleton(scope.Object);
        Services.AddSingleton(_ => new NotificationHubService(
            new Mock<ITokenStorageService>().Object,
            Options.Create(new ApiSettings { ApiEndpoint = "http://in-memory" }),
            NullLogger<NotificationHubService>.Instance)
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(1),
            MaxRetryDelay = TimeSpan.FromMilliseconds(10),
            ConnectionFactory = server.CreateConnection,
        });
        _ = RenderAs<NotificationListener>(
            TestPrincipal.AuthenticatedUser(), _ => { });
        NotificationHubService hubService = Services.GetRequiredService<NotificationHubService>();

        // Polled, not WaitForAssertion: the listener renders nothing when a notification arrives, and
        // bUnit's wait helpers only re-check on a render.
        await WaitUntilAsync(() => hubService.IsConnected);

        await server.SendNotificationAsync("Other event", "Body", new Dictionary<string, string>(StringComparer.Ordinal) { ["scopeKey"] = "event:1" });
        await server.SendNotificationAsync("This event", "Body", new Dictionary<string, string>(StringComparer.Ordinal) { ["scopeKey"] = "event:2" });

        // The second notification is the sync point: invocations arrive in order, so once it has
        // toasted, the first one has been handled too.
        await WaitUntilAsync(() => _toast.Invocations.Any(i =>
            string.Equals(i.Method.Name, nameof(IToastService.ShowPersistent), StringComparison.Ordinal)
            && Equals(i.Arguments[0], "This event")));
        _toast.Verify(
            t => t.ShowPersistent("Other event", It.IsAny<string>(), It.IsAny<ToastSeverity>()),
            Times.Never,
            "a notification for another scope must not toast here");
        _state.UnreadCount.Should().Be(1, "only the current scope's notification counts toward this scope's badge");
    }

    private void UseHub(InMemoryHubServer server) =>
        Services.AddSingleton(_ => new NotificationHubService(
            new Mock<ITokenStorageService>().Object,
            Options.Create(new ApiSettings { ApiEndpoint = "http://in-memory" }),
            NullLogger<NotificationHubService>.Instance)
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(1),
            MaxRetryDelay = TimeSpan.FromMilliseconds(10),
            ConnectionFactory = server.CreateConnection,
        });

    private void VerifyToasts(Times times) =>
        _toast.Verify(t => t.ShowPersistent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ToastSeverity>()), times);

    // A wait or tick ended by the move posts its continuation to the renderer's dispatcher, so work
    // queued there afterwards runs last and the caller sees its effects (or their absence).
    private Task AdvanceAsync(TimeSpan by)
    {
        _clock.Advance(by);
        return Renderer.Dispatcher.InvokeAsync(() => { });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should hold within five seconds");
            await Task.Delay(10, Xunit.TestContext.Current.CancellationToken);
        }
    }

    private async Task AssertDispatchExceptionIsSwallowedAsync(Exception raised)
    {
        _toast
            .Setup(t => t.ShowPersistent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ToastSeverity>()))
            .Throws(raised);
        Func<string, string, Task> callback = await RenderAndCaptureCallbackAsync();

        await DisposeComponentsAsync();

        Func<Task> raise = () => callback("Title", "Body");

        await raise.Should().NotThrowAsync(
            "a render dispatched onto a disposed component must not surface inside the hub's receive handler");
    }

    private async Task<Func<string, string, Task>> RenderAndCaptureCallbackAsync()
    {
        IRenderedComponent<NotificationListener> cut = RenderAs<NotificationListener>(
            TestPrincipal.AuthenticatedUser(), _ => { });

        NotificationHubService hubService = Services.GetRequiredService<NotificationHubService>();

        // The callback is assigned in the component's first-render hook, before the hub connect.
        await cut.WaitForAssertionAsync(() => hubService.NotificationCallback.Should().NotBeNull());

        return hubService.NotificationCallback!;
    }
}
