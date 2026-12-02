using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.DomainEvents;

namespace MMCA.Common.Architecture.Tests.EventNameFixtures.DomainEvents;

/// <summary>
/// A deliberately BAD pair for <c>ArchitectureRules.EventNamesAreUnique</c>: this event and
/// <see cref="FixtureEventNameCollidingSecondEvent"/> declare the same <c>[EventName]</c>, so the
/// outbox would resolve one event's rows to the other type, and the rule must name both. They are
/// domain events (the attribute applies to both kinds and the rule scans both) so that they stay out
/// of the integration-event contract snapshot other fixtures in this assembly pin.
/// </summary>
/// <param name="Reference">A plain member.</param>
[EventName("Fixture.EventNameCollision.v1")]
internal sealed record FixtureEventNameCollidingFirstEvent(string Reference) : BaseDomainEvent;

/// <summary>The second half of the colliding pair; see <see cref="FixtureEventNameCollidingFirstEvent"/>.</summary>
/// <param name="Count">A plain member.</param>
[EventName("Fixture.EventNameCollision.v1")]
internal sealed record FixtureEventNameCollidingSecondEvent(int Count) : BaseDomainEvent;
