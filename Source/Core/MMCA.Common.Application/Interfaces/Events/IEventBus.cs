using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Application.Interfaces.Events;

/// <summary>
/// Abstraction for publishing integration events to an event bus.
/// The default implementation (<c>InProcessEventBus</c>) dispatches in-process via
/// <see cref="IDomainEventDispatcher"/>, persisting outbox rows first for at-least-once retry only
/// when <c>MessageBus:EnableOutbox</c> resolves to true (it is off by default for the in-process
/// provider). A broker <c>MessageBus:Provider</c> replaces it with <c>BrokerEventBus</c>, which writes
/// the outbox row for the outbox processor to publish.
/// </summary>
public interface IEventBus
{
    /// <summary>
    /// Publishes an integration event to all registered handlers.
    /// </summary>
    /// <param name="integrationEvent">The integration event to publish.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes multiple integration events to all registered handlers.
    /// </summary>
    /// <param name="integrationEvents">The integration events to publish.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task PublishAsync(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes an integration event that belongs with <typeparamref name="TOwner"/>: when the event
    /// is persisted as an outbox row, the row is written to the data source that owns
    /// <typeparamref name="TOwner"/>, in the caller's transaction, so the entity change and its event
    /// commit or roll back together. Use it in a host with a database per module, where the
    /// owner-less <see cref="PublishAsync(IIntegrationEvent, CancellationToken)"/> writes to the one
    /// configured source and so needs a second commit.
    /// </summary>
    /// <typeparam name="TOwner">The entity the event belongs with; its data source receives the row.</typeparam>
    /// <param name="integrationEvent">The integration event to publish.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the event is published or its outbox row is staged.</returns>
    /// <remarks>
    /// The default implementation ignores the owner and calls the owner-less overload, so an
    /// existing implementation (a hand-written test double, for example) keeps compiling. The
    /// framework's event buses override it.
    /// </remarks>
    Task PublishForAsync<TOwner>(IIntegrationEvent integrationEvent, CancellationToken cancellationToken)
        where TOwner : class =>
        PublishAsync(integrationEvent, cancellationToken);

    /// <summary>
    /// Publishes several integration events that belong with <typeparamref name="TOwner"/>; see
    /// <see cref="PublishForAsync{TOwner}(IIntegrationEvent, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TOwner">The entity the events belong with; its data source receives the rows.</typeparam>
    /// <param name="integrationEvents">The integration events to publish.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the events are published or their outbox rows are staged.</returns>
    Task PublishForAsync<TOwner>(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken)
        where TOwner : class =>
        PublishAsync(integrationEvents, cancellationToken);
}
