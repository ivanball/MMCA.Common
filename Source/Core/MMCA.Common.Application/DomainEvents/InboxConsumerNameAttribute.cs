namespace MMCA.Common.Application.DomainEvents;

/// <summary>
/// Declares a STABLE inbox identity for an <see cref="Interfaces.Events.IIntegrationEventHandler{TIntegrationEvent}"/>
/// implementation, stored in the <c>Consumer</c> column of every inbox row the handler records.
/// <para>
/// The consumer-side inbox is keyed per handler (message id plus consumer name), so a redelivery
/// after one handler failed re-runs only the handlers that have not succeeded yet (ADR-021). Without
/// this attribute the consumer name is the handler's full type name, so renaming the class or moving
/// it to another namespace changes the key: the next redelivery of a message the old name already
/// processed runs the handler once more. Handlers are idempotent by contract, so that is one extra
/// run, not a correctness break; the attribute removes even that.
/// </para>
/// </summary>
/// <remarks>
/// Apply it before a rename, with the CURRENT full type name as its value, and the rename is then
/// invisible to the inbox. The name must be unique among the handlers of one event in one service.
/// <code>
/// [InboxConsumerName("Sales.ReserveStockOnOrderPlaced")]
/// public sealed class ReserveStockHandler(...) : ScopedIntegrationEventHandlerBase&lt;OrderPlaced&gt;(...)
/// </code>
/// </remarks>
/// <param name="name">The stable consumer name. Must be non-empty, not whitespace, and at most 256 characters.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class InboxConsumerNameAttribute(string name) : Attribute
{
    /// <summary>The width of the inbox <c>Consumer</c> column, which the name must fit.</summary>
    public const int MaxLength = 256;

    /// <summary>Gets the stable consumer name stored in place of the handler's full type name.</summary>
    public string Name { get; } = Validated(name);

    /// <summary>
    /// Rejects a blank or oversized name at construction: a blank one would collide with the legacy
    /// inbox rows (whose empty consumer means "every handler ran"), and one wider than the column
    /// would fail the inbox insert on every delivery.
    /// </summary>
    /// <param name="name">The candidate name.</param>
    /// <returns>The validated name.</returns>
    private static string Validated(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(name.Length, MaxLength);
        return name;
    }
}
