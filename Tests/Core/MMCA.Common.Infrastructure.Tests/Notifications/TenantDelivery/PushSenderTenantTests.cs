using AwesomeAssertions;

namespace MMCA.Common.Infrastructure.Tests.Notifications.TenantDelivery;

/// <summary>
/// Item 12: the sender's tenant is the resolved tenant of the scope it runs in, and what it targets
/// must be EXACTLY what the id provider gives a connection of that tenant and user. The two pieces
/// must agree, so every assertion compares the sender's target with the provider's output rather
/// than with a literal key format.
/// </summary>
public sealed class PushSenderTenantTests
{
    [Fact]
    public async Task SendToUserAsync_TargetsTheIdentifierOfThatUsersConnectionInTheSendingTenant_AndNoOtherTenants()
    {
        await using var acme = new TenantDeliveryHarness(sendingTenant: "acme");
        await using var globex = new TenantDeliveryHarness(sendingTenant: "globex");

        await acme.CreateSender().SendToUserAsync(42, "Title", "Body");
        await globex.CreateSender().SendToUserAsync(42, "Title", "Body");

        var acmeTargets = acme.TargetedUsers();
        var globexTargets = globex.TargetedUsers();

        acmeTargets.Should().ContainSingle().Which.Should().Be(acme.IdentifierOf("42", "acme"));
        globexTargets.Should().ContainSingle().Which.Should().Be(globex.IdentifierOf("42", "globex"));
        acmeTargets[0].Should().NotBe(
            globexTargets[0],
            "a message for acme's user 42 must not reach globex's user 42");
    }

    [Fact]
    public async Task SendToUsersAsync_TargetsExactlyTheSendingTenantsIdentifiers_ForEveryBatch()
    {
        await using var acme = new TenantDeliveryHarness(sendingTenant: "acme");
        int[] userIds = [.. Enumerable.Range(1, 150)];

        await acme.CreateSender().SendToUsersAsync(userIds, "Title", "Body");

        var expected = userIds.Select(id => acme.IdentifierOf(id.ToString(System.Globalization.CultureInfo.InvariantCulture), "acme"));
        var otherTenant = userIds.Select(id => acme.IdentifierOf(id.ToString(System.Globalization.CultureInfo.InvariantCulture), "globex"));

        acme.TargetedUsers().Should().BeEquivalentTo(expected);
        acme.TargetedUsers().Should().NotIntersectWith(otherTenant);
    }

    // PIN (green today): a sender whose scope resolved no tenant targets the bare user id, which is
    // what the provider gives a connection with no tenant claim, so a single-tenant host is unchanged.
    [Fact]
    public async Task SendToUserAsync_WithNoResolvedTenant_TargetsTheBareUserId()
    {
        await using var harness = new TenantDeliveryHarness(sendingTenant: null);

        await harness.CreateSender().SendToUserAsync(42, "Title", "Body");
        await harness.CreateSender().SendToUsersAsync([42, 43], "Title", "Body");

        harness.TargetedUsers().Should().Equal(
            harness.IdentifierOf("42", tenantClaim: null),
            harness.IdentifierOf("42", tenantClaim: null),
            harness.IdentifierOf("43", tenantClaim: null));
        harness.TargetedUsers()[0].Should().Be("42");
    }
}
