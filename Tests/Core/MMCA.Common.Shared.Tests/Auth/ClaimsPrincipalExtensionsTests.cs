using System.Security.Claims;
using AwesomeAssertions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Shared.Tests.Auth;

/// <summary>
/// The identity claims every framework reader goes through. The <c>sid</c> reader in particular has
/// to answer null rather than throw for a token that predates the claim, since that is what keeps the
/// claim additive.
/// </summary>
public sealed class ClaimsPrincipalExtensionsTests
{
    [Fact]
    public void FindSessionId_WithTheClaim_ReturnsTheParsedGuid()
    {
        var sessionId = Guid.NewGuid();
        ClaimsPrincipal principal = Principal(new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D")));

        principal.FindSessionId().Should().Be(sessionId);
    }

    [Fact]
    public void FindSessionId_WithoutTheClaim_ReturnsNull()
    {
        ClaimsPrincipal principal = Principal(new Claim(AuthClaimTypes.Subject, "1"));

        principal.FindSessionId().Should().BeNull(
            "a token issued before sid shipped simply has no current-device marker");
    }

    [Fact]
    public void FindSessionId_WithAnUnparsableClaim_ReturnsNull()
    {
        ClaimsPrincipal principal = Principal(new Claim(AuthClaimTypes.SessionId, "not-a-guid"));

        principal.FindSessionId().Should().BeNull("a malformed value must degrade, never throw");
    }

    [Fact]
    public void FindSessionId_OnANullPrincipal_ReturnsNull() =>
        ((ClaimsPrincipal?)null).FindSessionId().Should().BeNull();

    [Fact]
    public void FindSessionId_AcceptsTheUppercaseGuidForm()
    {
        var sessionId = Guid.NewGuid();
        ClaimsPrincipal principal = Principal(
            new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D").ToUpperInvariant()));

        principal.FindSessionId().Should().Be(sessionId);
    }

    [Fact]
    public void FindUserIdValue_ReadsTheRawSubClaim()
    {
        ClaimsPrincipal principal = Principal(new Claim(AuthClaimTypes.Subject, "7"));

        principal.FindUserIdValue().Should().Be("7");
    }

    [Fact]
    public void FindUserIdValue_FallsBackToTheMappedNameIdentifier()
    {
        ClaimsPrincipal principal = Principal(new Claim(ClaimTypes.NameIdentifier, "7"));

        principal.FindUserIdValue().Should().Be(
            "7",
            "the JWT bearer handler maps sub onto NameIdentifier, and readers must not care which shape arrived");
    }

    [Fact]
    public void GetMultiFactorWithheldRoles_ReturnsEveryMarkerInOrder_AndNeverReadsTheRoleClaims()
    {
        ClaimsPrincipal principal = Principal(
            new Claim(ClaimTypes.Role, "Member"),
            new Claim(AuthClaimTypes.MultiFactorWithheldRole, "Admin"),
            new Claim(AuthClaimTypes.MultiFactorWithheldPermission, "orders:manage"),
            new Claim(AuthClaimTypes.MultiFactorWithheldRole, "Auditor"));

        principal.GetMultiFactorWithheldRoles().Should().Equal("Admin", "Auditor");
        principal.HasMultiFactorWithheldRole().Should().BeTrue();
        principal.HasRole("Admin").Should().BeFalse("a withheld role is not held");
    }

    [Fact]
    public void WithheldRoleReaders_WithNoMarker_ReportNone()
    {
        ClaimsPrincipal principal = Principal(
            new Claim(ClaimTypes.Role, "Admin"),
            new Claim(AuthClaimTypes.MultiFactorWithheldPermission, "orders:manage"));

        principal.GetMultiFactorWithheldRoles().Should().BeEmpty();
        principal.HasMultiFactorWithheldRole().Should().BeFalse("only a withheld-role marker counts, not a held role or a permission marker");
    }

    [Fact]
    public void WithheldRoleReaders_OnANullPrincipal_ReportNone()
    {
        ClaimsPrincipal? principal = null;

        principal.GetMultiFactorWithheldRoles().Should().BeEmpty();
        principal.HasMultiFactorWithheldRole().Should().BeFalse();
    }

    // -- IsRoleClaim: the one role-claim predicate --
    [Theory]
    [InlineData(ClaimTypes.Role)]
    [InlineData("role")]
    [InlineData("roles")]
    public void IsRoleClaim_MatchesEverySpellingGetRoleValuesReads(string type) =>
        new Claim(type, "Admin").IsRoleClaim().Should().BeTrue();

    [Fact]
    public void IsRoleClaim_IgnoresOtherClaimsAndNull()
    {
        new Claim("sub", "1").IsRoleClaim().Should().BeFalse();
        ((Claim?)null).IsRoleClaim().Should().BeFalse();
        ((Claim?)null).IsRoleClaim(includeIdentityRoleClaimType: true).Should().BeFalse();
    }

    [Fact]
    public void IsRoleClaim_MatchesTheIdentitysOwnRoleClaimType_OnlyWhenAsked()
    {
        var identity = new ClaimsIdentity([new Claim("app_role", "Admin")], "Test", nameType: null, roleType: "app_role");
        var claim = identity.Claims.Single();

        claim.IsRoleClaim().Should().BeFalse("the default reads the three framework spellings only");
        claim.IsRoleClaim(includeIdentityRoleClaimType: true).Should().BeTrue();
    }

    [Fact]
    public void GetRoleValues_ReadsExactlyTheClaimsIsRoleClaimMatches()
    {
        ClaimsPrincipal principal = Principal(
            new Claim(ClaimTypes.Role, "A"),
            new Claim("role", "B"),
            new Claim("roles", "C"),
            new Claim("scope", "D"));

        principal.GetRoleValues().Should().Equal("A", "B", "C");
    }

    // -- HoldsPermission: the one registry-OR-claim rule every gate shares --
    private static readonly IPermissionRegistry ManagerCanWrite =
        new PermissionRegistryBuilder().Grant("Manager", "orders.write").Build();

    [Fact]
    public void HoldsPermission_ThroughARoleTheRegistryGrants_IsTrue() =>
        Principal(new Claim(ClaimTypes.Role, "Manager"))
            .HoldsPermission(ManagerCanWrite, "orders.write").Should().BeTrue();

    [Fact]
    public void HoldsPermission_ThroughAPermissionClaimAlone_IsTrue() =>
        Principal(new Claim(AuthClaimTypes.Permission, "orders.write"))
            .HoldsPermission(ManagerCanWrite, "orders.write").Should().BeTrue(
                "the claim is how a stored grant reaches a service that does not own the grant table");

    [Fact]
    public void HoldsPermission_WithNoRegistry_DecidesOnTheClaimAlone()
    {
        Principal(new Claim(AuthClaimTypes.Permission, "orders.write"))
            .HoldsPermission(null, "orders.write").Should().BeTrue();
        Principal(new Claim(ClaimTypes.Role, "Manager"))
            .HoldsPermission(null, "orders.write").Should().BeFalse();
    }

    [Fact]
    public void HoldsPermission_WhenNeitherSourceGrantsIt_IsFalse() =>
        Principal(new Claim(ClaimTypes.Role, "Member"), new Claim(AuthClaimTypes.Permission, "orders.read"))
            .HoldsPermission(ManagerCanWrite, "orders.write").Should().BeFalse();

    [Fact]
    public void HoldsPermission_ForAnUnauthenticatedPrincipal_IsFalse()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "Manager"), new Claim(AuthClaimTypes.Permission, "orders.write")]));

        anonymous.HoldsPermission(ManagerCanWrite, "orders.write").Should().BeFalse(
            "an unauthenticated principal holds nothing, whatever claims it carries");
        ((ClaimsPrincipal?)null).HoldsPermission(ManagerCanWrite, "orders.write").Should().BeFalse();
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, authenticationType: "Test"));
}
