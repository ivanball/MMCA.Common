using System.Security.Claims;
using AwesomeAssertions;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Shared.Tests.Auth;

/// <summary>
/// <see cref="ClaimsPrincipalExtensions.FindEmail"/> and <see cref="ClaimsPrincipalExtensions.FindDisplayName"/>:
/// the mapped spelling wins over the raw one wherever each stands in the token, and a blank value is
/// skipped instead of returned.
/// </summary>
public sealed class EmailAndDisplayNameClaimsTests
{
    private const string UniqueName = "unique_name";

    // == Email ==
    [Fact]
    public void FindEmail_ReadsTheMappedClaim_BeforeTheRawOne() =>
        Principal(("email", "raw@example.com"), (ClaimTypes.Email, "mapped@example.com"))
            .FindEmail().Should().Be("mapped@example.com");

    [Fact]
    public void FindEmail_WithTheRawClaimOnly_ReadsIt() =>
        Principal(("email", "raw@example.com")).FindEmail().Should().Be("raw@example.com");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void FindEmail_WithABlankMappedClaim_ReadsTheRawOne(string blank) =>
        Principal((ClaimTypes.Email, blank), ("email", "raw@example.com"))
            .FindEmail().Should().Be("raw@example.com");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void FindEmail_WithBlankClaimsOnly_IsNull(string blank) =>
        Principal((ClaimTypes.Email, blank), ("email", blank)).FindEmail().Should().BeNull();

    [Fact]
    public void FindEmail_WithoutAnEmailClaim_IsNull() =>
        Principal((ClaimTypes.Name, "Ada Lovelace")).FindEmail().Should().BeNull();

    // == Display name ==
    [Fact]
    public void FindDisplayName_ReadsMapped_ThenName_ThenUniqueName()
    {
        var mapped = (ClaimTypes.Name, "Mapped");
        var name = ("name", "Raw");
        var uniqueName = (UniqueName, "Unique");

        Principal(uniqueName, name, mapped).FindDisplayName().Should().Be("Mapped");
        Principal(uniqueName, name).FindDisplayName().Should().Be("Raw");
        Principal(uniqueName).FindDisplayName().Should().Be("Unique");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void FindDisplayName_SkipsEachBlankClaim(string blank)
    {
        Principal((ClaimTypes.Name, blank), ("name", "Raw"), (UniqueName, "Unique")).FindDisplayName().Should().Be("Raw");
        Principal((ClaimTypes.Name, blank), ("name", blank), (UniqueName, "Unique")).FindDisplayName().Should().Be("Unique");
        Principal((ClaimTypes.Name, blank), ("name", blank), (UniqueName, blank)).FindDisplayName().Should().BeNull();
    }

    [Fact]
    public void FindDisplayName_WithoutANameClaim_IsNull() =>
        Principal((ClaimTypes.Email, "ada@example.com")).FindDisplayName().Should().BeNull();

    // == No principal ==
    [Fact]
    public void ANullPrincipal_HasNeither()
    {
        ClaimsPrincipal? nobody = null;

        nobody.FindEmail().Should().BeNull();
        nobody.FindDisplayName().Should().BeNull();
    }

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(claim => new Claim(claim.Type, claim.Value)), "Bearer"));
}
