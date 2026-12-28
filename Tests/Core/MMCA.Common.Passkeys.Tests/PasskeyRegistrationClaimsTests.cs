using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Passkeys;

namespace MMCA.Common.Passkeys.Tests;

/// <summary>
/// The account a registration names to the browser (<c>user.name</c> and <c>user.displayName</c>, what
/// the passkey picker shows) comes from the caller's claims: a blank claim is skipped, so the raw
/// spelling and then the user id stand in for it.
/// </summary>
public sealed class PasskeyRegistrationClaimsTests
{
    private const int UserId = 7;
    private const string Blank = " ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABlankMappedClaim_FallsBackToTheRawOne() =>
        (await DescribedAccountAsync(
            new Claim(ClaimTypes.Email, Blank),
            new Claim("email", "ada@example.com"),
            new Claim(ClaimTypes.Name, Blank),
            new Claim("name", "Ada Lovelace")))
        .Should().Be(("ada@example.com", "Ada Lovelace"));

    [Fact]
    public async Task TheMappedClaims_WinOverTheRawOnes() =>
        (await DescribedAccountAsync(
            new Claim("email", "raw@example.com"),
            new Claim(ClaimTypes.Email, "ada@example.com"),
            new Claim("name", "Raw"),
            new Claim(ClaimTypes.Name, "Ada Lovelace")))
        .Should().Be(("ada@example.com", "Ada Lovelace"));

    [Fact]
    public async Task TheDisplayName_IsAlsoReadFromUniqueName() =>
        (await DescribedAccountAsync(
            new Claim("email", "ada@example.com"),
            new Claim("unique_name", "Ada Lovelace")))
        .Should().Be(("ada@example.com", "Ada Lovelace"));

    [Fact]
    public async Task WithBlankNamesOnly_TheDisplayNameIsTheEmail() =>
        (await DescribedAccountAsync(
            new Claim("email", "ada@example.com"),
            new Claim(ClaimTypes.Name, Blank),
            new Claim("name", Blank)))
        .Should().Be(("ada@example.com", "ada@example.com"));

    [Fact]
    public async Task WithBlankEmailsOnly_TheAccountIsNamedByItsId() =>
        (await DescribedAccountAsync(
            new Claim(ClaimTypes.Email, Blank),
            new Claim("email", Blank)))
        .Should().Be(("7", "7"));

    private static async Task<(string? Name, string? DisplayName)> DescribedAccountAsync(params Claim[] claims)
    {
        await using var host = await PasskeyTestHost.StartAsync();
        host.Users.Add(UserId);
        var now = host.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(claims:
        [
            new Claim(AuthClaimTypes.Subject, UserId.ToString(CultureInfo.InvariantCulture)),
            new Claim("iat", now),
            new Claim(AuthClaimTypes.AuthTime, now),
            .. claims,
        ]));

        using var client = host.BearerClient(token);
        using var response = await client.PostAsync(new Uri("/auth/passkeys/register/options", UriKind.Relative), content: null, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var options = await response.Content.ReadFromJsonAsync<PasskeyOptionsResponse>(Ct);
        var user = options!.Options.GetProperty("user");
        return (user.GetProperty("name").GetString(), user.GetProperty("displayName").GetString());
    }
}
