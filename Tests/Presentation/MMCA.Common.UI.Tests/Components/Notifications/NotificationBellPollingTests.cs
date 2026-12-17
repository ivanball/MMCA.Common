using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Components.Notifications;
using MMCA.Common.UI.Services.Notifications;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Notifications;

/// <summary>
/// Specifies when the <see cref="NotificationBell"/> periodic tick reads the unread count: on every
/// tick while no real-time push can arrive, and rarely while pushes are live, without ever leaving a
/// wrong number on the badge (a push is sent before the server commits the rows it announces).
/// </summary>
/// <remarks>
/// The inbox double completes synchronously and the poll loop runs on the renderer's dispatcher, so
/// work queued on that dispatcher after the clock moved runs after the whole tick. That makes "this
/// tick did not read" an exact statement, not a race: see <see cref="AdvanceAsync"/>.
/// </remarks>
public sealed class NotificationBellPollingTests : BunitTestBase
{
    private static readonly NotificationBellOptions Defaults = new();

    private readonly Mock<INotificationInboxUIService> _inbox = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly NotificationState _state;
    private readonly object _listener = new();

    private Func<Result<int>> _answer = static () => Result.Success(2);
    private bool _connected = true;
    private int _reads;

    public NotificationBellPollingTests()
    {
        _inbox
            .Setup(x => x.GetUnreadCountAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _reads++;
                return Task.FromResult(_answer());
            });
        _state = new NotificationState(_clock);
        Services.AddSingleton(_state);
        Services.AddSingleton(_inbox.Object);
        Services.AddSingleton<TimeProvider>(_clock);
    }

    /// <summary>Whether a push can reach this client: no listener at all, or a listener whose hub is down.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhilePushesAreNotLive_EveryTickReads(bool listenerAttached)
    {
        _connected = false;
        var cut = await RenderBellAsync(listenerAttached: listenerAttached);

        for (var tick = 1; tick <= 25; tick++)
        {
            await TickAsync(cut);
            _reads.Should().Be(1 + tick, "tick {0} has no push to rely on", tick);
        }
    }

    [Fact]
    public void TheDefaults_AreThirtySeconds_TenMinutes_AndFourSeconds()
    {
        Defaults.PollInterval.Should().Be(TimeSpan.FromSeconds(30));
        Defaults.ConnectedPollInterval.Should().Be(TimeSpan.FromMinutes(10));
        Defaults.PushRefreshWindow.Should().Be(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task WhilePushesAreLive_TheFirstTickReads_ThenTicksWaitForTheConnectedInterval()
    {
        var cut = await RenderBellAsync();

        await TickAsync(cut);
        _reads.Should().Be(2, "a notification sent before the connection came up is in neither the first read nor a push");

        // Two full cycles, so the read that ends one quiet period is shown to start the next.
        for (var cycle = 1; cycle <= 2; cycle++)
        {
            var readsBefore = _reads;
            var countReadAt = _clock.GetUtcNow();
            while (_clock.GetUtcNow() - countReadAt < Defaults.ConnectedPollInterval - Defaults.PollInterval)
            {
                await TickAsync(cut);
                _reads.Should().Be(readsBefore, "the count is only {0} old", _clock.GetUtcNow() - countReadAt);
            }

            // The tick that lands exactly on the interval may read or leave it to the next tick: on a
            // real clock the read's own latency decides which, so only the pair is specified.
            await TickAsync(cut);
            if (_reads == readsBefore)
            {
                await TickAsync(cut);
            }

            _reads.Should().Be(readsBefore + 1, "one read is due once the count is ConnectedPollInterval old");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task WithoutAConnectedInterval_EveryTickReadsEvenWhileConnected(int connectedSeconds)
    {
        var cut = await RenderBellAsync(new NotificationBellOptions { ConnectedPollInterval = TimeSpan.FromSeconds(connectedSeconds) });

        for (var tick = 1; tick <= 5; tick++)
        {
            await TickAsync(cut);
            _reads.Should().Be(1 + tick);
        }
    }

    [Fact]
    public async Task WhenTheConnectionDrops_TicksReadAgain_AndRelaxOnlyAfterAReadOnceItReturns()
    {
        var cut = await RenderBellAsync();
        await TickAsync(cut);
        await TickAsync(cut);
        _reads.Should().Be(2, "polling is relaxed before the drop");

        _connected = false;
        for (var tick = 1; tick <= 3; tick++)
        {
            await TickAsync(cut);
            _reads.Should().Be(2 + tick, "nothing but the probe says the connection is down");
        }

        _connected = true;
        await TickAsync(cut);
        _reads.Should().Be(6, "what was sent between the last read and the reconnect arrives in no push");

        await AssertQuietAsync(cut, ticks: 5);
    }

    [Fact]
    public async Task APush_ReadsAtOnce_ThenTicksReadUntilOneLandsAFullIntervalLater()
    {
        var cut = await RenderBellAsync();
        await TickAsync(cut);
        await AdvanceAsync(cut, TimeSpan.FromSeconds(10));
        _reads.Should().Be(2);

        await PushRefreshAsync(cut);
        _reads.Should().Be(3, "the push read does not wait for a tick");

        await AdvanceAsync(cut, TimeSpan.FromSeconds(20));
        _reads.Should().Be(4, "the first tick is only 20 s after the push");
        await TickAsync(cut);
        _reads.Should().Be(5, "the second tick is the first read more than 30 s after the push");

        await AssertQuietAsync(cut, ticks: 5);
    }

    [Fact]
    public async Task APushOnATick_IsNotConfirmedByAReadExactlyOneIntervalLater()
    {
        var cut = await RenderBellAsync();
        await TickAsync(cut);

        await PushRefreshAsync(cut);
        _reads.Should().Be(3);

        await TickAsync(cut);
        _reads.Should().Be(4);
        await TickAsync(cut);
        _reads.Should().Be(5, "the previous read landed exactly one interval after the push, not more");

        await AssertQuietAsync(cut, ticks: 5);
    }

    [Fact]
    public async Task ASecondPush_RestartsTheConfirmation()
    {
        var cut = await RenderBellAsync();
        await TickAsync(cut);
        await PushRefreshAsync(cut);
        await TickAsync(cut);
        await AdvanceAsync(cut, TimeSpan.FromSeconds(29));

        await PushRefreshAsync(cut);
        _reads.Should().Be(5);
        await AdvanceAsync(cut, TimeSpan.FromSeconds(1));
        _reads.Should().Be(6, "this tick would confirm the first push, but is 1 s after the second");
        await TickAsync(cut);
        _reads.Should().Be(7, "this read lands 31 s after the second push");

        await AssertQuietAsync(cut, ticks: 5);
    }

    /// <summary>
    /// The regression: the push overtakes the commit, so the read it triggers returns the OLD count and
    /// undoes the optimistic increment. With polling relaxed, nothing would correct it for ten minutes.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(1, 10)]
    [InlineData(2, 10)]
    public async Task WhenThePushReadReturnsTheOldCount_TheBadgeIsRightWithinTwoTicks(int committedBeforeTick, int secondsIntoTheInterval)
    {
        var cut = await RenderBellAsync();
        await TickAsync(cut);
        await TickAsync(cut);
        _reads.Should().Be(2, "polling is relaxed, so only the push can bring the ticks back");
        await AdvanceAsync(cut, TimeSpan.FromSeconds(secondsIntoTheInterval));

        await cut.InvokeAsync(_state.IncrementUnreadCount);
        _state.UnreadCount.Should().Be(3);
        await PushRefreshAsync(cut);
        _state.UnreadCount.Should().Be(2, "the rows are not committed yet, so this read undoes the increment");

        for (var tick = 1; tick <= 2; tick++)
        {
            if (tick == committedBeforeTick)
            {
                _answer = static () => Result.Success(3);
            }

            await TickAsync(cut, tick == 1 ? secondsIntoTheInterval : 0);
        }

        _state.UnreadCount.Should().Be(3);
        cut.Find(".mud-badge").TextContent.Trim().Should().Be("3");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedReadAfterConnecting_IsRetriedOnTheNextTick(bool throws)
    {
        var cut = await RenderBellAsync();

        FailReads(throws);
        await TickAsync(cut);
        await TickAsync(cut);
        _reads.Should().Be(3, "neither failed read confirmed the count");

        _answer = static () => Result.Success(2);
        await TickAsync(cut);
        _reads.Should().Be(4);
        await AssertQuietAsync(cut, ticks: 5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedReadAfterAPush_IsRetriedOnTheNextTick(bool throws)
    {
        var cut = await RenderBellAsync();
        await TickAsync(cut);
        await PushRefreshAsync(cut);
        await TickAsync(cut);

        // This tick would be the confirming read of the push.
        FailReads(throws);
        await TickAsync(cut);
        _reads.Should().Be(5);

        _answer = static () => Result.Success(7);
        await TickAsync(cut);
        _reads.Should().Be(6);
        _state.UnreadCount.Should().Be(7);
        await AssertQuietAsync(cut, ticks: 5);
    }

    private async Task<IRenderedComponent<NotificationBell>> RenderBellAsync(
        NotificationBellOptions? options = null,
        bool listenerAttached = true)
    {
        Services.AddSingleton<IOptions<NotificationBellOptions>>(Options.Create(options ?? Defaults));
        if (listenerAttached)
        {
            _state.AttachPushSource(_listener, () => _connected);
        }

        var cut = RenderUnderTest<NotificationBell>(_ => { });
        await cut.InvokeAsync(() => { });
        _reads.Should().Be(1, "the first read is unconditional");
        return cut;
    }

    /// <summary>Moves the clock to the next tick; <paramref name="secondsAlreadySpent"/> of the interval have passed.</summary>
    private Task TickAsync(IRenderedComponent<NotificationBell> cut, int secondsAlreadySpent = 0) =>
        AdvanceAsync(cut, Defaults.PollInterval - TimeSpan.FromSeconds(secondsAlreadySpent));

    /// <summary>
    /// Moves the clock, then waits for the renderer's dispatcher to drain: a tick fired by the move has
    /// posted the poll loop there first. Never pass more than one interval: PeriodicTimer merges ticks.
    /// </summary>
    private Task AdvanceAsync(IRenderedComponent<NotificationBell> cut, TimeSpan by)
    {
        _clock.Advance(by);
        return cut.InvokeAsync(() => { });
    }

    private Task PushRefreshAsync(IRenderedComponent<NotificationBell> cut) => cut.InvokeAsync(_state.RequestRefresh);

    private async Task AssertQuietAsync(IRenderedComponent<NotificationBell> cut, int ticks)
    {
        var readsBefore = _reads;
        for (var tick = 1; tick <= ticks; tick++)
        {
            await TickAsync(cut);
        }

        _reads.Should().Be(readsBefore, "polling is relaxed again");
    }

    private void FailReads(bool throws) =>
        _answer = throws
            ? static () => throw new HttpRequestException("connection reset")
            : static () => Result.Failure<int>(Error.Validation("Http.ServiceUnavailable", "Service unavailable."));
}
