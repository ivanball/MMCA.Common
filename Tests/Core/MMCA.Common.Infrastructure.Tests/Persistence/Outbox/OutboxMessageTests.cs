using System.Diagnostics;
using AwesomeAssertions;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.Outbox;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Outbox;

/// <summary>
/// Tests for <see cref="OutboxMessage"/> covering creation from domain events,
/// serialization, deserialization, and edge cases.
/// </summary>
public sealed class OutboxMessageTests
{
    private sealed record TestDomainEvent : BaseDomainEvent;

    private sealed record TestDomainEventWithData(string Name, int Value) : BaseDomainEvent;

    private sealed record OrderedDomainEvent(string? Key) : BaseDomainEvent, IHasOrderingKey
    {
        public string? OrderingKey => Key;
    }

    [EventName(NamedEventIdentity)]
    private sealed record NamedDomainEvent(string Name) : BaseDomainEvent;

    /// <summary>A payload node that can point back at itself, so an event can carry a cycle.</summary>
    private sealed class CyclicNode
    {
        public string Name { get; set; } = string.Empty;

        public CyclicNode? Next { get; set; }
    }

    private sealed record CyclicPayloadEvent(CyclicNode Node) : BaseDomainEvent;

    private const string NamedEventIdentity = "MMCA.Tests.NamedDomainEvent.v1";

    // ── [EventName]: a stable stored identity instead of the CLR name ──
    [Fact]
    public void FromDomainEvent_StoresTheDeclaredName_WhenTheEventCarriesTheAttribute()
    {
        var message = OutboxMessage.FromDomainEvent(new NamedDomainEvent("Test"));

        message.EventType.Should().Be(NamedEventIdentity);
    }

    [Fact]
    public void FromDomainEvent_StoresTheAssemblyQualifiedName_WhenTheEventDoesNotOptIn()
    {
        var message = OutboxMessage.FromDomainEvent(new TestDomainEventWithData("Test", 42));

        message.EventType.Should().Be(typeof(TestDomainEventWithData).AssemblyQualifiedName);
    }

    [Fact]
    public void DeserializeEvent_RoundTripsAnEventStoredUnderItsDeclaredName()
    {
        var message = OutboxMessage.FromDomainEvent(new NamedDomainEvent("Hello"));

        message.DeserializeEvent().Should().BeOfType<NamedDomainEvent>()
            .Which.Name.Should().Be("Hello");
    }

    [Fact]
    public void DeserializeEvent_StillResolvesARowStoredUnderAnAssemblyQualifiedName()
    {
        // The pre-attribute path is untouched: Type.GetType runs first, so every row already in an
        // outbox table resolves exactly as it did before [EventName] existed.
        var message = new OutboxMessage
        {
            EventType = typeof(TestDomainEventWithData).AssemblyQualifiedName!,
            Payload = """{"Name":"Test","Value":42}""",
        };

        message.DeserializeEvent().Should().BeOfType<TestDomainEventWithData>()
            .Which.Value.Should().Be(42);
    }

    [Fact]
    public void DeserializeEvent_UnknownDeclaredName_ReturnsNull()
    {
        var message = new OutboxMessage
        {
            EventType = "MMCA.Tests.NoSuchDeclaredEvent.v1",
            Payload = """{"Name":"Test"}""",
        };

        message.DeserializeEvent().Should().BeNull();
    }

    [Fact]
    public void DeserializeEvent_CachesTheDeclaredNameLookup()
    {
        // Resolving a declared name scans the loaded assemblies once and caches the result under the
        // STORED name, shared by every message carrying it. The bound below is deliberately loose:
        // it passes with orders of magnitude to spare on the cached path, and a lost cache turns
        // each iteration back into a full assembly scan, which cannot fit inside it.
        var warmup = OutboxMessage.FromDomainEvent(new NamedDomainEvent("warm"));
        warmup.DeserializeEvent().Should().BeOfType<NamedDomainEvent>();
        OutboxMessage.IsEventTypeCached(NamedEventIdentity).Should().BeTrue("a successful resolution is cached");

        var message = new OutboxMessage
        {
            EventType = NamedEventIdentity,
            Payload = """{"Name":"cached"}""",
        };

        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            message.DeserializeEvent().Should().BeOfType<NamedDomainEvent>();
        }

        stopwatch.Stop();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    // -- M183: an unresolvable name is not cached, so the one-shot retry can still resolve it --
    [Fact]
    public void DeserializeEvent_DoesNotCacheAnUnresolvableName()
    {
        const string neverDeclared = "MMCA.Tests.Never.Declared.Name.v1";

        new OutboxMessage { EventType = neverDeclared, Payload = "{}" }.DeserializeEvent().Should().BeNull();

        OutboxMessage.IsEventTypeCached(neverDeclared).Should().BeFalse(
            "a cached null would make the retry for a late-loading assembly a guaranteed dead letter");
    }

