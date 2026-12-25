using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Notifications;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Notifications;

/// <summary>
/// Joins, leaves and the rejoin after a reconnect that overlap on one channel. Whatever the order, the
/// server ends up agreeing with the pages: a channel somebody holds is joined and its events arrive, a
/// channel nobody holds is not. The server holds back the answer to a join, so each test decides what
/// overlaps; nothing here depends on how fast a thread runs.
/// </summary>
public sealed class NotificationHubChannelOrderTests : IAsyncDisposable
{
    private const string Channel = "event:1";
    private const string Other = "event:2";
    private const string Marker = "event:marker";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly InMemoryHubServer _server = new();
    private readonly TaskCompletionSource _answerJoins = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _restored = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly NotificationHubService _sut;

    public NotificationHubChannelOrderTests() =>
        _sut = new(
            new Mock<ITokenStorageService>().Object,
            Options.Create(new ApiSettings { ApiEndpoint = "http://in-memory" }),
            NullLogger<NotificationHubService>.Instance)
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(1),
            MaxRetryDelay = TimeSpan.FromMilliseconds(10),
            ConnectionFactory = () => _server.CreateConnection(new ImmediateRetryPolicy()),
        };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _answerJoins.TrySetResult();
        await _sut.DisposeAsync();
    }

    // A page opens (which starts the connection), closes again before the server answered, and the next
    // page on the same channel opens at once.
    [Fact]
    public async Task LeaveThenJoin_WhileTheFirstJoinIsUnanswered_KeepsTheNewPageOnTheChannel()
    {
        _server.JoinGate = _answerJoins.Task;
        var firstPage = _sut.JoinChannelAsync(Channel);
        await UntilAsync(() => _server.JoinCount(Channel) == 1);

        var firstPageCloses = _sut.LeaveChannelAsync(Channel);
        var secondPage = _sut.JoinChannelAsync(Channel);
        _answerJoins.SetResult();
        await Task.WhenAll(firstPage, firstPageCloses, secondPage).WaitAsync(Patience, Ct);

        _server.IsMember(Channel).Should().BeTrue("the second page is open");
        (await EventsReceivedAsync(Channel)).Should().Equal(["Changed"], "the second page shows the channel live");

        await _sut.LeaveChannelAsync(Channel).WaitAsync(Patience, Ct);
        _server.IsMember(Channel).Should().BeFalse("the last page closed");
    }

    // After a reconnect every held channel is joined again, one by one. A page that closes in the
    // meantime must not be joined on behalf of nobody.
    [Fact]
    public async Task LeavingAChannel_WhileTheReconnectJoinsAnother_LeavesItForGood()
    {
        await _sut.JoinChannelAsync(Channel);
        await _sut.JoinChannelAsync(Other);
        await ReconnectWithJoinsHeldAsync(() => _server.JoinCount(Channel) + _server.JoinCount(Other) == 3);
        var (held, waiting) = _server.JoinCount(Channel) == 2 ? (Channel, Other) : (Other, Channel);

        var closes = _sut.LeaveChannelAsync(waiting);
        _answerJoins.SetResult();
        await closes.WaitAsync(Patience, Ct);
        await RestoredAsync();

        _server.IsMember(waiting).Should().BeFalse("nobody holds it");
        _server.IsMember(held).Should().BeTrue("its page is still open");
        (await EventsReceivedAsync(waiting)).Should().BeEmpty();
        (await EventsReceivedAsync(held)).Should().Equal("Changed");
    }

    // Controls: overlaps that end right, and have to stay so.
    [Fact]
    public async Task LeaveThenJoin_WhileTheReconnectJoinsTheChannel_KeepsTheNewPageOnTheChannel()
    {
        await _sut.JoinChannelAsync(Channel);
        await ReconnectWithJoinsHeldAsync(() => _server.JoinCount(Channel) == 2);

        var firstPageCloses = _sut.LeaveChannelAsync(Channel);
        var secondPage = _sut.JoinChannelAsync(Channel);
        _answerJoins.SetResult();
        await Task.WhenAll(firstPageCloses, secondPage).WaitAsync(Patience, Ct);
        await RestoredAsync();

        _server.IsMember(Channel).Should().BeTrue("the second page is open");
        (await EventsReceivedAsync(Channel)).Should().Equal("Changed");
    }

    [Fact]
    public async Task LeavingTheChannelTheReconnectIsJoining_LeavesItForGood()
    {
        await _sut.JoinChannelAsync(Channel);
        await ReconnectWithJoinsHeldAsync(() => _server.JoinCount(Channel) == 2);

        var closes = _sut.LeaveChannelAsync(Channel);
        _answerJoins.SetResult();
        await closes.WaitAsync(Patience, Ct);
        await RestoredAsync();

        _server.IsMember(Channel).Should().BeFalse("nobody holds it");
    }

    [Fact]
    public async Task OneOfTwoPagesLeaving_WhileTheirJoinIsUnanswered_KeepsTheOther()
    {
        _server.JoinGate = _answerJoins.Task;
        var firstPage = _sut.JoinChannelAsync(Channel);
        await UntilAsync(() => _server.JoinCount(Channel) == 1);

        var secondPage = _sut.JoinChannelAsync(Channel);
        var firstPageCloses = _sut.LeaveChannelAsync(Channel);
        _answerJoins.SetResult();
        await Task.WhenAll(firstPage, secondPage, firstPageCloses).WaitAsync(Patience, Ct);

        _server.IsMember(Channel).Should().BeTrue("the second page is open");
    }

    [Fact]
    public async Task Disposing_WhileAJoinIsUnanswered_EndsEveryCallThatWaits()
    {
        await _sut.JoinChannelAsync(Channel);
        await ReconnectWithJoinsHeldAsync(() => _server.JoinCount(Channel) == 2);
        var closes = _sut.LeaveChannelAsync(Channel);
        var opens = _sut.JoinChannelAsync(Channel);

        await _sut.DisposeAsync().AsTask().WaitAsync(Patience, Ct);

        var waiting = () => Task.WhenAll(closes, opens).WaitAsync(Patience, Ct);
        await waiting.Should().NotThrowAsync("live updates are best effort");
    }

    /// <summary>Drops the connection and returns once the new one has a rejoin on its way that the server does not answer yet.</summary>
    private Task ReconnectWithJoinsHeldAsync(Func<bool> joinArrived)
    {
        _server.JoinGate = _answerJoins.Task;
        _ = _sut.OnConnectionRestored(() =>
        {
            _restored.TrySetResult();
            return Task.CompletedTask;
        });
        _server.DropAll(new IOException("connection lost"));
        return UntilAsync(joinArrived);
    }

    /// <summary>Waits for the end of the rejoin.</summary>
    private Task RestoredAsync() => _restored.Task.WaitAsync(Patience, Ct);

    /// <summary>
    /// Publishes one event to the channel's members and returns what arrived. The connection hands over its
    /// messages in order, so once the marker arrives, so has everything sent before it.
    /// </summary>
    private async Task<IReadOnlyList<string>> EventsReceivedAsync(string channelKey)
    {
        var received = new List<string>();
        var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var channelEvents = _sut.OnChannelEvent(channelKey, (name, _) =>
        {
            received.Add(name);
            return Task.CompletedTask;
        });
        using var markerEvents = _sut.OnChannelEvent(Marker, (_, _) =>
        {
            marker.TrySetResult();
            return Task.CompletedTask;
        });

        await _server.PublishToMembersAsync(channelKey, "Changed", "{}");
        await _server.SendChannelEventAsync(Marker, "Marker", "{}");
        await marker.Task.WaitAsync(Patience, Ct);
        return received;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.Add(Patience);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should hold within five seconds");
            await Task.Delay(5, Ct);
        }
    }

    /// <summary>A reconnect schedule with no wait.</summary>
    private sealed class ImmediateRetryPolicy : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) => TimeSpan.Zero;
    }
}
