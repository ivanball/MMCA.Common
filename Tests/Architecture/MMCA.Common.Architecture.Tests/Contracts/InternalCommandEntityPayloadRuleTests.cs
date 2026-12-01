using MMCA.Common.Architecture.Tests.PayloadPurityFixtures.InternalCommands;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Contracts;

/// <summary>
/// Adversarial coverage for <see cref="ArchitectureRules.InternalCommandPayloadsHoldNoEntities"/>, the
/// internal-command twin of the G4-5 event rule, which <see cref="EventConventionTestsBase"/> runs for
/// every consumer. The internal-command serializer refuses a reference cycle at schedule time instead
/// of silently nulling it, and an entity graph is how a command payload acquires one, so the rule
/// fails the build before the first schedule would. It is pointed at THIS test assembly, whose
/// fixtures hold an entity directly and one level down beside an identifier-only command: the first
/// two must be named, the third must not. The framework's own commands are covered by
/// <see cref="EventVersioningConventionTests"/>, which inherits the fact.
/// </summary>
public sealed class InternalCommandEntityPayloadRuleTests
{
    [Fact]
    public void InternalCommandHoldingAnEntity_IsFlagged()
    {
        var act = () => ArchitectureRules.InternalCommandPayloadsHoldNoEntities(new FixtureProbeMap());

        var message = act.Should().Throw<Exception>().Which.Message;

        message.Should().Contain(
            $"{nameof(FixtureEntityHoldingInternalCommand)}.{nameof(FixtureEntityHoldingInternalCommand.Order)}",
            "an entity directly on the persisted payload is the plainest form of the mistake");
        message.Should().Contain(
            $"{nameof(FixtureLeakingInternalCommand)}.{nameof(FixtureLeakingInternalCommand.Payload)}.{nameof(FixtureLeakedCommandPayload.Entity)}",
            "burying the entity in a nested payload record hides it without removing it");
    }

    [Fact]
    public void InternalCommandWithIdentifiersOnly_IsNotFlagged()
    {
        var act = () => ArchitectureRules.InternalCommandPayloadsHoldNoEntities(new FixtureProbeMap());

        act.Should().Throw<Exception>().Which.Message
            .Should().NotContain(
                nameof(FixtureCleanInternalCommand),
                "a command that carries an identifier and reloads the aggregate is exactly what the rule asks for");
    }

    [Fact]
    public void FrameworkInternalCommands_HoldNoEntities() =>
        FluentActions.Invoking(() => ArchitectureRules.InternalCommandPayloadsHoldNoEntities(new CommonArchitectureMap()))
            .Should().NotThrow("every internal command MMCA.Common ships carries identifiers and primitives only");

    /// <summary>A module-less map over this test assembly, so every fixture command is scanned.</summary>
    private sealed class FixtureProbeMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
            [Framework(Layer.Application, typeof(FixtureEntityHoldingInternalCommand).Assembly)];
    }
}
