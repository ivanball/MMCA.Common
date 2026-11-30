using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

namespace MMCA.Common.Infrastructure.Messaging.Consumers;

/// <summary>
/// Generic broker consumer that bridges a delivered <typeparamref name="TEvent"/> to the existing
/// in-process <see cref="IIntegrationEventHandler{TEvent}"/> contract. Resolves all registered
/// handlers from the per-attempt DI scope and invokes them in order.
/// <para>
/// Application code keeps writing handlers as <c>IIntegrationEventHandler&lt;ProductVariantChanged&gt;</c>;
/// there is no broker-specific consumer class to write per event type.
/// <c>ScanModuleApplicationServices</c> already auto-discovers <see cref="IIntegrationEventHandler{T}"/>
/// implementations; this adapter routes broker-delivered messages to them.
/// </para>
/// <para>
/// Registered per integration event type through
/// <see cref="Broker.IBrokerConsumerBuilder.RegisterIntegrationEventConsumer{TEvent}"/> inside the
/// <c>configureConsumers</c> callback passed to <c>AddBrokerMessaging</c>. The framework's receive
/// pipeline deserializes the message, opens a fresh scope per attempt, resolves this consumer from it
/// and calls <see cref="ConsumeAsync"/>; a throw from here is what drives the pipeline's retry,
/// redelivery and dead-letter decisions.
/// </para>
/// </summary>
/// <typeparam name="TEvent">The integration event type. Must implement <see cref="IIntegrationEvent"/>.</typeparam>
/// <param name="handlers">The handlers registered for this event in this process.</param>
/// <param name="inbox">Consumer-side idempotency store, keyed per handler (ADR-021).</param>
/// <param name="logger">Logger for consume diagnostics.</param>
/// <param name="serviceProvider">
/// The per-attempt scope, onto which the publisher's context is restored before anything reads it
/// (see <see cref="ConsumerOriginRestore"/>). Taken as the provider rather than as the three
/// services themselves because one of them (<c>ScopedUserOverride</c>) is internal, and this
/// consumer is public: an internal type cannot appear in a public constructor's signature.
/// Defaulted, so a test constructing the consumer with the first three arguments still compiles
/// and simply restores nothing.
/// </param>
public sealed partial class IntegrationEventConsumer<TEvent>(
    IEnumerable<IIntegrationEventHandler<TEvent>> handlers,
    IInboxStore inbox,
    ILogger<IntegrationEventConsumer<TEvent>> logger,
    IServiceProvider? serviceProvider = null) : IBrokerMessageConsumer
    where TEvent : class, IIntegrationEvent
{
    /// <summary>
    /// Authentication type stamped on the identity rebuilt from the message headers. It is what
    /// makes <c>IsAuthenticated</c> true, and it names the hop the identity came back from.
    /// </summary>
    internal const string PrincipalAuthenticationType = "IntegrationEvent";

    /// <summary>
    /// Consumes one delivered event: restores the publisher's origin from <paramref name="headers"/>,
    /// then, per handler, skips it when the inbox already records it for this message, otherwise runs
    /// it and records it.
    /// </summary>
    /// <param name="integrationEvent">The deserialized event.</param>
    /// <param name="headers">The delivered message's headers (origin headers included).</param>
    /// <param name="cancellationToken">Fires when the host is stopping.</param>
    /// <returns>A task that completes when every handler has run.</returns>
    public async Task ConsumeAsync(
        TEvent integrationEvent,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        ArgumentNullException.ThrowIfNull(headers);

        // BEFORE the inbox is touched, not after: the inbox store resolves its context through the
        // scoped factory, and under database-per-tenant that routing is decided by the tenant this
        // restores. A message published with no origin headers restores nothing, and this scope
        // keeps the defaults it already had.
        // The handle stays open for the whole consume, so a handler that opens its own scope from the
        // root factory (ScopedIntegrationEventHandlerBase) still runs as the publisher's origin.
        using var origin = serviceProvider is not null
            ? ConsumerOriginRestore.Apply(headers, serviceProvider, PrincipalAuthenticationType)
            : null;

        // The event half of every row this consume writes: the event's [EventName] identity when it
        // declares one, and its short type name otherwise. Diagnostics only; the key is the pair
        // (message id, consumer).
        var eventTypeName = EventNameResolver.GetInboxName(typeof(TEvent));

        var handlerCount = await InboxHandlerLoop.RunAsync(
            inbox,
            integrationEvent.MessageId,
            eventTypeName,
            handlers,
            (handler, ct) => handler.HandleAsync(integrationEvent, ct),
            logger,
            cancellationToken).ConfigureAwait(false);

        if (handlerCount == 0)
        {
            // No handler registered for this event in this process: log it at Information so a
            // misconfigured consumer service is visible. Returning normally completes the message;
            // the broker won't retry.
            LogNoHandlers(logger, eventTypeName);
        }
    }

    /// <inheritdoc />
    Task IBrokerMessageConsumer.ConsumeAsync(
        IIntegrationEvent integrationEvent,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken) =>
        ConsumeAsync((TEvent)integrationEvent, headers, cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "No IIntegrationEventHandler<{EventType}> registered in this process, broker message completed without action")]
    private static partial void LogNoHandlers(ILogger logger, string eventType);

}
