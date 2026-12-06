using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Application.Interfaces.Events;

/// <summary>
/// Dispatches domain events to their registered handlers after an aggregate persists changes, and
/// an <see cref="IIntegrationEvent"/> also to the handlers of its terminal (upcasted) contract.
/// </summary>
public interface IDomainEventDispatcher
{
    /// <summary>
    /// Dispatches each event to every registered <see cref="IDomainEventHandler{T}"/> and, for an
    /// <see cref="IIntegrationEvent"/>, to every <see cref="IIntegrationEventHandler{T}"/> of its
    /// terminal (upcasted) contract.
    /// </summary>
    /// <param name="domainEvents">The domain events to dispatch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when all handlers have finished.</returns>
    Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default);
}