    // -- EVT-101: a stored name naming a type that is not an event is unresolvable, so a tampered or
    // foreign row dead-letters as type_unresolvable instead of materializing its payload --
    [Fact]
    public void DeserializeEvent_NameOfANonEventType_ReturnsNullAndIsNotCached()
    {
        var foreignType = typeof(UriBuilder).AssemblyQualifiedName!;

        new OutboxMessage { EventType = foreignType, Payload = """{"Host":"example.invalid"}""" }
            .DeserializeEvent().Should().BeNull("the payload must never be materialized into a type outside the contract");

        OutboxMessage.IsEventTypeCached(foreignType).Should().BeFalse(
            "an out-of-contract resolution is a failure, and a failure is never cached");
        OutboxMessage.ResolveStoredEventType(foreignType).Should().BeNull(
            "the republish path resolves through the same rule");
    }

    // ── Ordering key ──
    [Fact]
    public void FromDomainEvent_CopiesTheOrderingKey_WhenTheEventDeclaresOne()
    {
        var message = OutboxMessage.FromDomainEvent(new OrderedDomainEvent("cart-42"));

        message.OrderingKey.Should().Be("cart-42");
    }

    [Fact]
    public void FromDomainEvent_LeavesTheOrderingKeyNull_WhenTheEventDoesNotOptIn()
    {
        OutboxMessage.FromDomainEvent(new TestDomainEvent()).OrderingKey.Should().BeNull();

        // An implementing event may still opt an individual instance out by returning null, which is
        // why the row copies the VALUE rather than a type-level flag.
        OutboxMessage.FromDomainEvent(new OrderedDomainEvent(null)).OrderingKey.Should().BeNull();
    }

    [Fact]
    public void DeserializeEvent_ReturnsNullForARetiredTypeName()
    {
        // A stored CLR name is only resolvable while that name exists: an event that may be renamed,
        // moved, or relocated later declares [EventName] before the row is written.
        var message = new OutboxMessage
        {
            EventType = "Gone.Namespace.GoneEvent, GoneAssembly",
            Payload = """{"Name":"Test","Value":42}""",
        };

        message.DeserializeEvent().Should().BeNull();
    }

    // ── FromDomainEvent ──
    [Fact]
    public void FromDomainEvent_SetsEventType()
    {
        var domainEvent = new TestDomainEvent();

        var message = OutboxMessage.FromDomainEvent(domainEvent);

        message.EventType.Should().Contain(nameof(TestDomainEvent));
    }

    [Fact]
    public void FromDomainEvent_SetsPayloadAsJson()
    {
        var domainEvent = new TestDomainEventWithData("Test", 42);

        var message = OutboxMessage.FromDomainEvent(domainEvent);

        message.Payload.Should().Contain("\"Name\":\"Test\"");
        message.Payload.Should().Contain("\"Value\":42");
    }

    [Fact]
    public void FromDomainEvent_SetsOccurredOn()
    {
        var domainEvent = new TestDomainEvent();

        var message = OutboxMessage.FromDomainEvent(domainEvent);

        message.OccurredOn.Should().Be(domainEvent.DateOccurred);
    }

    [Fact]
    public void FromDomainEvent_GeneratesUniqueIds()
    {
        var event1 = new TestDomainEvent();
        var event2 = new TestDomainEvent();

        var message1 = OutboxMessage.FromDomainEvent(event1);
        var message2 = OutboxMessage.FromDomainEvent(event2);

        message1.Id.Should().NotBe(message2.Id);
    }

    [Fact]
    public void FromDomainEvent_ProcessedOnIsNull()
    {
        var domainEvent = new TestDomainEvent();

        var message = OutboxMessage.FromDomainEvent(domainEvent);

        message.ProcessedOn.Should().BeNull();
    }

    [Fact]
    public void FromDomainEvent_RetryCountIsZero()
    {
        var domainEvent = new TestDomainEvent();

        var message = OutboxMessage.FromDomainEvent(domainEvent);

        message.RetryCount.Should().Be(0);
    }

    // -- G4-5: a cyclic payload is a broken contract, refused at write time --
    [Fact]
    public void FromDomainEvent_CyclicPayload_ThrowsJsonException()
    {
        // Ignoring the cycle used to write the back-reference as null: the row looked fine and the
        // consumer received an event with data silently missing. A cycle in an event contract is a
        // modelling error (usually an entity graph on the wire), so the write must fail loudly.
        var node = new CyclicNode { Name = "head" };
        node.Next = node;

        var act = () => OutboxMessage.FromDomainEvent(new CyclicPayloadEvent(node));

        act.Should().Throw<System.Text.Json.JsonException>();
    }

