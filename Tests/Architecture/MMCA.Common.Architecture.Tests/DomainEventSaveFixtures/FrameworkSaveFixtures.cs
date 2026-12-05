using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Architecture.Tests.DomainEventSaveFixtures;

// Compiled call sites into the REAL framework types for the base's framework exclusions: a map that
// also registers MMCA.Common.Infrastructure lets the walk reach the outbox event buses and the
// internal-command scheduler, so the tests pin which of those saves the base still reports.

/// <summary>Publishes an integration event: reaches the outbox event bus save, which the base excludes.</summary>
internal sealed class IntegrationEventPublishingHandler : IDomainEventHandler<FixtureDomainEvent>
{
    private readonly IEventBus _eventBus;
    private readonly IIntegrationEvent _integrationEvent;

    internal IntegrationEventPublishingHandler(IEventBus eventBus, IIntegrationEvent integrationEvent)
    {
        _eventBus = eventBus;
        _integrationEvent = integrationEvent;
    }

    public Task HandleAsync(FixtureDomainEvent domainEvent, CancellationToken cancellationToken = default) =>
        _eventBus.PublishAsync(_integrationEvent, cancellationToken);
}

/// <summary>
/// Schedules an internal command: outside a transaction the scheduler saves the shared context, so
/// the walk must reach that save through the framework type.
/// </summary>
internal sealed class InternalCommandSchedulingHandler : IDomainEventHandler<FixtureDomainEvent>
{
    private readonly IInternalCommandScheduler _scheduler;
    private readonly IInternalCommand _command;

    internal InternalCommandSchedulingHandler(IInternalCommandScheduler scheduler, IInternalCommand command)
    {
        _scheduler = scheduler;
        _command = command;
    }

    public Task HandleAsync(FixtureDomainEvent domainEvent, CancellationToken cancellationToken = default) =>
        _scheduler.ScheduleAsync(_command, runAt: null, cancellationToken);
}
