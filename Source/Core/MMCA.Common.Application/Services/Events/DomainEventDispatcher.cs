using System.Collections.Concurrent;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Application.Services.Events;

/// <summary>
/// Dispatches domain events to all registered <see cref="IDomainEventHandler{T}"/> instances,
/// and integration events to all registered <see cref="IIntegrationEventHandler{T}"/> instances.
/// Uses compiled expression trees cached per event type to avoid repeated reflection
/// when invoking the generic <c>HandleAsync</c> method on each handler.
/// <para>
/// The integration branch runs the event through <see cref="IEventUpcasterRegistry"/> first, so a
/// retired contract reaches the handlers written against its successor (ADR-090). That also covers
/// outbox rows written before an upgrade, which deserialize back into the old type. The
/// <see cref="IDomainEventHandler{T}"/> branch is deliberately untouched: intra-module handlers keep
/// receiving the original type and instance.
/// </para>
/// </summary>
public sealed class DomainEventDispatcher(IServiceProvider serviceProvider, ILogger<DomainEventDispatcher> logger) : IDomainEventDispatcher
{
    private readonly IServiceProvider _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));

    /// <summary>
    /// The upcaster registry, resolved on first use and cached. <c>GetService</c> rather than
    /// <c>GetRequiredService</c>: this dispatcher is constructed directly in tests and in bare
    /// providers that never called <c>AddApplication()</c>, and no registry simply means no upcasting.
    /// </summary>
    private readonly Lazy<IEventUpcasterRegistry?> _upcasterRegistry =
        new(serviceProvider.GetService<IEventUpcasterRegistry>);

    /// <summary>
    /// The container's registration query, resolved on first use. A provider that does not expose
    /// one (a hand-built test double) answers every presence question with "has handlers".
    /// </summary>
    private readonly Lazy<IServiceProviderIsService?> _isService =
        new(serviceProvider.GetService<IServiceProviderIsService>);

    /// <summary>
    /// Handler presence per event type, per instance. Registrations cannot change once the container
    /// is built, so each answer is computed once; the cache is not static because two containers
    /// (two hosts, or two test fixtures) can register different handler sets.
    /// </summary>
    private readonly ConcurrentDictionary<Type, bool> _handlerPresence = new();

    /// <summary>
    /// Caches the closed handler interface type and its compiled invoker keyed by
    /// (eventType, handlerInterfaceType). Each entry compiles a single expression tree that
    /// invokes <c>HandleAsync</c> without boxing or reflection at call time; caching the
    /// closed type alongside it keeps <see cref="Type.MakeGenericType"/> off the per-dispatch path.
    /// </summary>
    private static readonly ConcurrentDictionary<
        (Type EventType, Type HandlerInterface),
        (Type ClosedHandlerType, Func<object, object, CancellationToken, Task> Invoker)> DispatchCache = new();

    /// <inheritdoc />
    public async Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvents);

        foreach (var domainEvent in domainEvents)
        {
            var eventType = domainEvent.GetType();

            // Always dispatch to IDomainEventHandler<T> (intra-module handlers).
            await DispatchToHandlersAsync(eventType, typeof(IDomainEventHandler<>), domainEvent, cancellationToken).ConfigureAwait(false);

            // If the event also implements IIntegrationEvent, dispatch to IIntegrationEventHandler<T> (cross-module handlers).
            // A registered upcaster chain converts a retired contract to its terminal successor first,
            // so the handlers are the ones written against the newest type.
            if (domainEvent is IIntegrationEvent integrationEvent)
            {
                var terminalEvent = _upcasterRegistry.Value?.UpcastToTerminal(integrationEvent) ?? integrationEvent;

                await DispatchToHandlersAsync(terminalEvent.GetType(), typeof(IIntegrationEventHandler<>), terminalEvent, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Whether this container registers at least one <see cref="IDomainEventHandler{T}"/> closed over
    /// exactly <paramref name="eventType"/>. <see cref="DispatchAsync"/> resolves domain handlers by the
    /// event's exact runtime type only (a handler for a base type or an interface the event implements
    /// is never invoked), so <see langword="false"/> means dispatching such an event in this host does
    /// nothing. Handlers from every module loaded into the container count. The answer is cached per type.
    /// </summary>
    /// <remarks>
    /// Conservative by construction: when the container cannot answer registration questions the
    /// result is <see langword="true"/>, and an open generic handler registration counts as present
    /// even if its constraints would reject the type. The save interceptor uses this to skip the
    /// outbox row of a local event nothing in this host handles (ADR-003).
    /// </remarks>
    /// <param name="eventType">The concrete domain event type.</param>
    /// <returns><see langword="true"/> when a handler may be registered for the exact type.</returns>
    public bool HasDomainEventHandlers(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);

        return _handlerPresence.GetOrAdd(
            eventType,
            static (type, isService) => isService?.IsService(typeof(IDomainEventHandler<>).MakeGenericType(type)) != false,
            _isService.Value);
    }

    private async Task DispatchToHandlersAsync(Type eventType, Type openHandlerType, IDomainEvent domainEvent, CancellationToken cancellationToken)
    {
        var (closedHandlerType, invoker) = DispatchCache.GetOrAdd(
            (eventType, openHandlerType),
            static key => (key.HandlerInterface.MakeGenericType(key.EventType), BuildInvoker(key.EventType, key.HandlerInterface)));
        var handlers = _serviceProvider.GetServices(closedHandlerType);

        foreach (var handler in handlers)
        {
            if (handler is null)
            {
                logger.LogWarning("Null handler resolved for event type {EventType} via {HandlerType} — possible DI misconfiguration", eventType.Name, openHandlerType.Name);
                continue;
            }

            await invoker(handler, domainEvent, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds a compiled delegate that invokes <c>HandleAsync</c> on a handler interface
    /// without boxing or reflection at call time. The expression tree casts the
    /// <see langword="object"/> parameters to their concrete types, then calls the
    /// strongly-typed method directly.
    /// </summary>
    /// <param name="eventType">The concrete event type to build the invoker for.</param>
    /// <param name="openHandlerType">The open generic handler interface (e.g., <c>IDomainEventHandler&lt;&gt;</c>).</param>
    /// <returns>A delegate that accepts (handler, event, cancellationToken) as objects.</returns>
    private static Func<object, object, CancellationToken, Task> BuildInvoker(Type eventType, Type openHandlerType)
    {
        var closedHandlerType = openHandlerType.MakeGenericType(eventType);
        var method = closedHandlerType.GetMethod("HandleAsync")
            ?? throw new InvalidOperationException($"HandleAsync method not found on {closedHandlerType.Name}");

        // Build: (object handler, object event, CancellationToken ct) =>
        //     ((IHandler<TEvent>)handler).HandleAsync((TEvent)event, ct)
        var handlerParam = Expression.Parameter(typeof(object), "handler");
        var eventParam = Expression.Parameter(typeof(object), "domainEvent");
        var ctParam = Expression.Parameter(typeof(CancellationToken), "ct");

        var call = Expression.Call(
            Expression.Convert(handlerParam, closedHandlerType),
            method,
            Expression.Convert(eventParam, eventType),
            ctParam);

        return Expression.Lambda<Func<object, object, CancellationToken, Task>>(
            call, handlerParam, eventParam, ctParam).Compile();
    }
}
