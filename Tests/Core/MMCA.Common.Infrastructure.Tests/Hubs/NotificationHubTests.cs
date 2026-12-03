using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications.Push;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Hubs;

public sealed class NotificationHubTests
{
    private const string ConnectionId = "connection-1";

    // Channel joins fail closed without an authorizer, so the shape tests run with an allow-all one;
    // the fail-closed test passes registerAuthorizer: false.
    private static (NotificationHub Hub, Mock<IGroupManager> Groups) CreateHub(
        string? channelKeyPattern = null,
        IChannelJoinAuthorizer? joinAuthorizer = null,
        bool registerAuthorizer = true,
        ILogger<NotificationHub>? logger = null)
    {
        joinAuthorizer ??= registerAuthorizer ? new StubChannelJoinAuthorizer(allow: true) : null;
        PushNotificationSettings settings = channelKeyPattern is null
            ? new PushNotificationSettings()
            : new PushNotificationSettings { ChannelKeyPattern = channelKeyPattern };

        var groups = new Mock<IGroupManager>();
        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns(ConnectionId);
        context.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
        context.SetupGet(c => c.User).Returns(new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "7")], authenticationType: "TestAuth")));

        var hub = new NotificationHub(Options.Create(settings), logger ?? NullLogger<NotificationHub>.Instance, joinAuthorizer)
        {
            Groups = groups.Object,
            Context = context.Object,
        };

        return (hub, groups);
    }

    // ── Channel entitlement (SEC-Common-18) ──
    [Fact]
    public async Task JoinChannelAsync_WhenTheAuthorizerRefuses_DoesNotJoinTheGroup()
    {
        var authorizer = new StubChannelJoinAuthorizer(allow: false);
        var (hub, groups) = CreateHub(joinAuthorizer: authorizer);

        Func<Task> join = () => hub.JoinChannelAsync("event:42");

        await join.Should().ThrowAsync<HubException>(
            "a well-formed key is a shape, not an entitlement: a caller who is not on the event must "
            + "not receive everything published to it");
        groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        authorizer.SeenChannelKey.Should().Be("event:42");
    }

    [Fact]
    public async Task JoinChannelAsync_WhenTheAuthorizerAllows_JoinsTheGroup()
    {
        var (hub, groups) = CreateHub(joinAuthorizer: new StubChannelJoinAuthorizer(allow: true));

        await hub.JoinChannelAsync("event:42");

        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, "event:42", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task JoinChannelAsync_WithNoAuthorizerRegistered_RefusesTheJoinAndLogs()
    {
        var logger = new Mock<ILogger<NotificationHub>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var (hub, groups) = CreateHub(registerAuthorizer: false, logger: logger.Object);

        Func<Task> join = () => hub.JoinChannelAsync("event:42");

        await join.Should().ThrowAsync<HubException>(
            "a channel join fails closed: with no entitlement check a well-formed key would admit any "
            + "authenticated caller");
        groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task LeaveChannelAsync_WithNoAuthorizerRegistered_StillLeaves()
    {
        var (hub, groups) = CreateHub(registerAuthorizer: false);

        await hub.LeaveChannelAsync("event:42");

        groups.Verify(
            g => g.RemoveFromGroupAsync(ConnectionId, "event:42", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private sealed class StubChannelJoinAuthorizer(bool allow) : IChannelJoinAuthorizer
    {
        public string? SeenChannelKey { get; private set; }

        public ValueTask<bool> CanJoinAsync(
            ClaimsPrincipal? user,
            string channelKey,
            CancellationToken cancellationToken = default)
        {
            SeenChannelKey = channelKey;
            return ValueTask.FromResult(allow);
        }
    }

    // ── Method-name constants ──
    [Fact]
    public void ReceiveNotificationMethod_HasExpectedValue() =>
        NotificationHub.ReceiveNotificationMethod.Should().Be("ReceiveNotification");

    [Fact]
    public void ReceiveChannelEventMethod_HasExpectedValue() =>
        NotificationHub.ReceiveChannelEventMethod.Should().Be("ReceiveChannelEvent");

    [Fact]
    public void JoinChannelMethod_HasExpectedValue() =>
        NotificationHub.JoinChannelMethod.Should().Be("JoinChannel");

    [Fact]
    public void LeaveChannelMethod_HasExpectedValue() =>
        NotificationHub.LeaveChannelMethod.Should().Be("LeaveChannel");

    // ── Type shape ──
    [Fact]
    public void NotificationHub_HasAuthorizeAttribute()
    {
        var attribute = typeof(NotificationHub)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false);

        attribute.Should().ContainSingle();
    }

    [Fact]
    public void NotificationHub_InheritsFromHub() =>
        typeof(NotificationHub).Should().BeDerivedFrom<Microsoft.AspNetCore.SignalR.Hub>();

    [Fact]
    public void NotificationHub_IsSealed() =>
        typeof(NotificationHub).IsSealed.Should().BeTrue();

    // ── JoinChannelAsync ──
    [Theory]
    [InlineData("event:1")]
    [InlineData("session:123")]
    public async Task JoinChannelAsync_WithValidKey_AddsConnectionToGroup(string channelKey)
    {
        (NotificationHub hub, Mock<IGroupManager> groups) = CreateHub();

        await hub.JoinChannelAsync(channelKey);

        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, channelKey, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bogus")]
    [InlineData("event:")]
    [InlineData("event:abc")]
    [InlineData("EVENT:1")]
    [InlineData("event:1;extra")]
    public async Task JoinChannelAsync_WithInvalidKey_ThrowsHubException(string channelKey)
    {
        (NotificationHub hub, Mock<IGroupManager> groups) = CreateHub();

        var act = () => hub.JoinChannelAsync(channelKey);

        await act.Should().ThrowAsync<HubException>();
        groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── LeaveChannelAsync ──
    [Fact]
    public async Task LeaveChannelAsync_WithValidKey_RemovesConnectionFromGroup()
    {
        (NotificationHub hub, Mock<IGroupManager> groups) = CreateHub();

        await hub.LeaveChannelAsync("event:1");

        groups.Verify(
            g => g.RemoveFromGroupAsync(ConnectionId, "event:1", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LeaveChannelAsync_WithInvalidKey_ThrowsHubException()
    {
        (NotificationHub hub, Mock<IGroupManager> groups) = CreateHub();

        var act = () => hub.LeaveChannelAsync("not-a-channel");

        await act.Should().ThrowAsync<HubException>();
        groups.Verify(
            g => g.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Configured pattern ──
    [Fact]
    public async Task JoinChannelAsync_WithCustomPattern_UsesConfiguredPattern()
    {
        (NotificationHub hub, Mock<IGroupManager> groups) = CreateHub("^room:[a-z]+$");

        await hub.JoinChannelAsync("room:main");
        var act = () => hub.JoinChannelAsync("event:1");

        await act.Should().ThrowAsync<HubException>();
        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, "room:main", It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
