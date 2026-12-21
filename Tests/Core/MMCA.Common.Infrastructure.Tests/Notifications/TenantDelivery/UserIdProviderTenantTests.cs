using AwesomeAssertions;

namespace MMCA.Common.Infrastructure.Tests.Notifications.TenantDelivery;

/// <summary>
/// Item 12: a live connection is addressed by its tenant AND its user. With a database per tenant
/// the user ids repeat, so an identifier built from the user id alone routes a message meant for one
/// tenant's user N to every tenant's user N. The connection's tenant is the tenant claim on its
/// principal, under the configured claim type.
/// </summary>
public sealed class UserIdProviderTenantTests
{
    [Fact]
    public async Task GetUserId_TheSameUserInTwoTenants_GetsTwoDifferentIdentifiers_NeitherTheBareId()
    {
        await using var harness = new TenantDeliveryHarness();

        var inAcme = harness.IdentifierOf("42", "acme");
        var inGlobex = harness.IdentifierOf("42", "globex");

        inAcme.Should().NotBeNullOrEmpty();
        inGlobex.Should().NotBeNullOrEmpty();
        inAcme.Should().NotBe(inGlobex, "user 42 of acme and user 42 of globex are two different people");
        inAcme.Should().NotBe("42", "the bare user id is what every tenant's user 42 shares");
        inGlobex.Should().NotBe("42");
    }

    // PIN (green today): a connection with no tenant claim keeps exactly today's identifier, so a
    // single-tenant host is unchanged.
    [Fact]
    public async Task GetUserId_WithNoTenantClaim_IsTheBareUserId()
    {
        await using var harness = new TenantDeliveryHarness();

        harness.IdentifierOf("42", tenantClaim: null).Should().Be("42");
    }

    [Fact]
    public async Task GetUserId_ReadsTheTenantFromTheConfiguredClaimType()
    {
        await using var harness = new TenantDeliveryHarness(claimType: "org");

        var inAcme = harness.IdentifierOf("42", "acme", claimType: "org");
        var inGlobex = harness.IdentifierOf("42", "globex", claimType: "org");

        inAcme.Should().NotBe(inGlobex, "Tenancy:ClaimType names the claim the tenant travels in");
        inAcme.Should().NotBe("42");
    }
}
