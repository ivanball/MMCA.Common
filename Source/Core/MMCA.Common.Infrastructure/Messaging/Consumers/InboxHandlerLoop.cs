using Microsoft.Extensions.Logging;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Infrastructure.Persistence.Inbox;

namespace MMCA.Common.Infrastructure.Messaging.Consumers;

/// <summary>
/// The per-handler consume loop both broker consumers share (<see cref="IntegrationEventConsumer{TEvent}"/>
/// and <see cref="UpcastingIntegrationEventConsumer{TEvent}"/>), so the inbox rule lives once.
/// <para>
/// The inbox is keyed per HANDLER (ADR-021). For each handler, in registration order: a handler the
/// inbox already records for this message is skipped; any other runs inside an
/// <see cref="InboxConsumeScope"/> marker (so a <c>ScopedIntegrationEventHandlerBase</c> handler can
/// stage its own row atomically with its writes) and, once it returns, is recorded. A throwing
/// handler rethrows at once: the handlers before it stay recorded, so the receive pipeline's retry or
/// the broker's redelivery runs only the failed handler and the ones after it. Before the key was
/// per handler, that redelivery re-ran the handlers that had already succeeded, or, once an earlier
/// handler's save had committed the message-wide row, skipped the failed one forever.
/// </para>
/// </summary>
internal static partial class InboxHandlerLoop
{
    /// <summary>Runs <paramref name="handlers"/> for one delivered message under the per-handler inbox.</summary>
    /// <typeparam name="THandler">The handler type the caller resolved.</typeparam>
    /// <param name="inbox">The consume scope's inbox store.</param>
    /// <param name="messageId">The broker message id (the ORIGINAL id on the upcast path).</param>
    /// <param name="eventTypeName">The event's inbox name, recorded on each row and used in the logs.</param>
    /// <param name="handlers">The handlers to run, in order.</param>
    /// <param name="invoke">Invokes one handler on the delivered event.</param>
    /// <param name="logger">The calling consumer's logger.</param>
    /// <param name="cancellationToken">Fires when the host is stopping.</param>
    /// <returns>How many handlers are registered (run or skipped), so the caller can report zero.</returns>
    internal static async Task<int> RunAsync<THandler>(
        IInboxStore inbox,
        Guid messageId,
        string eventTypeName,
        IEnumerable<THandler> handlers,
        Func<THandler, CancellationToken, Task> invoke,
        ILogger logger,
        CancellationToken cancellationToken)
        where THandler : class
    {
        var handlerCount = 0;

        foreach (var handler in handlers)
        {
            handlerCount++;
            var consumer = InboxConsumer.NameOf(handler.GetType());

            // Consumer-side idempotency: at-least-once delivery can redeliver the same message. A
            // handler already recorded for it is skipped. (Never true when the inbox is disabled, so
            // every handler runs exactly as it did before the inbox existed.)
            if (await inbox.IsProcessedAsync(messageId, consumer, cancellationToken).ConfigureAwait(false))
            {
                LogHandlerSkipped(logger, consumer, eventTypeName, messageId);
                continue;
            }

            try
            {
                using (InboxConsumeScope.Enter(messageId, consumer))
                {
                    await invoke(handler, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Rethrow so the receive pipeline retries in a fresh scope (exponential backoff,
                // MessageBusSettings.RetryLimit retries), then redelivers or dead-letters. Nothing is
                // recorded for this handler, so that retry runs it again. Logging here names the
                // handler that failed without losing the exception.
                LogHandlerFailure(logger, ex, eventTypeName, handler.GetType().FullName ?? "<unknown>");
                throw;
            }

            // Absorbs the row a ScopedIntegrationEventHandlerBase handler already committed with its
            // own save; writes it for every other handler. A crash before this line redelivers the
            // message to this handler, which is why handlers must be idempotent.
            await inbox.RecordAsync(messageId, eventTypeName, consumer, cancellationToken).ConfigureAwait(false);
        }

        return handlerCount;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Integration event handler {Consumer} already processed {EventType} (message {MessageId}), skipping (idempotent inbox)")]
    private static partial void LogHandlerSkipped(ILogger logger, string consumer, string eventType, Guid messageId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Integration event handler {HandlerType} failed for {EventType}; the broker receive pipeline will retry and redeliver before dead-lettering")]
    private static partial void LogHandlerFailure(ILogger logger, Exception ex, string eventType, string handlerType);
}
