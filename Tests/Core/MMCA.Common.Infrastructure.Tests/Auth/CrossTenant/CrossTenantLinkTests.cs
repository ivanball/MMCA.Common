using AwesomeAssertions;

namespace MMCA.Common.Infrastructure.Tests.Auth.CrossTenant;

/// <summary>
/// A link mailed by one tenant works only in that tenant. With a database per tenant both accounts of
/// each test have id 1, which is what made a reset link of one tenant change a password in another.
/// </summary>
public sealed class CrossTenantLinkTests
{
    private const string Acme = CrossTenantHost.Acme;
    private const string Globex = CrossTenantHost.Globex;
    private const string AcmeEmail = "someone@acme.example";
    private const string GlobexEmail = "someone-else@globex.example";
    private const string NewPassword = "Second-Password2!";

    // ── Password reset ──
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetLink_InItsOwnTenant_ChangesThePassword(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        var id = await host.AddUserAsync(Globex, GlobexEmail, confirmed: true);
        var token = await host.IssueResetAsync(Globex, GlobexEmail, id);

        var result = await host.ResetAsync(Globex, GlobexEmail, token, NewPassword);

        result.IsSuccess.Should().BeTrue();
        (await host.PasswordIsAsync(Globex, GlobexEmail, NewPassword)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetLink_InAnotherTenant_IsRefusedAndStaysUsableInItsOwn(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        var acmeId = await host.AddUserAsync(Acme, AcmeEmail, confirmed: true);
        var globexId = await host.AddUserAsync(Globex, GlobexEmail, confirmed: true);
        (acmeId == globexId).Should().Be(ownDatabases, "ids repeat exactly when each tenant has its own database");
        var token = await host.IssueResetAsync(Acme, AcmeEmail, acmeId);

        var result = await host.ResetAsync(Globex, AcmeEmail, token, NewPassword);

        result.IsFailure.Should().BeTrue();
        (await host.PasswordIsAsync(Globex, GlobexEmail, NewPassword)).Should().BeFalse("the link was never that account's");
        (await host.ResetAsync(Acme, AcmeEmail, token, NewPassword)).IsSuccess.Should().BeTrue("another tenant cannot spend the token");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetLink_StaysUsable_WhenTheSameAddressAsksInAnotherTenant(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        var acmeId = await host.AddUserAsync(Acme, AcmeEmail, confirmed: true);
        var globexId = await host.AddUserAsync(Globex, AcmeEmail, confirmed: true);
        var acmeToken = await host.IssueResetAsync(Acme, AcmeEmail, acmeId);
        await host.IssueResetAsync(Globex, AcmeEmail, globexId);

        (await host.ResetAsync(Acme, AcmeEmail, acmeToken, NewPassword)).IsSuccess.Should().BeTrue();
        (await host.PasswordIsAsync(Globex, AcmeEmail, NewPassword)).Should().BeFalse();
    }

    // ── Email confirmation ──
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationLink_InItsOwnTenant_ClaimsTheAccount(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        var id = await host.AddUserAsync(Globex, GlobexEmail, confirmed: false);
        var token = await host.IssueConfirmationAsync(Globex, GlobexEmail, id);

        (await host.ConfirmAsync(Globex, GlobexEmail, token, NewPassword)).IsSuccess.Should().BeTrue();
        (await host.PasswordIsAsync(Globex, GlobexEmail, NewPassword)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationLink_InAnotherTenant_ClaimsNothingThere(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        var acmeId = await host.AddUserAsync(Acme, AcmeEmail, confirmed: false);
        await host.AddUserAsync(Globex, GlobexEmail, confirmed: false);
        var token = await host.IssueConfirmationAsync(Acme, AcmeEmail, acmeId);

        (await host.ConfirmAsync(Globex, AcmeEmail, token, NewPassword)).IsFailure.Should().BeTrue();
        (await host.PasswordIsAsync(Globex, GlobexEmail, NewPassword)).Should().BeFalse();
        (await host.ConfirmAsync(Acme, AcmeEmail, token, NewPassword)).IsSuccess.Should().BeTrue();
    }

    // ── Sign-in links and invitations ──
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInLink_InItsOwnTenant_SignsIn(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        var id = await host.AddUserAsync(Globex, GlobexEmail, confirmed: true);
        var token = await host.IssueSignInLinkAsync(Globex, GlobexEmail);

        (await host.RedeemAsync(Globex, GlobexEmail, token)).IsSuccess.Should().BeTrue();
        host.SignedIn.Should().Equal(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInLink_InAnotherTenant_DoesNotSignTheSameAddressIn(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        await host.AddUserAsync(Acme, AcmeEmail, confirmed: true);
        await host.AddUserAsync(Globex, AcmeEmail, confirmed: true);
        var token = await host.IssueSignInLinkAsync(Acme, AcmeEmail);

        (await host.RedeemAsync(Globex, AcmeEmail, token)).IsFailure.Should().BeTrue();
        host.SignedIn.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invitation_InAnotherTenant_CreatesNoAccount(bool ownDatabases)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases);
        await host.AddUserAsync(Globex, GlobexEmail, confirmed: true);
        var token = await host.IssueInviteAsync(Acme, AcmeEmail);

        (await host.RedeemAsync(Globex, AcmeEmail, token)).IsFailure.Should().BeTrue();
        (await host.EmailsAsync(Globex)).Should().Equal(GlobexEmail);

        (await host.RedeemAsync(Acme, AcmeEmail, token)).IsSuccess.Should().BeTrue();
        (await host.EmailsAsync(Acme)).Should().Equal(AcmeEmail);
    }
}
