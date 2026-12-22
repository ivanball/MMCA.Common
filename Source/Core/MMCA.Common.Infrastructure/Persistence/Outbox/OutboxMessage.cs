using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

namespace MMCA.Common.Infrastructure.Persistence.Outbox;

/// <summary>
/// Represents a domain event persisted to the outbox table within the same transaction
/// as the aggregate changes. A background processor (<see cref="OutboxProcessor"/>)
/// retries unprocessed entries to guarantee at-least-once delivery.
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>
    /// The payload serializer options: the System.Text.Json defaults, deliberately. An event is a
    /// contract another process deserializes by shape, so a reference cycle in it is a modelling
    /// error (in practice an entity graph put on the wire), and the default reference handling
    /// refuses it with a <see cref="JsonException"/> at write time, inside the save that raised the
    /// event. Ignoring the cycle instead would write the back-reference as <see langword="null"/>, so
    /// the row would look healthy and the consumer would silently receive an event with data missing.
    /// The architecture rule <c>IntegrationEventPayloadsHoldNoEntities</c> catches the usual cause at
    /// build time. Rows written under cycle-ignoring options carry no reference metadata,
    /// so they still read back with these. Internal so the broker wire serializes with this same
    /// instance (<c>BrokerWire.JsonOptions</c>): one options object, so the two hops cannot drift.
    /// </summary>
    internal static readonly JsonSerializerOptions SerializerOptions = new();

    /// <summary>
    /// Caches resolved event types per STORED name (an assembly-qualified name, or an
    /// <see cref="MMCA.Common.Domain.Attributes.EventNameAttribute"/> identity);
    /// <see cref="Type.GetType(string)"/> and the attribute scan behind it are per-call reflection
    /// lookups otherwise. Only a successful resolution is cached: an unresolvable name is re-scanned
    /// on its retry, so an assembly that loads late can still resolve it before the row
    /// dead-letters.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Type?> EventTypeCache = new(StringComparer.Ordinal);

    /// <summary>Gets the unique identifier for this outbox entry.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>
    /// Gets the stored identity of the domain event, used to resolve its type on deserialization:
    /// the <see cref="MMCA.Common.Domain.Attributes.EventNameAttribute"/> name when the event
    /// declares one, otherwise its assembly-qualified type name.
    /// </summary>
    public required string EventType { get; init; }

    /// <summary>Gets the JSON-serialized domain event payload.</summary>
    public required string Payload { get; init; }

    /// <summary>Gets the UTC timestamp when the domain event was raised.</summary>
    public DateTime OccurredOn { get; init; }

    /// <summary>Gets or sets the UTC timestamp when the event was successfully dispatched. Null indicates pending.</summary>
    public DateTime? ProcessedOn { get; set; }

    /// <summary>Gets or sets the number of dispatch attempts by the outbox processor.</summary>
    public int RetryCount { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp until which this row is leased to one processor replica.
    /// Rows with an unexpired lease are skipped by other replicas' polls, making scale-out safe
    /// by construction (without the lease, two replicas would drain the same rows and
    /// double-dispatch every event). Null or expired means unclaimed.
    /// </summary>
    public DateTime? LockedUntil { get; set; }

    /// <summary>
    /// Gets or sets the claim token written together with <see cref="LockedUntil"/>; the claiming
    /// replica processes only rows carrying its own token, so a race between two claim updates
    /// cannot hand the same row to both.
    /// </summary>
    public Guid? LockToken { get; set; }

    /// <summary>Gets or sets the last error message from a failed dispatch attempt.</summary>
    public string? LastError { get; set; }

    /// <summary>
    /// Gets or sets the UTC instant the processor abandoned this row, or <see langword="null"/> while
    /// it is still pending (or once it is processed). A dead-lettered row is never claimed again
    /// until an operator replays it through <c>IOutboxAdministration.ReplayDeadLettersAsync</c>,
    /// which clears this column and <see cref="DeadLetterReason"/>.
    /// <para>
    /// An explicit state rather than a reading of <see cref="RetryCount"/> against
    /// <c>Outbox:MaxRetries</c>: with an implicit rule, raising the setting would silently replay every
    /// dead letter the old value had produced, and lowering it would silently abandon rows that were
    /// still pending. The setting only decides WHEN a failing row is abandoned; whether a row IS
    /// abandoned is recorded on the row. The dead-letter retention window runs from this stamp.
    /// </para>
    /// </summary>
    public DateTime? DeadLetteredOn { get; set; }

    /// <summary>
    /// Gets or sets why the row was abandoned, the same value the <c>outbox.dead_letter.count</c>
    /// metric is tagged with (<c>retries_exhausted</c> or <c>type_unresolvable</c>), or
    /// <see langword="null"/> while the row is not dead-lettered. The failure itself stays in
    /// <see cref="LastError"/>.
    /// </summary>
    public string? DeadLetterReason { get; set; }

    /// <summary>Gets the W3C trace ID captured when the domain event was raised, for distributed tracing correlation.</summary>
    public string? TraceId { get; init; }

    /// <summary>Gets the W3C span ID captured when the domain event was raised, for distributed tracing correlation.</summary>
    public string? SpanId { get; init; }

    /// <summary>
    /// Gets the W3C trace flags (<see cref="ActivityTraceFlags"/>) of the activity current when the
    /// domain event was raised: the request's sampling decision. The processor rebuilds the parent
    /// context with these flags, so a parent-based sampler exports the delivery span only when the
    /// request itself was sampled. Null (no ambient activity, or a row written before this column
    /// existed) reads as not sampled.
    /// </summary>
    public byte? TraceFlags { get; init; }

    /// <summary>
    /// Gets the ordered-delivery key copied from an event implementing
    /// <see cref="IHasOrderingKey"/>, or <see langword="null"/> for the unordered default.
    /// <para>
    /// A row carrying a key is not claimed while an earlier unprocessed, non-dead-lettered row with
    /// the same key exists in the same data source, so events for one aggregate reach the bus in the
    /// order they were raised even across batches and across processor replicas. See
    /// <see cref="IHasOrderingKey"/> for the head-of-line blocking this implies.
    /// </para>
    /// </summary>
    public string? OrderingKey { get; init; }

    /// <summary>
    /// Gets the tenant the raising scope was resolved to, restored around delivery so a handler
    /// reads and writes the same tenant's rows the raising request did. Null for a tenant-less host
    /// and for every row written before this column existed.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Gets the id of the user who raised the event, restored onto the delivery scope's
    /// <c>ICurrentUserService</c> so an authorization check and the audit stamps see the same
    /// principal a synchronous dispatch would have seen. Null for system-raised events.
    /// </summary>
    public UserIdentifierType? UserId { get; init; }

    /// <summary>
    /// Gets the raising user's roles, stored as a comma-separated list and restored as role claims
    /// at delivery time. Empty or null means the delivery runs unauthenticated.
    /// </summary>
    public string? UserRoles { get; init; }

    /// <summary>
    /// Gets the raising user's permission claims, stored as a JSON array of strings (a
    /// JSON object when they carry view-as claims or a signature) and restored as
    /// <c>permission</c> claims at delivery time, so a handler authorizing on a claim-only grant sees
    /// what the raising request saw. Unbounded and never truncated. Null when the user held none.
    /// </summary>
    public string? UserPermissions { get; init; }

    /// <summary>
    /// Gets the correlation id of the request that raised the event, so the delivery (a poll cycle
    /// later, on another thread and possibly in another process) can be tied back to the interaction
    /// that produced it.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Creates an <see cref="OutboxMessage"/> from a domain event, serializing it as JSON.
    /// </summary>
    /// <remarks>
    /// The stored <see cref="EventType"/> is the event's
    /// <see cref="MMCA.Common.Domain.Attributes.EventNameAttribute"/> name when it declares one, and
    /// its assembly-qualified name otherwise. Both lookups are cached per type by
    /// <see cref="EventNameResolver"/>, so annotating an event costs nothing per message.
    /// </remarks>
    /// <param name="domainEvent">The domain event to persist.</param>
    /// <param name="origin">
    /// The ambient context to capture on the row. Defaulted, so a caller with nothing to capture
    /// keeps the single-argument call and stores nulls, exactly as every row written before these
    /// columns existed reads back.
    /// </param>
    /// <returns>A new outbox message ready for persistence.</returns>
    public static OutboxMessage FromDomainEvent(IDomainEvent domainEvent, OutboxOrigin origin = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);

        var type = domainEvent.GetType();
        var activity = Activity.Current;
        return new OutboxMessage
        {
            EventType = EventNameResolver.GetStorageName(type),
            Payload = JsonSerializer.Serialize(domainEvent, type, SerializerOptions),
            OccurredOn = domainEvent.DateOccurred,
            TraceId = activity?.TraceId.ToString(),
            SpanId = activity?.SpanId.ToString(),
            TraceFlags = activity is null ? null : (byte)activity.ActivityTraceFlags,
            TenantId = origin.TenantId,
            UserId = origin.UserId,
            UserRoles = origin.UserRoles,
            UserPermissions = origin.UserPermissions,
            CorrelationId = origin.CorrelationId,

            // Opt-in: an event that does not implement the contract keeps a null key and the
            // unordered behavior. A null returned by an implementing event opts that one instance
            // out, which is why the interface check cannot be replaced by a type-level flag.
            OrderingKey = (domainEvent as IHasOrderingKey)?.OrderingKey,
        };
    }

    /// <summary>
    /// Deserializes the stored payload back into a domain event instance.
    /// </summary>
    /// <remarks>
    /// The type is resolved from the stored <see cref="EventType"/> alone. An event that declares
    /// <see cref="MMCA.Common.Domain.Attributes.EventNameAttribute"/> stores that name, so a rename,
    /// namespace move, or assembly move leaves every row still resolvable; an event without one
    /// stores its assembly-qualified name and is resolvable for as long as that name holds.
    /// </remarks>
    /// <returns>The deserialized domain event, or <see langword="null"/> if the type cannot be resolved.</returns>
    public IDomainEvent? DeserializeEvent()
    {
        var type = ResolveEventType();
        if (type is null)
            return null;

        // Deserialize with the same options used by FromDomainEvent, so the read and the write can
        // never disagree about the payload's shape.
        return JsonSerializer.Deserialize(Payload, type, SerializerOptions) as IDomainEvent;
    }

    /// <summary>Whether a stored event name currently has a cached resolution (a test hook).</summary>
    /// <param name="storedName">The stored <see cref="EventType"/> value.</param>
    /// <returns><see langword="true"/> when the name is in the resolution cache.</returns>
    internal static bool IsEventTypeCached(string storedName) => EventTypeCache.ContainsKey(storedName);

    /// <summary>
    /// Resolves the stored <see cref="EventType"/> to a CLR type: as a CLR name first, then as an
    /// <see cref="MMCA.Common.Domain.Attributes.EventNameAttribute"/> identity. A successful
    /// resolution caches under the stored name; a failure does not, so the one-shot retry the
    /// processor grants an unresolvable row really scans again.
    /// </summary>
    /// <returns>The resolved type, or <see langword="null"/> when the stored name matches nothing or names a type that is not an event type.</returns>
    private Type? ResolveEventType() => ResolveStoredEventType(EventType);

    /// <summary>
    /// Resolves a stored <see cref="EventType"/> value to a CLR type through the same cache and the
    /// same lookup order a row's own deserialization uses, so a caller deciding something about a
    /// stored name (the republish window keeps only integration events) sees exactly the type the
    /// processor would deliver.
    /// </summary>
    /// <param name="storedName">The stored <see cref="EventType"/> value.</param>
    /// <returns>The resolved type, or <see langword="null"/> when the stored name matches nothing or names a type that is not an event type.</returns>
    internal static Type? ResolveStoredEventType(string storedName)
    {
        if (EventTypeCache.TryGetValue(storedName, out var cached))
        {
            return cached;
        }

        // Order is load-bearing. Type.GetType stays first, so a row storing an assembly-qualified
        // name resolves by a direct lookup; the attribute scan only runs for a stored name that is
        // not a CLR name.
        var resolved = Type.GetType(storedName) ?? EventNameResolver.FindTypeByDeclaredName(storedName);

        // Only an event type is a valid resolution. A stored name naming any other type (a tampered
        // row, a restored foreign backup) is treated as unresolvable, so the payload is never
        // materialized into it, the row dead-letters as type_unresolvable, and nothing is cached.
        if (resolved is null || !typeof(IDomainEvent).IsAssignableFrom(resolved))
        {
            return null;
        }

        EventTypeCache[storedName] = resolved;
        return resolved;
    }
}
