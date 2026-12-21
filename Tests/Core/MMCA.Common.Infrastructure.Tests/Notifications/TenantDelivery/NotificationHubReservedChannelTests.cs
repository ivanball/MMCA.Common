using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Notifications.TenantDelivery;

/// <summary>
/// Item 12, round 2: the tenant groups the hub puts connections in are reserved. A channel key is
/// the app's (and the caller's), so without a guard a client of one tenant could join another
/// tenant's broadcast group by naming it as a channel, or leave its own. A key that starts with the
/// tenant group prefix is refused even when the host's <c>ChannelKeyPattern</c> would allow it and the
/// authorizer allows everything. The reserved name is taken from the group the hub actually joins on
/// connect, never from a literal.
/// </summary>
public sealed class NotificationHubReservedChannelTests
{
    // Lets any key through the shape check, so only the reservation can refuse it.
    private const string AnyKeyPattern = "^.+\\z";

    [Fact]
    public async Task JoinChannelAsync_WithAnotherTenantsGroupName_IsRefused_AndCreatesNoMembership()
    {
        await using var harness = new TenantDeliveryHarness(channelKeyPattern: AnyKeyPattern, joinAuthorizer: new AllowAll());
        var acmeGroup = await TenantGroupOfAsync(harness, "acme");

        var (globexHub, globexGroups, globexConnection) = harness.CreateHubConnection("42", "globex");
        await globexHub.OnConnectedAsync();
        var joinedOnConnect = TenantDeliveryHarness.GroupsJoined(globexGroups, globexConnection);

        // Positive control: the pattern and the authorizer admit an ordinary key on this connection.
        await globexHub.JoinChannelAsync("event:42");

        Func<Task> join = () => globexHub.JoinChannelAsync(acmeGroup);

        await join.Should().ThrowAsync<HubException>("a tenant group is not a channel a client may join");
        TenantDeliveryHarness.GroupsJoined(globexGroups, globexConnection).Should().Equal(
            [.. joinedOnConnect, "event:42"],
            "the refused join must create no group membership");

        await globexHub.OnDisconnectedAsync(exception: null);
    }

    [Fact]
    public async Task JoinChannelAsync_WithAnyKeyUnderTheTenantGroupPrefix_IsRefused()
    {
        await using var harness = new TenantDeliveryHarness(channelKeyPattern: AnyKeyPattern, joinAuthorizer: new AllowAll());
        var acmeGroup = await TenantGroupOfAsync(harness, "acme");

        // The prefix is the captured group name less the tenant id it was built for.
        acmeGroup.Should().EndWith("acme", "the tenant group name carries the tenant it is for");
        var prefixedKey = acmeGroup[..^"acme".Length] + "not-a-real-tenant";

        var (hub, groups, connectionId) = harness.CreateHubConnection("43", tenantClaim: null);
        await hub.OnConnectedAsync();

        Func<Task> join = () => hub.JoinChannelAsync(prefixedKey);

        await join.Should().ThrowAsync<HubException>();
        TenantDeliveryHarness.GroupsJoined(groups, connectionId).Should().BeEmpty();

        await hub.OnDisconnectedAsync(exception: null);
    }

    [Fact]
    public async Task LeaveChannelAsync_WithTheConnectionsOwnTenantGroup_IsRefused_AndLeavesNoGroup()
    {
        await using var harness = new TenantDeliveryHarness(channelKeyPattern: AnyKeyPattern, joinAuthorizer: new AllowAll());

        var (hub, groups, connectionId) = harness.CreateHubConnection("44", "acme");
        await hub.OnConnectedAsync();
        var ownGroup = TenantDeliveryHarness.GroupsJoined(groups, connectionId).Should().ContainSingle().Subject;

        Func<Task> leave = () => hub.LeaveChannelAsync(ownGroup);

        await leave.Should().ThrowAsync<HubException>("leaving the tenant group would cut the connection off its tenant's broadcasts");
        groups.Verify(
            g => g.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

        await hub.OnDisconnectedAsync(exception: null);
    }

    /// <summary>Connects a throwaway connection of <paramref name="tenantId"/> and returns the one group the hub put it in.</summary>
    private static async Task<string> TenantGroupOfAsync(TenantDeliveryHarness harness, string tenantId)
    {
        var (hub, groups, connectionId) = harness.CreateHubConnection("7", tenantId);
        await hub.OnConnectedAsync();
        var group = TenantDeliveryHarness.GroupsJoined(groups, connectionId).Should().ContainSingle(
            "a connection with a tenant joins that tenant's group on connect").Subject;
        await hub.OnDisconnectedAsync(exception: null);
        return group;
    }

    private sealed class AllowAll : IChannelJoinAuthorizer
    {
        public ValueTask<bool> CanJoinAsync(ClaimsPrincipal? user, string channelKey, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(true);
    }
}
