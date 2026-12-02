using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.DomainEvents;

namespace MMCA.Common.Application.DomainEvents;

/// <summary>
/// Base class for domain event handlers that must log their own failure with handler and event
/// context before the exception continues to the dispatcher. <see cref="HandleSafelyAsync"/> runs
/// inside an exception filter that writes one error log line and then lets the exception
/// propagate unchanged; <see cref="OperationCanceledException"/> passes straight through without
/// a log line, because host shutdown is not a delivery failure.
/// <para>
/// Propagating rather than swallowing is what makes the outbox retry real: a handler that reports
/// success has its outbox row marked processed, so nothing retries and the side effect is lost with
/// only a log line to show for it. Letting the exception through hands the decision to the delivery
/// mechanism instead, which is built for exactly this. On the
/// outbox-processor path the failed message keeps its retry count, backs off, and dead-letters
/// after <c>Outbox:MaxRetries</c> attempts.
/// </para>
/// <para>
/// Redelivery is per event. The save-changes interceptor and the in-process event bus dispatch the
/// events of one save (or one published batch) one at a time and settle each on its own outcome: a
/// rethrowing handler leaves only its own event unprocessed, together with the later events of the
/// same batch that share its ordering key (held back unattempted so that key stays in order), and
/// the outbox processor redelivers exactly those. Every other event of the batch is marked
/// processed and is not delivered again. The whole batch goes back to the processor only when the
/// dispatch is cancelled or the step that marks the delivered rows processed itself fails. The
/// dispatcher runs one event's handlers in sequence, so a redelivered event runs every one of its
/// handlers again, including those that succeeded the first time. Delivery is therefore
/// at-least-once and subclasses must be idempotent, tolerating a repeat of their own event (and,
/// in the rare whole-batch case, a repeat of a sibling event raised by the same save).
/// </para>
/// </summary>
/// <typeparam name="TDomainEvent">The domain event type this handler processes.</typeparam>
public abstract class SafeDomainEventHandler<TDomainEvent>(ILogger logger) : IDomainEventHandler<TDomainEvent>
    where TDomainEvent : BaseDomainEvent
{
    /// <inheritdoc />
    public async Task HandleAsync(TDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            await HandleSafelyAsync(domainEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && LogAndRethrow(ex))
        {
            // Unreachable: the filter always returns false so the exception keeps propagating.
            throw;
        }
    }

    /// <summary>
    /// Implement the domain event handling logic. Exceptions thrown here are logged by the base
    /// class and then propagate to the caller, so the outbox can redeliver the event. Implementations
    /// must be idempotent (see the class remarks for the per-event redelivery contract).
    /// </summary>
    protected abstract Task HandleSafelyAsync(TDomainEvent domainEvent, CancellationToken cancellationToken);

    /// <summary>
    /// Logs the failure and always returns <see langword="false"/> so the exception propagates.
    /// Running as an exception filter keeps the log write ahead of any unwinding and leaves the
    /// original stack trace untouched.
    /// </summary>
    private bool LogAndRethrow(Exception exception)
    {
        logger.LogError(
            exception,
            "Domain event handler {HandlerType} failed for event {EventType}. The event is redelivered by the outbox processor when the outbox is on.",
            GetType().Name,
            typeof(TDomainEvent).Name);

        return false;
    }
}
