using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Messaging;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Tenancy;

/// <summary>
/// Item 14, host-level proof on in-memory SQLite: an integration event consumer that changes an
/// aggregate evicts the tenant's cached read of it through <see cref="IEntityCacheInvalidator"/>,
/// so the next cached read in that tenant shows the change, and another tenant's cached read is
/// untouched.
/// </summary>
/// <remarks>
/// Composition: the framework's <c>AddCaching()</c> (the real in-process cache service) and
/// <c>AddApplication()</c> + <c>AddQueryCaching()</c> (which register the invalidator), the three
/// ambient carriers <c>AddInfrastructure</c> registers (<see cref="TenantContext"/>,
/// <see cref="CorrelationContext"/>, <see cref="ScopedUserOverride"/>), the real
/// <see cref="IntegrationEventConsumer{TEvent}"/> restoring the tenant from the <c>MMCA-*</c> header,
/// a handler on the real <see cref="ScopedIntegrationEventHandlerBase{TIntegrationEvent}"/>, and the
/// real <see cref="CachingQueryDecorator{TQuery, TResult}"/> over a query handler that reads through
/// the tenancy fixture's context (real tenant query filter and save interceptor). Doubles: the inbox
/// store (a mock that has processed nothing). Not covered: the broker transport that would call the
/// consumer, the decorator's position inside the full <c>AddApplicationDecorators</c> pipeline, and
/// the repository and unit of work (the fixture's context stands in for them).
/// </remarks>
public sealed class ConsumerCacheEvictionHostTests : IAsyncDisposable
{
    private const int AcmeThingId = 1;
    private const int GlobexThingId = 2;

    private readonly SqliteConnection _connection = TenantTestContext.OpenDatabase();
    private readonly ServiceProvider _provider;

    public ConsumerCacheEvictionHostTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped<ICorrelationContext, CorrelationContext>();
        services.AddScoped<ScopedUserOverride>();
        services.AddSingleton(_connection);
        services.AddCaching();
        services.AddQueryCaching();
        services.AddApplication();
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task AConsumerThatChangesAnAggregate_EvictsItsTenantsCachedRead_AndLeavesTheOtherTenantsAlone()
    {
        await SeedAsync("acme", AcmeThingId, "acme state 1");
        await SeedAsync("globex", GlobexThingId, "globex state 1");

        (await ReadNameAsync("acme", AcmeThingId)).Should().Be("acme state 1");
        (await ReadNameAsync("globex", GlobexThingId)).Should().Be("globex state 1");

        // Behind the cache, so a globex read that is still served from the cache keeps saying state 1.
        await RenameDirectlyAsync("globex", GlobexThingId, "globex state 2");

        await ConsumeAsync(new ThingRenamed(AcmeThingId, "acme state 2"), tenantId: "acme");

        (await ReadNameAsync("acme", AcmeThingId)).Should().Be(
            "acme state 2", "the consumer evicted acme's cached read after changing the aggregate");
        (await ReadNameAsync("globex", GlobexThingId)).Should().Be(
            "globex state 1", "an acme eviction never touches globex's cached read");
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task SeedAsync(string tenantId, int id, string name)
    {
        await using var context = TenantTestContext.Create(_connection, () => tenantId);
        context.Things.Add(new TenantThing { Id = id, TenantId = tenantId, Name = name });
        await context.SaveChangesAsync();
    }

    private async Task RenameDirectlyAsync(string tenantId, int id, string name)
    {
        await using var context = TenantTestContext.Create(_connection, () => tenantId);
        var thing = await context.Things.SingleAsync(t => t.Id == id);
        thing.Name = name;
        await context.SaveChangesAsync();
    }

    /// <summary>A cached read through the real query decorator, in a scope resolved to <paramref name="tenantId"/>.</summary>
    private async Task<string> ReadNameAsync(string tenantId, int id)
    {
        await using var scope = _provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);

        var handler = ActivatorUtilities.CreateInstance<GetThingNameHandler>(scope.ServiceProvider);
        var decorator = ActivatorUtilities.CreateInstance<CachingQueryDecorator<GetThingNameQuery, Result<string>>>(
            scope.ServiceProvider, handler);

        var result = await decorator.HandleAsync(new GetThingNameQuery(id));
        return result.Value!;
    }

    /// <summary>Delivers <paramref name="evt"/> through the real consumer with the tenant header a publisher stamps.</summary>
    private async Task ConsumeAsync(ThingRenamed evt, string tenantId)
    {
        var inbox = new Mock<IInboxStore>();
        inbox.Setup(x => x.GetProcessedConsumersAsync(evt.MessageId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>(StringComparer.Ordinal));

        var handler = new RenameThingHandler(_provider.GetRequiredService<IServiceScopeFactory>());

        await using var consumerScope = _provider.CreateAsyncScope();
        var consumer = new IntegrationEventConsumer<ThingRenamed>(
            [handler],
            inbox.Object,
            NullLogger<IntegrationEventConsumer<ThingRenamed>>.Instance,
            consumerScope.ServiceProvider);

        await consumer.ConsumeAsync(
            evt,
            new Dictionary<string, string> { [MessageHeaders.TenantId] = tenantId },
            CancellationToken.None);

        handler.Handled.Should().BeTrue("the consumer must have run the handler");
    }

    public sealed record class ThingRenamed(int ThingId, string NewName) : BaseIntegrationEvent;

    /// <summary>A cacheable read of one thing's name, keyed under the entity's cache prefix.</summary>
    public sealed record GetThingNameQuery(int Id) : IQueryCacheable
    {
        public string CacheKey => EntityCachePrefix.For<TenantThing>() + Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public TimeSpan CacheDuration => TimeSpan.FromMinutes(5);
    }

    /// <summary>Reads through the fixture's context with the scope's tenant, so the tenant filter applies.</summary>
    private sealed class GetThingNameHandler(SqliteConnection connection, ITenantContext tenant)
        : IQueryHandler<GetThingNameQuery, Result<string>>
    {
        public async Task<Result<string>> HandleAsync(GetThingNameQuery query, CancellationToken cancellationToken = default)
        {
            await using var context = TenantTestContext.Create(connection, () => tenant.TenantId);
            var name = await context.Things
                .Where(t => t.Id == query.Id)
                .Select(t => t.Name)
                .SingleAsync(cancellationToken);
            return Result.Success(name);
        }
    }

    /// <summary>
    /// The consumer side as an app writes it: change the aggregate in the scope the base opens, then
    /// evict its cached reads in that same scope's tenant.
    /// </summary>
    private sealed class RenameThingHandler(IServiceScopeFactory scopeFactory)
        : ScopedIntegrationEventHandlerBase<ThingRenamed>(scopeFactory, NullLogger.Instance)
    {
        public bool Handled { get; private set; }

        protected override async Task HandleScopedAsync(ThingRenamed integrationEvent, IServiceProvider services, CancellationToken cancellationToken)
        {
            var tenant = services.GetRequiredService<ITenantContext>();
            var connection = services.GetRequiredService<SqliteConnection>();

            await using (var context = TenantTestContext.Create(connection, () => tenant.TenantId))
            {
                var thing = await context.Things.SingleAsync(t => t.Id == integrationEvent.ThingId, cancellationToken);
                thing.Name = integrationEvent.NewName;
                await context.SaveChangesAsync(cancellationToken);
            }

            await services.GetRequiredService<IEntityCacheInvalidator>().InvalidateAsync<TenantThing>(cancellationToken);
            Handled = true;
        }
    }
}
