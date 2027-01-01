using System.Security.Claims;
using AwesomeAssertions;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.API.Tests.Middleware.SoftDeletedUsers;

/// <summary>
/// The deleted-or-locked marker under multi-tenancy: it blocks the account it was written for on every
/// service, and nobody else who has the same id in another tenant's database.
/// </summary>
public sealed class SoftDeletedUserTenantTests
{
    [Theory]
    [InlineData(TenantMarkerHost.Acme, TenantMarkerHost.Globex)]
    [InlineData(TenantMarkerHost.Initech, TenantMarkerHost.Globex)]
    [InlineData(TenantMarkerHost.Acme, TenantMarkerHost.Initech)]
    public async Task ALock_DoesNotBlockTheSameIdInAnotherDatabase(string locked, string other)
    {
        await using var host = new TenantMarkerHost();
        var token = await host.SignInAsync(other);

        await host.LockAsync(locked);

        (await host.OtherServiceAllowsAsync(token)).Should().BeTrue();
        (await host.IdentityAllowsAsync(other, token)).Should().BeTrue();
    }

    [Theory]
    [InlineData(TenantMarkerHost.Acme, TenantMarkerHost.Globex)]
    [InlineData(TenantMarkerHost.Initech, TenantMarkerHost.Globex)]
    [InlineData(TenantMarkerHost.Acme, TenantMarkerHost.Initech)]
    public async Task AnUnlock_DoesNotLetTheSameIdInAnotherDatabaseBackIn(string unlocked, string other)
    {
        await using var host = new TenantMarkerHost();
        var token = await host.SignInAsync(other);
        await host.LockAsync(other);

        await host.UnlockAsync(unlocked);

        (await host.OtherServiceAllowsAsync(token)).Should().BeFalse();
        (await host.IdentityAllowsAsync(other, token)).Should().BeFalse();
    }

    [Theory]
    [InlineData(TenantMarkerHost.Acme)]
    [InlineData(TenantMarkerHost.Initech)]
    public async Task ALock_BlocksEveryTokenOfTheAccount_UntilTheUnlock(string tenant)
    {
        await using var host = new TenantMarkerHost();
        Claim[][] tokens = [await host.SignInAsync(tenant), await host.ViewAsAsync(tenant), await host.MachineTokenAsync(tenant)];
        tokens.Should().AllSatisfy(token => token.Should().Contain(claim => claim.Type == "tenant_id" && claim.Value == tenant));

        await host.LockAsync(tenant);
        foreach (var token in tokens)
        {
            (await host.OtherServiceAllowsAsync(token)).Should().BeFalse();
            (await host.IdentityAllowsAsync(tenant, token)).Should().BeFalse();
        }

        await host.UnlockAsync(tenant);
        foreach (var token in tokens)
        {
            (await host.OtherServiceAllowsAsync(token)).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(TenantMarkerHost.Acme)]
    [InlineData(TenantMarkerHost.Initech)]
    public async Task ARevokedMachineClient_IsBlockedOnEveryService(string tenant)
    {
        await using var host = new TenantMarkerHost();
        var token = await host.MachineTokenAsync(tenant);

        await host.RevokeMachineClientAsync(tenant);

        (await host.OtherServiceAllowsAsync(token)).Should().BeFalse();
    }

    // One account used in two tenants is one person: the marker must not name either tenant.
    [Fact]
    public async Task ALock_InTheSharedDatabase_BlocksTheAccountInEveryTenantThatSharesIt()
    {
        await using var host = new TenantMarkerHost();
        var token = await host.SignInAsync(TenantMarkerHost.Hooli);

        await host.LockAsync(TenantMarkerHost.Initech);

        (await host.OtherServiceAllowsAsync(token)).Should().BeFalse();
    }

    [Fact]
    public async Task ALock_ByAJobWithoutATenant_BlocksAnAccountOfTheSharedDatabase()
    {
        await using var host = new TenantMarkerHost();
        var token = await host.SignInAsync(TenantMarkerHost.Initech);

        await host.LockAsync(tenant: null);

        (await host.OtherServiceAllowsAsync(token)).Should().BeFalse();
    }

    // A token from before the upgrade, or one an app mints itself, does not say where its account is.
    [Fact]
    public async Task ALock_BlocksATokenThatNamesOnlyItsTenant()
    {
        await using var host = new TenantMarkerHost();
        Claim[] token = [new("tenant_id", TenantMarkerHost.Acme)];

        await host.LockAsync(TenantMarkerHost.Acme);

        (await host.OtherServiceAllowsAsync(token)).Should().BeFalse();
    }

    [Fact]
    public async Task ALock_BlocksATokenWithoutATenant_WhereTheRequestHasOne()
    {
        await using var host = new TenantMarkerHost();

        await host.LockAsync(TenantMarkerHost.Acme);

        (await host.IdentityAllowsAsync(TenantMarkerHost.Acme, [])).Should().BeFalse();
    }

    [Fact]
    public async Task ADeletionIdentityFindsInTheDatabase_BlocksThatAccountOnly_OnTheOtherServices()
    {
        await using var host = new TenantMarkerHost();
        var deleted = await host.SignInAsync(TenantMarkerHost.Acme);
        var other = await host.SignInAsync(TenantMarkerHost.Globex);
        host.AccountIsDeletedInTheDatabase();

        (await host.IdentityAllowsAsync(TenantMarkerHost.Acme, deleted)).Should().BeFalse();

        (await host.OtherServiceAllowsAsync(deleted)).Should().BeFalse();
        (await host.OtherServiceAllowsAsync(other)).Should().BeTrue();
    }

    [Theory]
    [InlineData(TenantMarkerHost.Acme, TenantMarkerHost.Acme)]
    [InlineData(TenantMarkerHost.Initech, null)]
    public async Task OnlyATokenOfATenantsOwnAccountsDatabase_SaysSo(string tenant, string? expected)
    {
        await using var host = new TenantMarkerHost();

        var token = await host.SignInAsync(tenant);

        token.SingleOrDefault(claim => claim.Type == AuthClaimTypes.AccountTenant)?.Value.Should().Be(expected);
        token.Count(claim => claim.Type == AuthClaimTypes.AccountTenant).Should().Be(expected is null ? 0 : 1);
    }
}
