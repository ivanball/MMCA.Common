using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Shared.Messaging;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Messaging.Consumers;

/// <summary>
/// PIN (green today by design): what the scope of a broker-delivered handler holds. Integration
/// event handlers are singletons that open their OWN scope from the root factory
/// (<see cref="ScopedIntegrationEventHandlerBase{TIntegrationEvent}"/>), not the consumer's scope, so
/// the publisher's tenant reaches the handler only through the ambient origin the consumer
/// publishes. Code that evicts a tenant-scoped cached read from inside a handler relies on this: if
/// the handler's scope held no tenant, its eviction would build the unscoped prefix and miss.
/// The outbox hop has the same pin in
/// <c>OutboxProcessorContextRestoreTests.DispatchMessages_RestoredOriginReachesTheScopeAScopedHandlerOpens</c>.
/// </summary>
public sealed class IntegrationEventConsumerHandlerScopeTenantTests
{
    public sealed record class TenantProbeEvent : BaseIntegrationEvent;

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped<ICorrelationContext, CorrelationContext>();
        services.AddScoped<ScopedUserOverride>();
        return services.BuildServiceProvider();
    }

    private static Mock<IInboxStore> InboxFor(TenantProbeEvent evt)
    {
        var inbox = new Mock<IInboxStore>();
        inbox.Setup(x => x.GetProcessedConsumersAsync(evt.MessageId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>(StringComparer.Ordinal));
        return inbox;
    }

    [Fact]
    public async Task Consume_TheScopeAHandlerOpensFromTheRootFactory_HoldsThePublishersTenant()
    {
        await using var provider = BuildProvider();
        using var consumerScope = provider.CreateScope();
        var evt = new TenantProbeEvent();
        var handler = new TenantRecordingHandler(provider.GetRequiredService<IServiceScopeFactory>());

        var sut = new IntegrationEventConsumer<TenantProbeEvent>(
            [handler],
            InboxFor(evt).Object,
            NullLogger<IntegrationEventConsumer<TenantProbeEvent>>.Instance,
            consumerScope.ServiceProvider);

        await sut.ConsumeAsync(
            evt,
            new Dictionary<string, string> { [MessageHeaders.TenantId] = "tenant-a" },
            CancellationToken.None);

        handler.Ran.Should().BeTrue();
        handler.IsResolved.Should().BeTrue("the handler's own scope must run in the publisher's tenant");
        handler.TenantId.Should().Be("tenant-a");
    }

    [Fact]
    public async Task Consume_WithNoTenantHeader_TheHandlersScopeHoldsNoTenant()
    {
        await using var provider = BuildProvider();
        using var consumerScope = provider.CreateScope();
        var evt = new TenantProbeEvent();
        var handler = new TenantRecordingHandler(provider.GetRequiredService<IServiceScopeFactory>());

        var sut = new IntegrationEventConsumer<TenantProbeEvent>(
            [handler],
            InboxFor(evt).Object,
            NullLogger<IntegrationEventConsumer<TenantProbeEvent>>.Instance,
            consumerScope.ServiceProvider);

        await sut.ConsumeAsync(evt, new Dictionary<string, string>(), CancellationToken.None);

        handler.Ran.Should().BeTrue();
        handler.IsResolved.Should().BeFalse("a publisher with no tenant hands down none");
    }

    /// <summary>A handler on the framework base that records what the scope it opened answers.</summary>
    private sealed class TenantRecordingHandler(IServiceScopeFactory scopeFactory)
        : ScopedIntegrationEventHandlerBase<TenantProbeEvent>(scopeFactory, NullLogger.Instance)
    {
        public bool Ran { get; private set; }

        public bool IsResolved { get; private set; }

        public string? TenantId { get; private set; }

        protected override Task HandleScopedAsync(TenantProbeEvent integrationEvent, IServiceProvider services, CancellationToken cancellationToken)
        {
            var tenant = services.GetRequiredService<ITenantContext>();
            Ran = true;
            IsResolved = tenant.IsResolved;
            TenantId = tenant.TenantId;
            return Task.CompletedTask;
        }
    }
}
