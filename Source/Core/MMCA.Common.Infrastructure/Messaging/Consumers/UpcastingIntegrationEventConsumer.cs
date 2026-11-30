using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

namespace MMCA.Common.Infrastructure.Messaging.Consumers;

/// <summary>
/// Draining consumer for a RETIRED integration-event contract: receives <typeparamref name="TEvent"/>
/// from the host's queue, upcasts each message to its terminal contract through
/// <see cref="IEventUpcasterRegistry"/>, and invokes the handlers registered for THAT contract.
/// <para>
/// It exists so handlers are written once, against the newest event type, while producers that still
/// publish the old one (and messages already queued at the upgrade) keep being delivered. Register it
/// per retired type through <c>RegisterUpcastedIntegrationEventConsumer&lt;TEvent&gt;</c>; the current
/// contract keeps using the plain <see cref="IntegrationEventConsumer{TEvent}"/>. The builder refuses to
/// register both kinds for the same type.
/// </para>
/// <para>
/// Deduplication stays keyed on the ORIGINAL message id: the registry preserves the envelope across
/// every upcast hop, so a redelivery of the same broker message is recognised whatever contract the
/// handlers ultimately see. Like the plain consumer it is keyed per handler (ADR-021), through the
/// same loop. With no upcaster registered for <typeparamref name="TEvent"/> this
/// degrades to plain handler dispatch on the original type (ADR-090).
/// </para>
/// </summary>
/// <typeparam name="TEvent">The retired integration event type this queue is bound to.</typeparam>
public sealed partial class UpcastingIntegrationEventConsumer<TEvent>(
    IEventUpcasterRegistry upcasters,
    IServiceProvider serviceProvider,
    IInboxStore inbox,
    ILogger<UpcastingIntegrationEventConsumer<TEvent>> logger) : IBrokerMessageConsumer
    where TEvent : class, IIntegrationEvent
{
    /// <summary>
    /// Authentication type stamped on the identity rebuilt from the message headers. The same value
    /// <see cref="IntegrationEventConsumer{TEvent}"/> uses: an upcast changes the contract, never the
    /// hop the identity came back from.
    /// </summary>
    internal const string PrincipalAuthenticationType = IntegrationEventConsumer<TEvent>.PrincipalAuthenticationType;

    /// <summary>
    /// Consumes one delivered message of the retired contract: restores the publisher's origin,
    /// dedups on the original message id, upcasts to the terminal contract and runs its handlers.
    /// </summary>
    /// <param name="integrationEvent">The deserialized event of the retired contract.</param>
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

        // BEFORE the inbox is touched, exactly as IntegrationEventConsumer does it and for the same
        // reason: under database-per-tenant the inbox store's routing is decided by the tenant this
        // restores. A retired contract is delivered with the same headers as a current one, so a
        // consumer that skipped this would run its handlers anonymous while its sibling did not.
        // Held for the whole consume, so a handler's own scope inherits the origin too.
        using var origin = ConsumerOriginRestore.Apply(headers, serviceProvider, PrincipalAuthenticationType);

        // Dedup on the ORIGINAL message id, before any upcasting: the envelope survives every hop, so
        // this is the same id a plain IntegrationEventConsumer<TEvent> would have recorded.
        var messageId = integrationEvent.MessageId;

        // The event half of every row this consume writes: the retired contract's [EventName]
        // identity when it declares one, and its short type name otherwise. Diagnostics only.
        var eventTypeName = EventNameResolver.GetInboxName(typeof(TEvent));

        if (!upcasters.HasUpcasterFor(typeof(TEvent)))
        {
            // Degrade path: the host registered this consumer but no upcaster for the type, so the
            // registry returns the instance untouched and the handlers for TEvent run as usual.
            LogNoUpcaster(logger, eventTypeName);
        }

        var terminalEvent = upcasters.UpcastToTerminal(integrationEvent);
        var terminalType = terminalEvent.GetType();

        if (terminalType != typeof(TEvent))
        {
            LogUpcasted(logger, eventTypeName, terminalType.Name, messageId);
        }

        var (closedHandlerType, invoker) = UpcastDispatch.For(terminalType);

        var handlerCount = await InboxHandlerLoop.RunAsync(
            inbox,
            messageId,
            eventTypeName,
            serviceProvider.GetServices(closedHandlerType).OfType<object>(),
            (handler, ct) => invoker(handler, terminalEvent, ct),
            logger,
            cancellationToken).ConfigureAwait(false);

        if (handlerCount == 0)
        {
            // No handler registered for the terminal contract in this process. Returning normally
            // completes the message; the broker will not retry.
            LogNoHandlers(logger, terminalType.Name, eventTypeName);
        }
    }

    /// <inheritdoc />
    Task IBrokerMessageConsumer.ConsumeAsync(
        IIntegrationEvent integrationEvent,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken) =>
        ConsumeAsync((TEvent)integrationEvent, headers, cancellationToken);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Upcasted broker message {MessageId} from retired contract {EventType} to {TerminalEventType}")]
    private static partial void LogUpcasted(ILogger logger, string eventType, string terminalEventType, Guid messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "No IEventUpcaster registered for {EventType}; UpcastingIntegrationEventConsumer is dispatching to handlers of the original contract")]
    private static partial void LogNoUpcaster(ILogger logger, string eventType);

    [LoggerMessage(Level = LogLevel.Information, Message = "No IIntegrationEventHandler<{TerminalEventType}> registered in this process for upcasted {EventType}, broker message completed without action")]
    private static partial void LogNoHandlers(ILogger logger, string terminalEventType, string eventType);

}
