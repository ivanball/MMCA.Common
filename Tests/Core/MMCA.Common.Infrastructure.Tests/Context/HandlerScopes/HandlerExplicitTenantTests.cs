using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>
/// A handler that works for another tenant, or for all of them. Its plain scope already has the
/// saver's tenant and refuses to change it; <c>CreateTenantScope</c> opens one that starts without it.
/// </summary>
public sealed class HandlerExplicitTenantTests
{
    private static readonly DataSourceKey Source = DataSourceKey.Default(DataSource.Sqlite);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASharedTenantScope_DeclaredAllTenantsInAHandler_ReadsEveryTenantsRows(bool insideAHop)
    {
        await using var host = await HandlerScopeHost.StartAsync();
        foreach (var tenantId in new[] { "acme", "globex" })
        {
            await using var seed = host.NewScope(tenantId);
            await HandlerScopeHost.AddNoteAsync(seed.ServiceProvider, tenantId + " note", Ct);
        }

        List<string> read = [];
        host.Work.Then = async (_, services, ct) =>
        {
            using var everyTenant = services.GetRequiredService<IServiceScopeFactory>()
                .CreateTenantScope(new TenantDataSourceTarget(Source, TenantId: null));
            everyTenant.ServiceProvider.GetRequiredService<ITenantContext>().SetAllTenants();
            read = await HandlerScopeHost.ReadNotesAsync(everyTenant.ServiceProvider, ct);
        };
        await using var hop = host.NewScope(tenantId: null);
        using var origin = insideAHop ? HandlerScopeHost.EnterHop(hop, userId: 7, "acme") : null;
        await using var saver = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        read.Should().Equal("acme note", "globex note");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainScopeInAHandler_RefusesAnotherTenantAndAllTenants(bool insideAHop)
    {
        await using var host = await HandlerScopeHost.StartAsync();
        Exception? widened = null;
        Exception? changed = null;
        host.Work.Then = (_, services, _) =>
        {
            var tenant = services.GetRequiredService<ITenantContext>();
            widened = Record.Exception(tenant.SetAllTenants);
            changed = Record.Exception(() => tenant.SetTenant("globex"));
            return Task.CompletedTask;
        };
        await using var hop = host.NewScope(tenantId: null);
        using var origin = insideAHop ? HandlerScopeHost.EnterHop(hop, userId: 7, "acme") : null;
        await using var saver = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        widened.Should().BeOfType<InvalidOperationException>();
        changed.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task InsideAHop_TheHandlersOfATenantScopeActAsThatScopesUser()
    {
        await using var host = await HandlerScopeHost.StartAsync();
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme");
        using var saver = host.Services.GetRequiredService<IServiceScopeFactory>()
            .CreateTenantScope(new TenantDataSourceTarget(Source, "globex"));
        var savedAs = HandlerWork.Read("saver", saver.ServiceProvider);

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().Be("globex");
        seen.UserId.Should().Be(savedAs.UserId).And.Be(7);
        seen.CorrelationId.Should().Be(savedAs.CorrelationId);
    }
}
