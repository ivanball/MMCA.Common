using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>A local event whose handler opens its own scope.</summary>
public sealed record class TicketOpened(string Step) : BaseDomainEvent;

/// <summary>An integration event whose handler sits on the framework's scope-per-call base.</summary>
public sealed record class TicketPublished(string Step) : BaseIntegrationEvent;

/// <summary>An aggregate no tenant owns, so a scope with no tenant can save it and raise its events.</summary>
public sealed class Ticket : AuditableAggregateRootEntity<int>
{
    public void Record(IDomainEvent domainEvent) => AddDomainEvent(domainEvent);
}

/// <summary>A tenant-owned row, under the real query filter and the real write guard.</summary>
public sealed class TenantNote : AuditableBaseEntity<int>, ITenantEntity
{
    /// <summary>Gets or sets the owning tenant; the save interceptor stamps it.</summary>
    public string TenantId { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;
}

/// <summary>Maps the two test entities before the soft-delete and tenant passes, so both filters apply.</summary>
internal sealed class HandlerScopeModelContributor : IModelContributor
{
    public ModelContributorPhase Phase => ModelContributorPhase.BeforeEntityPasses;

    public bool AppliesTo(PhysicalDataSource source) => true;

    public void Configure(ModelBuilder modelBuilder, DataSource engine)
    {
        modelBuilder.Entity<Ticket>().Property(t => t.Id).ValueGeneratedNever();
        modelBuilder.Entity<TenantNote>().Property(n => n.Id).ValueGeneratedNever();
    }
}

/// <summary>What the scope a handler opened answered while the handler ran.</summary>
internal sealed record HandlerScopeView(
    string Step,
    string? TenantId,
    bool IsAllTenants,
    string CorrelationId,
    int? UserId,
    ClaimsPrincipal User);

/// <summary>
/// What the handlers do in the scope they open: record it, then run the test's own step. The
/// handlers are singletons, as the module scan registers them, so this is one too.
/// </summary>
internal sealed class HandlerWork
{
    private readonly ConcurrentQueue<HandlerScopeView> _seen = new();

    /// <summary>Gets or sets what the test does in the handler's scope, after the scope is recorded.</summary>
    public Func<string, IServiceProvider, CancellationToken, Task> Then { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary>Gets the scopes seen so far, in the order the handlers ran.</summary>
    public IReadOnlyList<HandlerScopeView> Seen => [.. _seen];

    public Task RunAsync(string step, IServiceProvider services, CancellationToken cancellationToken)
    {
        _seen.Enqueue(Read(step, services));
        return Then(step, services, cancellationToken);
    }

    /// <summary>Reads the ambient values of one scope.</summary>
    public static HandlerScopeView Read(string step, IServiceProvider services)
    {
        var tenant = services.GetRequiredService<ITenantContext>();
        var user = services.GetRequiredService<ICurrentUserService>();
        return new HandlerScopeView(
            step,
            tenant.TenantId,
            tenant.IsAllTenants,
            services.GetRequiredService<ICorrelationContext>().CorrelationId,
            user.UserId,
            user.User);
    }
}

/// <summary>A singleton domain event handler that opens a scope per call from the root factory.</summary>
internal sealed class TicketOpenedHandler(IServiceScopeFactory scopeFactory, HandlerWork work) : IDomainEventHandler<TicketOpened>
{
    public async Task HandleAsync(TicketOpened domainEvent, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await work.RunAsync(domainEvent.Step, scope.ServiceProvider, cancellationToken);
    }
}

/// <summary>The integration event twin, on the base that opens the scope.</summary>
internal sealed class TicketPublishedHandler(IServiceScopeFactory scopeFactory, HandlerWork work)
    : ScopedIntegrationEventHandlerBase<TicketPublished>(scopeFactory, NullLogger.Instance)
{
    protected override Task HandleScopedAsync(TicketPublished integrationEvent, IServiceProvider services, CancellationToken cancellationToken) =>
        work.RunAsync(integrationEvent.Step, services, cancellationToken);
}
