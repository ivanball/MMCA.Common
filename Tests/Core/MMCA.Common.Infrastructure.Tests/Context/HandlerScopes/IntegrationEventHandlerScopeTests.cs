using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Tests.Notifications.TenantDelivery;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>
/// An integration event delivered by the in-process bus to a handler on
/// <c>ScopedIntegrationEventHandlerBase</c>: the scope the base opens runs as the publisher's tenant,
/// alone and after the commit of the transaction it was published in, and a live message sent from it
/// addresses that tenant's connections.
/// </summary>
public sealed class IntegrationEventHandlerScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerScope_OfAPublishedEvent_HasThePublishersTenantAndCorrelationId(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await using var request = host.NewScope("acme", "corr-1");

        await request.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new TicketPublished("one"), Ct);

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().Be("acme");
        seen.CorrelationId.Should().Be("corr-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerScope_OfAnEventPublishedInATransaction_HasThePublishersTenantAfterTheCommit(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await using var request = host.NewScope("acme", "corr-1");

        await HandlerScopeHost.InTransactionAsync(request.ServiceProvider, async ct =>
        {
            await request.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new TicketPublished("one"), ct);
            host.Work.Seen.Should().BeEmpty("the dispatch waits for the commit");
        });

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().Be("acme");
        seen.CorrelationId.Should().Be("corr-1");
    }

    [Fact]
    public async Task LiveMessage_SentFromAHandlersScope_AddressesTheTenantsUser()
    {
        await using var hub = new TenantDeliveryHarness();
        await using var host = await StartWithPushAsync(hub);
        host.Work.Then = (_, services, ct) =>
            services.GetRequiredService<IPushNotificationSender>().SendToUserAsync(2, "Title", "Body", cancellationToken: ct);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        hub.TargetedUsers().Should().Equal(hub.IdentifierOf("2", "acme"));
    }

    [Fact]
    public async Task LiveBroadcast_SentFromAHandlersScope_StaysInTheTenant()
    {
        await using var hub = new TenantDeliveryHarness();
        await using var host = await StartWithPushAsync(hub);
        host.Work.Then = (_, services, ct) =>
            services.GetRequiredService<IPushNotificationSender>().BroadcastAsync("Title", "Body", cancellationToken: ct);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        hub.TouchedAll().Should().BeFalse("a broadcast raised by one tenant's request must not reach the others");
        hub.TargetedGroups().Should().Equal(TenantDeliveryAddress.Group("acme"));
    }

    /// <summary>The registered sender over a recording hub context; everything else is the host's.</summary>
    private static Task<HandlerScopeHost> StartWithPushAsync(TenantDeliveryHarness hub) =>
        HandlerScopeHost.StartAsync(configure: (services, configuration) =>
        {
            services.AddPushNotifications(configuration);
            services.AddSingleton<IHubContext<NotificationHub>>(hub.HubContext.Object);
        });
}
