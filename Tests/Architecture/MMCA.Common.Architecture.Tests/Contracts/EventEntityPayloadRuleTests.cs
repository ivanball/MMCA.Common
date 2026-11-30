using MMCA.Common.Architecture.Tests.PayloadPurityFixtures.IntegrationEvents;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Contracts;

/// <summary>
/// Adversarial coverage for <see cref="ArchitectureRules.IntegrationEventPayloadsHoldNoEntities"/>,
/// which <see cref="EventConventionTestsBase"/> runs for every consumer (G4-5). The outbox serializer
/// refuses a reference cycle instead of silently nulling it, and an entity graph on the wire is how
/// an event contract acquires one, so the rule fails the build before the first write would. It is
/// pointed at THIS test assembly, whose fixtures hold an entity directly and one level down beside a
/// primitives-only event: the first two must be named, the third must not. The framework's own
/// events are covered by <see cref="EventVersioningConventionTests"/>, which inherits the fact.
/// </summary>
public sealed class EventEntityPayloadRuleTests
{
    [Fact]
    public void EventHoldingAnEntity_IsFlagged()
    {
        var act = () => ArchitectureRules.IntegrationEventPayloadsHoldNoEntities(new FixtureProbeMap());

        var message = act.Should().Throw<Exception>().Which.Message;

        message.Should().Contain(
            $"{nameof(FixtureEntityHoldingEvent)}.{nameof(FixtureEntityHoldingEvent.Order)}",
            "an entity directly on the wire shape is the plainest form of the mistake");
        message.Should().Contain(
            $"{nameof(FixtureLeakingEvent)}.{nameof(FixtureLeakingEvent.Payload)}.{nameof(FixtureLeakedPayload.Entity)}",
            "burying the entity in a nested payload record hides it without removing it");
    }

    [Fact]
    public void EventWithPrimitivesOnly_IsNotFlagged()
    {
        var act = () => ArchitectureRules.IntegrationEventPayloadsHoldNoEntities(new FixtureProbeMap());

        act.Should().Throw<Exception>().Which.Message
            .Should().NotContain(
                nameof(FixtureCleanEvent),
                "an event whose payload is primitives only is exactly what the rule asks for");
    }

    [Fact]
    public void FrameworkEvents_HoldNoEntities() =>
        FluentActions.Invoking(() => ArchitectureRules.IntegrationEventPayloadsHoldNoEntities(new CommonArchitectureMap()))
            .Should().NotThrow("every integration event MMCA.Common ships carries primitives only");

    /// <summary>A module-less map over this test assembly, so every fixture event is scanned.</summary>
    private sealed class FixtureProbeMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
            [Framework(Layer.Shared, typeof(FixtureEntityHoldingEvent).Assembly)];
    }
}
