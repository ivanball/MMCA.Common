using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;
using MMCA.Common.Application.Auth.Permissions;
using MMCA.Common.Application.FeatureFlags;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.FeatureFlags;
using MMCA.Common.Shared.FeatureFlags;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>
/// The two caches the framework fills from a scope of its own hold one answer for the whole process,
/// so they are always read from the shared database. Neither table is tenant-owned, but a tenant with
/// its own database routes every read of the source there: loading under a hop's or a dispatch's
/// tenant would hand that tenant's rows (usually none) to every other tenant.
/// </summary>
public sealed class ProcessWideCacheLoadTests
{
    private const string Flag = "HandlerScopes.Shared";
    private const string Role = "Organizer";
    private const string Permission = "events:publish";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FeatureFlagOverrides_FirstReadInsideATenantsHop_AreTheSharedOnes()
    {
        await using var host = await StartAsync();
        await using var hop = host.NewScope(tenantId: null);

        using (HandlerScopeHost.EnterHop(hop, userId: 7, "acme"))
        {
            await ReadFlagsAsync(host);
        }

        (await ReadFlagsAsync(host)).Should().Equal(Flag);
    }

    [Fact]
    public async Task Control_FeatureFlagOverrides_FirstReadInsideATenantsDispatch_AreTheSharedOnes()
    {
        await using var host = await StartAsync();
        host.Work.Then = (_, _, _) => ReadFlagsAsync(host);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        (await ReadFlagsAsync(host)).Should().Equal(Flag);
    }

    [Fact]
    public async Task PermissionGrants_ReloadedInsideATenantsHop_AreTheSharedOnes()
    {
        await using var host = await StartAsync();
        await using var hop = host.NewScope(tenantId: null);

        using (HandlerScopeHost.EnterHop(hop, userId: 7, "acme"))
        {
            await host.Services.GetRequiredService<IPermissionGrantCacheInvalidator>().InvalidateAsync(cancellationToken: Ct);
        }

        host.Services.GetRequiredService<IPermissionGrantCache>().GetPermissions(Role).Should().Equal(Permission);
    }

    [Fact]
    public async Task Control_PermissionGrants_ReloadedInsideATenantsDispatch_AreTheSharedOnes()
    {
        await using var host = await StartAsync();
        host.Work.Then = (_, _, ct) =>
            host.Services.GetRequiredService<IPermissionGrantCacheInvalidator>().InvalidateAsync(cancellationToken: ct);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        host.Work.Seen.Should().ContainSingle();
        host.Services.GetRequiredService<IPermissionGrantCache>().GetPermissions(Role).Should().Equal(Permission);
    }

    private static async Task<List<string>> ReadFlagsAsync(HandlerScopeHost host)
    {
        var overrides = await host.Services.GetRequiredService<IFeatureFlagOverrideSnapshot>().GetAsync(Ct);
        return [.. overrides.Select(o => o.Name)];
    }

    /// <summary>A host where acme has its own database, and one flag and one grant are stored in the shared one.</summary>
    private static async Task<HandlerScopeHost> StartAsync()
    {
        var host = await HandlerScopeHost.StartAsync(tenantWithOwnDatabase: "acme", configure: static (services, configuration) =>
        {
            services.AddFeatureManagement();
            services.AddReloadableFeatureFlags(configuration);
            services.AddStoredPermissionGrants(configuration);
        });

        await using var scope = host.NewScope(tenantId: null);
        DbContext shared = HandlerScopeHost.Context(scope.ServiceProvider);
        shared.Add(FeatureFlagOverride.Create(Flag, FeatureFlagOverrideMode.On, "Stored in the shared database").Value!);
        shared.Add(PermissionGrant.Create(Role, Permission, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Value!);
        await shared.SaveChangesAsync(Ct);
        return host;
    }
}
