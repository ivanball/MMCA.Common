using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Shared.Notifications;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Hubs;

/// <summary>
/// NTF-102: channel joins are bounded per connection, both in how many channels the connection
/// holds at once and in how fast it may attempt joins. Refused joins spend the budget too, because
/// every join that passes the shape check consults the host's entitlement check.
/// </summary>
public sealed class NotificationHubChannelBoundsTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    /// <summary>
    /// One connection: SignalR builds a hub per invocation over the same context, so each call gets
    /// a new hub sharing the connection's <see cref="HubCallerContext.Items"/> bag.
    /// </summary>
    private sealed class Connection(PushNotificationSettings settings, IChannelJoinAuthorizer authorizer, TimeProvider time)
    {
        private readonly Mock<HubCallerContext> _context = CreateContext();

        public Mock<IGroupManager> Groups { get; } = new();

        public Task JoinAsync(string channelKey) => Hub().JoinChannelAsync(channelKey);

        public Task LeaveAsync(string channelKey) => Hub().LeaveChannelAsync(channelKey);

        private NotificationHub Hub() =>
            new(Options.Create(settings), NullLogger<NotificationHub>.Instance, authorizer, time)
            {
                Groups = Groups.Object,
                Context = _context.Object,
            };

        private static Mock<HubCallerContext> CreateContext()
        {
            var context = new Mock<HubCallerContext>();
            context.SetupGet(c => c.ConnectionId).Returns(Guid.NewGuid().ToString());
            context.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
            context.SetupGet(c => c.User).Returns(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "7")], authenticationType: "TestAuth")));
            return context;
        }
    }

    private sealed class CountingAuthorizer(Func<string, bool> allow) : IChannelJoinAuthorizer
    {
        public int Calls { get; private set; }

        public ValueTask<bool> CanJoinAsync(ClaimsPrincipal? user, string channelKey, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(allow(channelKey));
        }
    }

    private Connection Open(PushNotificationSettings settings, CountingAuthorizer authorizer) => new(settings, authorizer, _time);

    // ── Membership cap ──
    [Fact]
    public async Task JoinChannelAsync_PastTheMembershipCap_IsRefusedWithoutConsultingTheAuthorizer()
    {
        var authorizer = new CountingAuthorizer(_ => true);
        var connection = Open(new PushNotificationSettings { MaxChannelsPerConnection = 2 }, authorizer);
        await connection.JoinAsync("event:1");
        await connection.JoinAsync("event:2");

        Func<Task> third = () => connection.JoinAsync("event:3");

        await third.Should().ThrowAsync<HubException>().WithMessage("Too many channels*");
        authorizer.Calls.Should().Be(2);
        connection.Groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), "event:3", It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task JoinChannelAsync_ForAChannelAlreadyHeld_DoesNotTakeASecondSlot()
    {
        var connection = Open(new PushNotificationSettings { MaxChannelsPerConnection = 1 }, new CountingAuthorizer(_ => true));
        await connection.JoinAsync("event:1");

        Func<Task> again = () => connection.JoinAsync("event:1");

        await again.Should().NotThrowAsync();
    }

    [Fact]
    public async Task LeaveChannelAsync_FreesTheSlotForAnotherChannel()
    {
        var connection = Open(new PushNotificationSettings { MaxChannelsPerConnection = 1 }, new CountingAuthorizer(_ => true));
        await connection.JoinAsync("event:1");
        await connection.LeaveAsync("event:1");

        Func<Task> other = () => connection.JoinAsync("event:2");

        await other.Should().NotThrowAsync();
    }

    [Fact]
    public async Task JoinChannelAsync_ThatIsRefused_DoesNotKeepASlot()
    {
        var connection = Open(
            new PushNotificationSettings { MaxChannelsPerConnection = 1 },
            new CountingAuthorizer(key => !string.Equals(key, "event:1", StringComparison.Ordinal)));
        Func<Task> refused = () => connection.JoinAsync("event:1");
        await refused.Should().ThrowAsync<HubException>().WithMessage("Not authorized*");

        Func<Task> allowed = () => connection.JoinAsync("event:2");

        await allowed.Should().NotThrowAsync();
    }

    // ── Join rate ──
    [Fact]
    public async Task JoinChannelAsync_PastTheBurst_IsRefusedBeforeTheAuthorizer_CountingRefusedJoins()
    {
        var authorizer = new CountingAuthorizer(_ => false);
        var connection = Open(new PushNotificationSettings { ChannelJoinBurst = 3, ChannelJoinsPerMinute = 60 }, authorizer);
        for (var i = 0; i < 3; i++)
        {
            Func<Task> refused = () => connection.JoinAsync("event:1");
            await refused.Should().ThrowAsync<HubException>().WithMessage("Not authorized*");
        }

        Func<Task> throttled = () => connection.JoinAsync("event:1");

        await throttled.Should().ThrowAsync<HubException>().WithMessage("Too many channel joins*");
        authorizer.Calls.Should().Be(3, "the throttled attempt must not reach the entitlement check");
    }

    [Fact]
    public async Task JoinChannelAsync_WithAMalformedKey_SpendsTheBudgetToo()
    {
        var connection = Open(new PushNotificationSettings { ChannelJoinBurst = 1, ChannelJoinsPerMinute = 60 }, new CountingAuthorizer(_ => true));
        Func<Task> malformed = () => connection.JoinAsync("not-a-key");
        await malformed.Should().ThrowAsync<HubException>().WithMessage("Invalid channel key*");

        Func<Task> next = () => connection.JoinAsync("event:1");

        await next.Should().ThrowAsync<HubException>().WithMessage("Too many channel joins*");
    }

    [Fact]
    public async Task JoinChannelAsync_AfterTheBucketRefills_IsAllowedAgain()
    {
        var connection = Open(new PushNotificationSettings { ChannelJoinBurst = 1, ChannelJoinsPerMinute = 60 }, new CountingAuthorizer(_ => true));
        await connection.JoinAsync("event:1");
        Func<Task> tooSoon = () => connection.JoinAsync("event:2");
        await tooSoon.Should().ThrowAsync<HubException>().WithMessage("Too many channel joins*");

        _time.Advance(TimeSpan.FromSeconds(1));
        Func<Task> refilled = () => connection.JoinAsync("event:2");

        await refilled.Should().NotThrowAsync("sixty joins a minute refill one attempt a second");
    }

    [Fact]
    public async Task JoinChannelAsync_OnANewConnection_StartsWithAFullBurst()
    {
        var settings = new PushNotificationSettings { ChannelJoinBurst = 2, ChannelJoinsPerMinute = 1 };
        var first = Open(settings, new CountingAuthorizer(_ => true));
        await first.JoinAsync("event:1");
        await first.JoinAsync("session:1");
        Func<Task> spent = () => first.JoinAsync("session:2");
        await spent.Should().ThrowAsync<HubException>().WithMessage("Too many channel joins*");

        var reconnected = Open(settings, new CountingAuthorizer(_ => true));
        Func<Task> rejoin = async () =>
        {
            await reconnected.JoinAsync("event:1");
            await reconnected.JoinAsync("session:1");
        };

        await rejoin.Should().NotThrowAsync("a reconnect re-joins every channel it held without being throttled");
    }

    [Fact]
    public async Task JoinChannelAsync_WithBothBoundsOff_IsNeverRefusedForVolume()
    {
        var connection = Open(
            new PushNotificationSettings { MaxChannelsPerConnection = 0, ChannelJoinsPerMinute = 0 },
            new CountingAuthorizer(_ => true));

        Func<Task> many = async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                await connection.JoinAsync(NotificationScopeKey.ForEvent(i));
            }
        };

        await many.Should().NotThrowAsync();
    }

    [Fact]
    public void Defaults_AllowAReconnectToRejoinEveryHeldChannel()
    {
        var settings = new PushNotificationSettings();

        settings.MaxChannelsPerConnection.Should().Be(32);
        settings.ChannelJoinsPerMinute.Should().Be(60);
        settings.ChannelJoinBurst.Should().BeGreaterThanOrEqualTo(settings.MaxChannelsPerConnection);
    }
}