    [Fact]
    public void FromDomainEvent_NullArgument_Throws()
    {
        Action act = () => OutboxMessage.FromDomainEvent(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // ── DeserializeEvent ──
    [Fact]
    public void DeserializeEvent_RoundTrips_SimpleEvent()
    {
        var domainEvent = new TestDomainEvent();
        var message = OutboxMessage.FromDomainEvent(domainEvent);

        var deserialized = message.DeserializeEvent();

        deserialized.Should().NotBeNull();
        deserialized.Should().BeOfType<TestDomainEvent>();
    }

    [Fact]
    public void DeserializeEvent_RoundTrips_EventWithData()
    {
        var domainEvent = new TestDomainEventWithData("Hello", 99);
        var message = OutboxMessage.FromDomainEvent(domainEvent);

        var deserialized = message.DeserializeEvent();

        deserialized.Should().NotBeNull();
        var typed = deserialized.Should().BeOfType<TestDomainEventWithData>().Subject;
        typed.Name.Should().Be("Hello");
        typed.Value.Should().Be(99);
    }

    [Fact]
    public void DeserializeEvent_UnresolvableType_ReturnsNull()
    {
        var message = new OutboxMessage
        {
            EventType = "NonExistent.Namespace.FakeEvent, FakeAssembly",
            Payload = "{}",
            OccurredOn = DateTime.UtcNow
        };

        var result = message.DeserializeEvent();

        result.Should().BeNull();
    }

    // ── Mutable properties ──
    [Fact]
    public void ProcessedOn_CanBeSet()
    {
        var message = OutboxMessage.FromDomainEvent(new TestDomainEvent());
        var processedTime = DateTime.UtcNow;

        message.ProcessedOn = processedTime;

        message.ProcessedOn.Should().Be(processedTime);
    }

    [Fact]
    public void RetryCount_CanBeIncremented()
    {
        var message = OutboxMessage.FromDomainEvent(new TestDomainEvent());

        message.RetryCount = 3;

        message.RetryCount.Should().Be(3);
    }

    [Fact]
    public void LastError_CanBeSet()
    {
        var message = OutboxMessage.FromDomainEvent(new TestDomainEvent());

        message.LastError = "Connection timeout";

        message.LastError.Should().Be("Connection timeout");
    }

    // ── Ambient context: nothing captured is the default, so the single-argument call a caller
    //    with no scope makes keeps working and reads back exactly like a pre-upgrade row ──
    [Fact]
    public void FromDomainEvent_CapturesNothing_WhenNoOriginIsSupplied()
    {
        var message = OutboxMessage.FromDomainEvent(new TestDomainEvent());

        message.UserId.Should().BeNull();
        message.UserRoles.Should().BeNull();
        message.TenantId.Should().BeNull();
        message.CorrelationId.Should().BeNull();
    }

    [Fact]
    public void FromDomainEvent_StampsEveryValueOfTheSuppliedOrigin()
    {
        var origin = new OutboxOrigin(42, "Admin,Manager", null, "tenant-a", "correlation-1");

        var message = OutboxMessage.FromDomainEvent(new TestDomainEvent(), origin);

        message.UserId.Should().Be(42);
        message.UserRoles.Should().Be("Admin,Manager");
        message.TenantId.Should().Be("tenant-a");
        message.CorrelationId.Should().Be("correlation-1");
    }

    // ── The origin is additive: everything the row already carried is unaffected by it ──
    [Fact]
    public void FromDomainEvent_WithAnOrigin_StillStoresTheEventIdentityAndPayload()
    {
        var origin = new OutboxOrigin(7, null, null, null, "correlation-2");

        var message = OutboxMessage.FromDomainEvent(new NamedDomainEvent("Hello"), origin);

        message.EventType.Should().Be(NamedEventIdentity);
        message.DeserializeEvent().Should().BeOfType<NamedDomainEvent>()
            .Which.Name.Should().Be("Hello");
        message.UserRoles.Should().BeNull("a user holding no roles stores nothing rather than an empty string");
    }

    // -- The request's sampling decision rides on the row beside its trace and span ids, so the
    //    processor can rebuild the parent with the same flags (ADR-003, Amendment 2026-11-23) --
    [Theory]
    [InlineData(ActivityTraceFlags.Recorded)]
    [InlineData(ActivityTraceFlags.None)]
    public void FromDomainEvent_CapturesTheAmbientTraceFlags(ActivityTraceFlags flags)
    {
        using var activity = new Activity("raise").Start();
        activity.ActivityTraceFlags = flags;

        var message = OutboxMessage.FromDomainEvent(new TestDomainEvent());

        message.TraceId.Should().Be(activity.TraceId.ToString());
        message.SpanId.Should().Be(activity.SpanId.ToString());
        message.TraceFlags.Should().Be((byte)flags);
    }

    [Fact]
    public void FromDomainEvent_StoresNoTraceFlags_WhenNoActivityIsCurrent()
    {
        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            var message = OutboxMessage.FromDomainEvent(new TestDomainEvent());

            message.TraceId.Should().BeNull();
            message.TraceFlags.Should().BeNull("no ambient activity means no sampling decision to carry");
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    // MOD-106: the outbox hop and the broker hop serialize with ONE options instance, so a change to
    // either cannot leave the other writing a different shape.
    [Fact]
    public void BrokerWire_SerializesWithTheOutboxSerializerOptionsInstance() =>
        BrokerWire.JsonOptions.Should().BeSameAs(OutboxMessage.SerializerOptions);
}
