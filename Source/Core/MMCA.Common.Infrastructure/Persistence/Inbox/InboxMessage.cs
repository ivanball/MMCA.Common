namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// Records that one integration event handler (<see cref="Consumer"/>) has processed one integration
/// event (identified by its <see cref="MessageId"/>) in this service, so a redelivery (at-least-once
/// broker semantics) skips that handler. Mirrors the outbox and lives in the consumer service's own
/// database.
/// <para>
/// The key is the PAIR (ADR-021): with several handlers for one event, a redelivery after one of
/// them failed runs only the handlers with no row yet, instead of re-running the ones that already
/// succeeded (a message-wide row could not tell them apart).
/// </para>
/// </summary>
public sealed class InboxMessage
{
    /// <summary>Gets the surrogate primary key.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Gets the unique id of the processed integration event (the event's <c>MessageId</c>).</summary>
    public required Guid MessageId { get; init; }

    /// <summary>Gets the event type name, retained for diagnostics.</summary>
    public required string EventType { get; init; }

    /// <summary>
    /// Gets the inbox consumer name of the handler that processed the event: its
    /// <c>[InboxConsumerName]</c> value, else its full type name (see
    /// <c>MMCA.Common.Application.DomainEvents.InboxConsumer.NameOf</c>).
    /// <para>
    /// The empty string is reserved for rows written before the key was per handler: such a row
    /// means EVERY handler of that message already ran, which is exactly what the message-wide row
    /// meant when it was written, so an upgrade never re-runs a message the old inbox recorded.
    /// </para>
    /// </summary>
    public required string Consumer { get; init; }

    /// <summary>Gets the UTC timestamp when the event was processed.</summary>
    public DateTime ProcessedOn { get; init; }
}
