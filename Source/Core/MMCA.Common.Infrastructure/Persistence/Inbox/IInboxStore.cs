namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// Consumer-side idempotency store, keyed per HANDLER (ADR-021): it records that one integration
/// event handler (the consumer, named by <c>InboxConsumer.NameOf</c>) processed one message, so an
/// at-least-once redelivery skips exactly the handlers that already succeeded. The default
/// implementation is a no-op; the EF-backed implementation is registered when the inbox is enabled
/// (<c>MessageBus:EnableInbox</c>, which defaults to ON for a broker transport).
/// <para>
/// The consume path is one <see cref="GetProcessedConsumersAsync"/> read per message, then, per handler:
/// skip when the set names it (or holds a legacy message-wide row), or run the handler ->
/// <see cref="RecordAsync"/>. A handler built on <c>ScopedIntegrationEventHandlerBase</c> has usually
/// committed its own row already, staged through <c>IInboxRecorder</c> in its own scope and saved
/// with its own writes; <see cref="RecordAsync"/> then finds the row and writes nothing. For k handlers
/// that is about k + 1 round trips per message.
/// </para>
/// </summary>
public interface IInboxStore
{
    /// <summary>
    /// Returns, in one read, the inbox consumer names already recorded for <paramref name="messageId"/>.
    /// The set may contain <see cref="string.Empty"/>: a legacy row written when the key was
    /// message-wide, which means every handler of the message already ran.
    /// </summary>
    /// <param name="messageId">The broker message id being consumed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The recorded consumer names, compared ordinally; empty when nothing is recorded.</returns>
    Task<IReadOnlySet<string>> GetProcessedConsumersAsync(Guid messageId, CancellationToken cancellationToken);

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
