using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Application.DomainEvents;

/// <summary>
/// Base class for integration event handlers, the cross-module sibling of
/// <see cref="SafeDomainEventHandler{TDomainEvent}"/>. It supplies the two blocks every handler
/// repeats: the DI scope preamble and the log-and-rethrow envelope.
/// <para>
/// <see cref="IIntegrationEventHandler{TIntegrationEvent}"/> implementations are registered as
/// singletons, so they cannot constructor-inject a scoped service such as <c>IUnitOfWork</c>. Each
/// handler therefore opens its own scope per delivery. This base runs
/// <see cref="HandleScopedAsync"/> inside an <see cref="IServiceScopeFactory.CreateScope"/>-derived
/// async scope and hands the subclass that scope's <see cref="IServiceProvider"/>, so a handler
/// body is only its own resolutions plus its own logic, and the scope is always disposed.
/// </para>
/// <para>
/// The scope runs as the publisher's: it has the tenant and the correlation id of the scope that
/// published, whether the event is handled in the publishing process or delivered by the outbox
/// processor or a broker. A delivery also restores the publisher's user, while a handler called
/// during a web request reads the request's own principal. So <c>SetAllTenants()</c> or another
/// tenant's <c>SetTenant</c> throws on this scope when the publisher had a tenant; for such work open
/// a scope with <c>TenantDataSourceTargets.CreateTenantScope</c> (MMCA.Common.Infrastructure).
/// </para>
/// <para>
/// <see cref="HandleScopedAsync"/> runs inside an exception filter that writes one error log line
/// and then lets the exception propagate unchanged; <see cref="OperationCanceledException"/> passes
/// straight through without a log line, because host shutdown is not a delivery failure. This
/// matches <see cref="SafeDomainEventHandler{TDomainEvent}"/> exactly.
/// </para>
/// <para>
/// Propagating rather than swallowing is what makes the retry promise true: a handler that reports
/// success has its delivery acknowledged, so nothing retries and the side effect is lost with only
/// a log line to show for it. Letting the exception through hands the decision to the delivery
/// mechanism, which is built for exactly this: on the outbox path the message keeps its retry
/// count, backs off, and dead-letters after <c>Outbox:MaxRetries</c> attempts; on the broker path
/// this handler's inbox row is never recorded and the broker receive pipeline retries, redelivers and then moves the message to the
/// dead-letter queue. Delivery is therefore at-least-once and subclasses must be idempotent.
/// </para>
/// <para>
/// On the broker path the base also stages this handler's inbox row (ADR-021) in the scope it opens,
/// through <see cref="IInboxRecorder"/>, BEFORE the subclass runs. A subclass that saves on that
/// scope commits the row in the same transaction as its own writes to the inbox's database, so a
/// rollback discards both and a crash cannot separate them; the redelivery then skips this handler
/// and runs only the handlers that have not succeeded yet. When the scope also writes to other
/// databases, the one holding the row is saved and committed last: a crash before it leaves the
/// message unmarked, and the redelivery runs this handler again over whatever the crash left behind.
/// A subclass that never saves leaves the row unsaved and the
/// broker consumer records it after this handler returns. With the inbox disabled, or outside a
/// broker consume, nothing is staged.
/// </para>
/// <para>
/// Two writes are outside that promise. First, the scope's first save marks the message, so a
/// subclass that saves more than once does it inside <c>IUnitOfWork.ExecuteInTransactionAsync</c>;
/// otherwise a crash between two saves loses the later ones, with a single database too. A save after
/// <c>RequestExplicitKeyInsert</c> counts as several, one per table. Second, a
/// domain event raised by an aggregate in the inbox's OWN database is handled only once that database,
/// row included, is written. If the event's handler writes to another database and the process dies
/// first, the message is not delivered again. With the outbox on, the event is: its outbox row was
/// saved with the inbox row, and the outbox processor delivers it once the row's lease expires, as
/// long as the handler saves its own work before it returns. With the outbox off nothing recovers
/// that write.
/// </para>
/// <para>
/// The row rides the scope's FIRST successful save, so a subclass that saves and THEN fails has
/// committed it already. The base therefore revokes it whenever the subclass throws
/// (<see cref="IInboxRecorder.RevokeAsync"/>, a set-based delete from a fresh scope), so the
/// redelivery runs this handler again: a failed handler always runs again, and whatever its earlier
/// save wrote is its own idempotency concern.
/// A cancellation revokes too, because a shutdown can land after a save just as an exception can.
/// A revoke that itself fails is logged at Error and the handler's ORIGINAL exception propagates.
/// </para>
/// </summary>
/// <typeparam name="TIntegrationEvent">The integration event type this handler processes.</typeparam>
/// <param name="scopeFactory">Factory used to open one DI scope per delivery.</param>
/// <param name="logger">Logger used by the default <see cref="LogHandlerFailure"/> implementation.</param>
public abstract class ScopedIntegrationEventHandlerBase<TIntegrationEvent>(
    IServiceScopeFactory scopeFactory,
    ILogger logger) : IIntegrationEventHandler<TIntegrationEvent>
    where TIntegrationEvent : IIntegrationEvent
{
    /// <summary>The longest a post-failure inbox revoke may take (see <see cref="RevokeInboxRowAsync"/>).</summary>
    private const int RevokeBudgetSeconds = 5;

    /// <inheritdoc />
    public async Task HandleAsync(TIntegrationEvent integrationEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        var consumer = InboxConsumer.NameOf(GetType());

        try
        {
            try
            {
                AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    // Optional: registered only when the inbox is enabled. Staged before the subclass
                    // touches the scope, so the first save the subclass makes carries the row with it.
                    scope.ServiceProvider.GetService<IInboxRecorder>()?.Stage(
                        integrationEvent.MessageId,
                        InboxConsumer.EventNameOf(typeof(TIntegrationEvent)),
                        consumer);

                    await HandleScopedAsync(integrationEvent, scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && LogAndRethrow(ex, integrationEvent))
            {
                // Unreachable: the filter always returns false so the exception keeps propagating.
                // Cancellation short-circuits the filter and propagates without an error log.
                throw;
            }
        }
        catch (Exception)
        {
            // Any failure, cancellation included: an earlier save may have committed this handler's
            // inbox row, and a committed row would make the redelivery skip a handler that did not
            // finish. The original exception is rethrown unchanged once the revoke has run.
            await RevokeInboxRowAsync(integrationEvent.MessageId, consumer).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Implement the integration event handling logic. Resolve scoped services from
    /// <paramref name="services"/>; the scope is opened before this call and disposed after it.
    /// Exceptions thrown here are logged by the base class and then propagate to the caller, so the
    /// delivery mechanism can redeliver the event. Implementations must be idempotent.
    /// </summary>
    /// <param name="integrationEvent">The integration event to handle, never <see langword="null"/>.</param>
    /// <param name="services">The service provider of the scope opened for this delivery.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    protected abstract Task HandleScopedAsync(
        TIntegrationEvent integrationEvent,
        IServiceProvider services,
        CancellationToken cancellationToken);

    /// <summary>
    /// Writes the one error log line for a failed delivery. Override to log the event's own
    /// identifiers through a source-generated <c>[LoggerMessage]</c> method; the override runs
    /// inside the exception filter, so it must not throw and must not rethrow.
    /// </summary>
    /// <param name="exception">The exception that failed the delivery.</param>
    /// <param name="integrationEvent">The integration event being handled.</param>
    protected virtual void LogHandlerFailure(Exception exception, TIntegrationEvent integrationEvent) =>
        logger.LogError(
            exception,
            "Integration event handler {HandlerType} failed for event {EventType}. The delivery mechanism will redeliver the event.",
            GetType().Name,
            typeof(TIntegrationEvent).Name);

    /// <summary>
    /// Deletes this handler's inbox row for <paramref name="messageId"/> after a failed delivery.
    /// <para>
    /// The recorder is resolved from a FRESH scope, not the one the handler used: that scope is
    /// already disposed by the time the failure arrives here, and its context is exactly the one a
    /// failure can leave unusable (a rejected insert still tracked, an aborted transaction, a tracker
    /// an execution-strategy retry cleared). A new scope resolves the inbox data source through the
    /// same path staging did, under the same restored origin, so it targets the same database.
    /// </para>
    /// <para>
    /// The delete runs under its own short budget rather than the delivery's token: on a shutdown
    /// that token is already cancelled, and the row still has to go, but a dead connection must not
    /// hold the shutdown open. A failing revoke is logged at Error, naming the message and the
    /// consumer, and swallowed here so the caller rethrows the handler's ORIGINAL exception: the
    /// redelivery then skips this handler, which the Error line is there to surface.
    /// </para>
    /// </summary>
    private async Task RevokeInboxRowAsync(Guid messageId, string consumer)
    {
        try
        {
            AsyncServiceScope revokeScope = scopeFactory.CreateAsyncScope();
            await using (revokeScope.ConfigureAwait(false))
            {
                if (revokeScope.ServiceProvider.GetService<IInboxRecorder>() is not { } recorder)
                {
                    return;
                }

                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(RevokeBudgetSeconds));
                await recorder.RevokeAsync(messageId, consumer, budget.Token).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // A failed revoke must not replace the handler's original exception, which the caller rethrows
        catch (Exception revokeFailure)
#pragma warning restore CA1031
        {
            logger.LogError(
                revokeFailure,
                "Could not revoke the inbox row of consumer {Consumer} for message {MessageId} after the handler failed; the redelivery will skip this handler for this message",
                consumer,
                messageId);
        }
    }

    /// <summary>
    /// Logs the failure and always returns <see langword="false"/> so the exception propagates.
    /// Running as an exception filter keeps the log write ahead of any unwinding and leaves the
    /// original stack trace untouched.
    /// </summary>
    private bool LogAndRethrow(Exception exception, TIntegrationEvent integrationEvent)
    {
        LogHandlerFailure(exception, integrationEvent);

        return false;
    }
}
