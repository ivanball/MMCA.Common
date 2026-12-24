using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>
/// A domain event handled in the process that raised it: the scope the handler opens from the root
/// factory runs under the tenant and the correlation id of the scope that saved, with and without
/// the outbox, and never under more than that scope had.
/// </summary>
public sealed class DomainEventHandlerScopeTests
{
    private static readonly DataSourceKey Source = DataSourceKey.Default(DataSource.Sqlite);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerScope_HasTheTenantAndTheCorrelationIdOfTheScopeThatSaved(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await using var request = host.NewScope("acme", "corr-1");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().Be("acme", "the handler acts for the tenant whose save raised the event");
        seen.CorrelationId.Should().Be("corr-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerScope_OfASaveInsideATransaction_HasTheSaversTenantAfterTheCommit(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await using var request = host.NewScope("acme", "corr-1");

        await HandlerScopeHost.InTransactionAsync(request.ServiceProvider, async ct =>
        {
            await HandlerScopeHost.RaiseAsync(request.ServiceProvider, ct, "one");
            host.Work.Seen.Should().BeEmpty("the dispatch waits for the commit");
        });

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().Be("acme", "a deferred dispatch belongs to the same saver");
        seen.CorrelationId.Should().Be("corr-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerScope_OfAnEventAfterAFailedOne_StillHasTheSaversTenant(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        host.Work.Then = (step, _, _) => step == "fails" ? throw new InvalidOperationException("handler failed") : Task.CompletedTask;
        await using var request = host.NewScope("acme", "corr-1");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "fails", "next");

        host.Work.Seen.Select(s => (s.Step, s.TenantId, s.CorrelationId)).Should().Equal(
            ("fails", "acme", "corr-1"),
            ("next", "acme", "corr-1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerScope_ReadsTheSaversTenantRows_AndNoOtherTenants(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await SeedNotesAsync(host);
        List<string>? read = null;
        host.Work.Then = async (_, services, ct) => read = await HandlerScopeHost.ReadNotesAsync(services, ct);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        read.Should().Equal("acme note");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerScope_WritesRowsOfTheSaversTenant(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await SeedNotesAsync(host);
        host.Work.Then = (_, services, ct) => HandlerScopeHost.AddNoteAsync(services, "from the handler", ct);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        (await host.NotesOfAsync("acme")).Should().Equal("acme note", "from the handler");
        (await host.NotesOfAsync("globex")).Should().Equal("globex note");
    }

    [Fact]
    public async Task HandlerScope_OfATenantWithItsOwnDatabase_WorksInThatDatabase()
    {
        await using var host = await HandlerScopeHost.StartAsync(tenantWithOwnDatabase: "acme");
        host.Work.Then = (_, services, ct) => HandlerScopeHost.AddNoteAsync(services, "from the handler", ct);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        (await host.NotesOfAsync("acme")).Should().Equal("from the handler");
    }

    [Fact]
    public async Task HandlerScope_OfAnEventRaisedByAHandler_HasTheSameTenant()
    {
        await using var host = await HandlerScopeHost.StartAsync();
        host.Work.Then = (step, services, ct) =>
            step == "first" ? HandlerScopeHost.RaiseAsync(services, ct, "second") : Task.CompletedTask;
        await using var request = host.NewScope("acme", "corr-1");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "first");

        host.Work.Seen.Select(s => (s.Step, s.TenantId, s.CorrelationId)).Should().Equal(
            ("first", "acme", "corr-1"),
            ("second", "acme", "corr-1"));
    }

    [Fact]
    public async Task HandlerScope_WithTenancyOff_HasNoTenant_AndTheSaversCorrelationId()
    {
        await using var host = await HandlerScopeHost.StartAsync(tenancy: false);
        await using var request = host.NewScope(tenantId: null, "corr-1");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().BeNull();
        seen.CorrelationId.Should().Be("corr-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Control_HandlerScope_OfASaverWithNoTenant_IsUnresolved(bool allTenants)
    {
        await using var host = await HandlerScopeHost.StartAsync();
        await using var system = host.NewScope(tenantId: null);
        if (allTenants)
        {
            system.ServiceProvider.GetRequiredService<ITenantContext>().SetAllTenants();
        }

        await HandlerScopeHost.RaiseAsync(system.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().BeNull();
        seen.IsAllTenants.Should().BeFalse("the right to see every tenant is declared per scope, never inherited");
    }

    [Fact]
    public async Task Control_CreateTenantScopeInAHandler_GetsItsOwnTenant()
    {
        await using var host = await HandlerScopeHost.StartAsync();
        List<string?> explicitTenants = [];
        host.Work.Then = (_, services, _) =>
        {
            var factory = services.GetRequiredService<IServiceScopeFactory>();
            using var globex = factory.CreateTenantScope(new TenantDataSourceTarget(Source, "globex"));
            using var shared = factory.CreateTenantScope(new TenantDataSourceTarget(Source, TenantId: null));
            explicitTenants.Add(globex.ServiceProvider.GetRequiredService<ITenantContext>().TenantId);
            explicitTenants.Add(shared.ServiceProvider.GetRequiredService<ITenantContext>().TenantId);
            return Task.CompletedTask;
        };
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        explicitTenants.Should().Equal("globex", null);
    }

    private static async Task SeedNotesAsync(HandlerScopeHost host)
    {
        foreach (var tenantId in new[] { "acme", "globex" })
        {
            await using var scope = host.NewScope(tenantId);
            await HandlerScopeHost.AddNoteAsync(scope.ServiceProvider, tenantId + " note", Ct);
        }
    }
}
