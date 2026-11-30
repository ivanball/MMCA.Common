namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// Consumer-side idempotency store, keyed per HANDLER (ADR-021): it records that one integration
/// event handler (the consumer, named by <c>InboxConsumer.NameOf</c>) processed one message, so an
/// at-least-once redelivery skips exactly the handlers that already succeeded. The default
/// implementation is a no-op; the EF-backed implementation is registered when the inbox is enabled
/// (<c>MessageBus:EnableInbox</c>, which defaults to ON for a broker transport).
/// <para>
/// The consume path is, per handler: <see cref="IsProcessedAsync"/> -> skip, or run the handler ->
/// <see cref="RecordAsync"/>. A handler built on <c>ScopedIntegrationEventHandlerBase</c> has usually
/// committed its own row already, staged through <c>IInboxRecorder</c> in its own scope and saved
/// with its own writes; <see cref="RecordAsync"/> then finds the row and writes nothing.
/// </para>
/// </summary>
public interface IInboxStore
{
    /// <summary>
    /// Returns whether <paramref name="consumer"/> has already processed <paramref name="messageId"/>:
    /// a row with that message id and that consumer exists, or a legacy row with that message id and
    /// an empty consumer (written when the key was message-wide, meaning every handler ran).
    /// </summary>
    /// <param name="messageId">The broker message id being consumed.</param>
    /// <param name="consumer">The handler's inbox consumer name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the handler must be skipped for this message.</returns>
    Task<bool> IsProcessedAsync(Guid messageId, string consumer, CancellationToken cancellationToken);

    /// <summary>
    /// Records that <paramref name="consumer"/> processed <paramref name="messageId"/>, on the consume
    /// scope. Idempotent: a row the handler already committed, or one a concurrent duplicate delivery
    /// wrote first, is treated as recorded. Any other write failure surfaces, so the message is not
    /// acknowledged with its record missing.
    /// </summary>
    /// <param name="messageId">The broker message id being consumed.</param>
    /// <param name="eventType">The event's inbox name, recorded for diagnostics.</param>
    /// <param name="consumer">The handler's inbox consumer name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the row is in the database.</returns>
    Task RecordAsync(Guid messageId, string eventType, string consumer, CancellationToken cancellationToken);
}
