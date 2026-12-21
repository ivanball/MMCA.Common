using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.Messaging;

// Compiled-in fixtures for OwnerRoutedMessagingRuleTests: types that publish an integration event or
// schedule a deferred command with or without naming the entity the message belongs with.
// CommonArchitectureMap does not subclass OwnerRoutedMessagingTestsBase, so these types are only ever
// scanned through the fixture map of those tests.

/// <summary>The entity the owner-routed fixtures name as the owner of a message.</summary>
internal sealed class OwnedEntityFixture;

/// <summary>Publishes one event through the owner-less <c>IEventBus.PublishAsync(IIntegrationEvent, ...)</c>.</summary>
internal sealed class OwnerlessSinglePublishFixture(IEventBus eventBus)
{
    public Task RaiseAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(integrationEvent, cancellationToken);
}

/// <summary>Publishes a batch through the owner-less <c>IEventBus.PublishAsync(IEnumerable&lt;IIntegrationEvent&gt;, ...)</c>.</summary>
internal sealed class OwnerlessBatchPublishFixture(IEventBus eventBus)
{
    public Task RaiseAsync(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(integrationEvents, cancellationToken);
}

/// <summary>Schedules through the owner-less <c>IInternalCommandScheduler.ScheduleAsync(..., DateTimeOffset?, ...)</c>.</summary>
internal sealed class OwnerlessScheduleAtFixture(IInternalCommandScheduler scheduler)
{
    public Task<Result<Guid>> DeferAsync(IInternalCommand command, DateTimeOffset? runAt, CancellationToken cancellationToken) =>
        scheduler.ScheduleAsync(command, runAt, cancellationToken);
}

/// <summary>Schedules through the owner-less <c>IInternalCommandScheduler.ScheduleAsync(..., TimeSpan, ...)</c>.</summary>
internal sealed class OwnerlessScheduleAfterDelayFixture(IInternalCommandScheduler scheduler)
{
    public Task<Result<Guid>> DeferAsync(IInternalCommand command, TimeSpan delay, CancellationToken cancellationToken) =>
        scheduler.ScheduleAsync(command, delay, cancellationToken);
}

/// <summary>Publishes and schedules only through the owner-routed members, every overload.</summary>
internal sealed class OwnerRoutedOnlyFixture(IEventBus eventBus, IInternalCommandScheduler scheduler)
{
    public async Task HandOffAsync(
        IIntegrationEvent integrationEvent,
        IInternalCommand command,
        CancellationToken cancellationToken)
    {
        await eventBus.PublishForAsync<OwnedEntityFixture>(integrationEvent, cancellationToken).ConfigureAwait(false);
        await eventBus.PublishForAsync<OwnedEntityFixture>([integrationEvent], cancellationToken).ConfigureAwait(false);
        await scheduler.ScheduleForAsync<OwnedEntityFixture>(command, runAt: null, cancellationToken).ConfigureAwait(false);
        await scheduler.ScheduleForAsync<OwnedEntityFixture>(command, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Publishes owner-less inside a lambda that captures the call's arguments, so the call sits in a
/// compiler-generated closure type and must still be attributed to this type.
/// </summary>
internal sealed class OwnerlessPublishInLambdaFixture(IEventBus eventBus)
{
    public Task RaiseAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        Task.Run(() => eventBus.PublishAsync(integrationEvent, cancellationToken), cancellationToken);
}

/// <summary>Schedules owner-less inside a local function.</summary>
internal sealed class OwnerlessScheduleInLocalFunctionFixture(IInternalCommandScheduler scheduler)
{
    public Task<Result<Guid>> DeferAsync(IInternalCommand command, CancellationToken cancellationToken)
    {
        return Defer();

        Task<Result<Guid>> Defer() => scheduler.ScheduleAsync(command, runAt: null, cancellationToken);
    }
}

/// <summary>
/// Publishes owner-less from an awaited async method, so the call sits in the compiler-generated
/// state machine and must still be attributed to this type.
/// </summary>
internal sealed class OwnerlessPublishInAsyncFixture(IEventBus eventBus)
{
    public async Task<int> RaiseAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken)
    {
        await eventBus.PublishAsync(integrationEvent, cancellationToken).ConfigureAwait(false);
        return 1;
    }
}

/// <summary>An owner-less publisher that a test lists as reviewed.</summary>
internal sealed class ReviewedOwnerlessFixture(IEventBus eventBus)
{
    public Task RaiseAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(integrationEvent, cancellationToken);
}

/// <summary>Touches neither the event bus nor the scheduler.</summary>
internal sealed class NoMessagingFixture
{
    public int Twice(int value) => value * 2;
}

/// <summary>
/// Publishes owner-less through a variable typed as the concrete <c>InProcessEventBus</c>, so the
/// callee's declaring type is the class, not the interface.
/// </summary>
internal sealed class ConcreteInProcessBusFixture(InProcessEventBus eventBus)
{
    public Task RaiseAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(integrationEvent, cancellationToken);
}

/// <summary>Publishes owner-less through a variable typed as the concrete <c>BrokerEventBus</c>.</summary>
internal sealed class ConcreteBrokerBusFixture(BrokerEventBus eventBus)
{
    public Task RaiseAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(integrationEvent, cancellationToken);
}

/// <summary>Calls the owner-less <c>PublishAsync</c> from three call sites, through both overloads.</summary>
internal sealed class RepeatedOwnerlessPublishFixture(IEventBus eventBus)
{
    public async Task RaiseAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken)
    {
        await eventBus.PublishAsync(integrationEvent, cancellationToken).ConfigureAwait(false);
        await eventBus.PublishAsync([integrationEvent], cancellationToken).ConfigureAwait(false);
        await eventBus.PublishAsync(integrationEvent, cancellationToken).ConfigureAwait(false);
    }
}
