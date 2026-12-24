namespace MMCA.Common.Application.Interfaces.Events;

/// <summary>
/// Stages a consumer-side inbox row (ADR-021) in the CURRENT scope's unit of work, unsaved, so the
/// handler's own <c>SaveChangesAsync</c> commits it in the same transaction as its writes.
/// <para>
/// <c>ScopedIntegrationEventHandlerBase</c> calls it from the scope it opens per delivery, before
/// the subclass runs. A handler that saves on that scope therefore records the message atomically
/// with its own work in the inbox's database: a rollback discards both, and no crash can land between
/// them. Its work in any other database is written before the row, so a crash in between leaves the
/// message unmarked and it is delivered again. A handler that
/// never saves leaves the row unsaved, the scope discards it, and the broker consumer records the
/// row after the handler returns. Either way the consumer's own record absorbs the duplicate.
/// </para>
/// <para>
/// Registered (scoped, by the Infrastructure layer) only when the inbox is enabled; with no
/// registration the base class skips staging. Staging is also inert outside a broker consume of
/// that same handler and message, so the in-process dispatch of an integration event never writes
/// inbox rows.
/// </para>
/// </summary>
public interface IInboxRecorder
{
    /// <summary>Stages the inbox row for <paramref name="consumer"/> having processed <paramref name="messageId"/>.</summary>
    /// <param name="messageId">The integration event's message id.</param>
    /// <param name="eventType">The event's inbox name (its <c>[EventName]</c>, else its short type name), for diagnostics.</param>
    /// <param name="consumer">The handler's inbox consumer name (<c>InboxConsumer.NameOf</c>).</param>
    void Stage(Guid messageId, string eventType, string consumer);

    /// <summary>
    /// Deletes the inbox row of <paramref name="consumer"/> for <paramref name="messageId"/>, if a
    /// save already committed it, so a handler that failed AFTER that save runs again on the
    /// redelivery. Called by <c>ScopedIntegrationEventHandlerBase</c> once the handler has failed,
    /// from a fresh scope, so it never touches the context the failed handler used. Set-based and
    /// idempotent: nothing staged, nothing committed, or a row already gone deletes zero rows.
    /// Inert outside a broker consume of that same handler and message, like <see cref="Stage"/>.
    /// </summary>
    /// <param name="messageId">The integration event's message id.</param>
    /// <param name="consumer">The handler's inbox consumer name (<c>InboxConsumer.NameOf</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the row is gone.</returns>
    Task RevokeAsync(Guid messageId, string consumer, CancellationToken cancellationToken);
}
