using AwesomeAssertions;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.Infrastructure.Tests.Auth.CrossTenant;

/// <summary>
/// Failed sign-ins count against the account of one tenant. The same key also protects the second
/// factor and the password change, which pass <c>two-factor:{id}</c> and <c>password-change:{id}</c>
/// in place of an address, so the tests run with both forms.
/// </summary>
public sealed class CrossTenantLockoutTests
{
    private const string Acme = CrossTenantHost.Acme;
    private const string Globex = CrossTenantHost.Globex;
    private const string ClientAddress = "203.0.113.7";

    private static readonly int Limit = new LoginProtectionSettings().MaxFailedAttempts;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("someone@example.com")]
    [InlineData("two-factor:1")]
    public async Task ASuccessInOneTenant_DoesNotClearTheFailuresOfAnother(string account)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases: true);
        await FailAsync(host, Globex, account, Limit - 1);

        await host.ProtectionAsync(Acme, async p =>
        {
            await p.ResetFailedAttemptsAsync(account, ClientAddress, Ct);
            return true;
        });
        await FailAsync(host, Globex, account, 1);

        (await IsLockedAsync(host, Globex, account)).Should().BeTrue("the failure that reaches the limit still locks the account");
    }

    [Theory]
    [InlineData("someone@example.com")]
    [InlineData("two-factor:1")]
    public async Task ALockoutInOneTenant_DoesNotLockAnother(string account)
    {
        await using var host = await CrossTenantHost.StartAsync(ownDatabases: true);

        await FailAsync(host, Acme, account, Limit);

        (await IsLockedAsync(host, Acme, account)).Should().BeTrue();
        (await IsLockedAsync(host, Globex, account)).Should().BeFalse();
    }

    private static async Task FailAsync(CrossTenantHost host, string tenant, string account, int times)
    {
        for (var i = 0; i < times; i++)
        {
            await host.ProtectionAsync(tenant, async p =>
            {
                await p.IncrementFailedAttemptsAsync(account, ClientAddress, Ct);
                return true;
            });
        }
    }

    private static async Task<bool> IsLockedAsync(CrossTenantHost host, string tenant, string account) =>
        (await host.ProtectionAsync(tenant, p => p.CheckLockoutAsync(account, ClientAddress, Ct))).IsFailure;
}
