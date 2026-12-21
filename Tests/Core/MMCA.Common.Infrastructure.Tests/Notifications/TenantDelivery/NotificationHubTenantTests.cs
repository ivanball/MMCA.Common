using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;

namespace MMCA.Common.Infrastructure.Tests.Notifications.TenantDelivery;

/// <summary>
/// Item 12, the hub half: a broadcast stays in its tenant (the hub puts each tenant connection in
/// that tenant's group, and the sender broadcasts to exactly that group), and the per-user connection
/// cap counts per tenant and user. The group the sender targets is compared with the group captured
/// from the hub, never with a literal name.
/// </summary>
public sealed class NotificationHubTenantTests
{
    [Fact]
    public async Task Broadcast_FromATenantScope_GoesToExactlyTheGroupTheHubPutThatTenantsConnectionsIn_NotToEveryone()
    {
        await using var acme = new TenantDeliveryHarness(sendingTenant: "acme");
        var userId = UniqueUserId();

        var (acmeHub, acmeGroups, acmeConnection) = acme.CreateHubConnection(userId, "acme");
        var (globexHub, globexGroups, globexConnection) = acme.CreateHubConnection(userId, "globex");
        await acmeHub.OnConnectedAsync();
        await globexHub.OnConnectedAsync();

        await acme.CreateSender().BroadcastAsync("Title", "Body");

        var acmeGroup = TenantDeliveryHarness.GroupsJoined(acmeGroups, acmeConnection)
            .Should().ContainSingle("a connection with a tenant joins that tenant's group on connect").Subject;
        var globexGroup = TenantDeliveryHarness.GroupsJoined(globexGroups, globexConnection)
            .Should().ContainSingle().Subject;

        acmeGroup.Should().NotBe(globexGroup, "two tenants never share a broadcast group");
        acme.TargetedGroups().Should().Equal([acmeGroup], "an acme broadcast reaches acme's connections only");
        acme.TouchedAll().Should().BeFalse("Clients.All crosses every tenant");

        await acmeHub.OnDisconnectedAsync(exception: null);
        await globexHub.OnDisconnectedAsync(exception: null);
    }

    // PIN (green today): a connection with no tenant claim joins no tenant group.
    [Fact]
    public async Task OnConnectedAsync_WithNoTenantClaim_JoinsNoGroup()
    {
        await using var harness = new TenantDeliveryHarness();
        var (hub, groups, connectionId) = harness.CreateHubConnection(UniqueUserId(), tenantClaim: null);

        await hub.OnConnectedAsync();

        TenantDeliveryHarness.GroupsJoined(groups, connectionId).Should().BeEmpty();

        await hub.OnDisconnectedAsync(exception: null);
    }

    // PIN (green today): a sender whose scope resolved no tenant broadcasts to everyone, as today.
    [Fact]
    public async Task Broadcast_WithNoResolvedTenant_GoesToEveryone()
    {
        await using var harness = new TenantDeliveryHarness(sendingTenant: null);

        await harness.CreateSender().BroadcastAsync("Title", "Body");

        harness.TouchedAll().Should().BeTrue();
        harness.TargetedGroups().Should().BeEmpty();
    }

    [Fact]
    public async Task OnConnectedAsync_AUserAtTheCapInOneTenant_DoesNotRefuseTheSameUserIdInAnotherTenant()
    {
        await using var harness = new TenantDeliveryHarness(maxConnectionsPerUser: 1);
        var userId = UniqueUserId();

        var (acmeHub, _, _) = harness.CreateHubConnection(userId, "acme");
        await acmeHub.OnConnectedAsync();

        var (globexHub, _, _) = harness.CreateHubConnection(userId, "globex");
        Func<Task> connect = () => globexHub.OnConnectedAsync();

        try
        {
            await connect.Should().NotThrowAsync<HubException>(
                "globex's user with the same id is a different account, so acme's user being at the cap is not theirs");
        }
        finally
        {
            await globexHub.OnDisconnectedAsync(exception: null);
            await acmeHub.OnDisconnectedAsync(exception: null);
        }
    }

    // PIN (green today): the cap still holds within one tenant.
    [Fact]
    public async Task OnConnectedAsync_AUserAtTheCap_IsRefusedInTheSameTenant()
    {
        await using var harness = new TenantDeliveryHarness(maxConnectionsPerUser: 1);
        var userId = UniqueUserId();

        var (first, _, _) = harness.CreateHubConnection(userId, "acme");
        await first.OnConnectedAsync();

        var (second, _, _) = harness.CreateHubConnection(userId, "acme");
        Func<Task> connect = () => second.OnConnectedAsync();

        try
        {
            await connect.Should().ThrowAsync<HubException>();
        }
        finally
        {
            await second.OnDisconnectedAsync(exception: null);
            await first.OnDisconnectedAsync(exception: null);
        }
    }

    private static int _lastUserId = 1_900_000_000;

    // The hub's per-user counter is process-wide, so every test takes a user id no other test uses.
    private static string UniqueUserId() =>
        Interlocked.Increment(ref _lastUserId).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
