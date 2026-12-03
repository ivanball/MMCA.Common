namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Integration-event convention fitness functions (ADR-010): every concrete integration event inherits
/// <c>BaseIntegrationEvent</c>, declares an <c>int SchemaVersion</c>, carries a unique <c>[EventName]</c> (the
/// stable wire identity its outbox and inbox rows store), holds no entity on its wire shape (an entity
/// graph is how a contract acquires the reference cycle the outbox serializer refuses), and lives in a
/// <c>*.IntegrationEvents</c> namespace in the Shared layer. Internal commands are held to the same
/// no-entity rule, since their persisted payload is serialized the same way. The last two facts
/// police the upcasters that carry a retired contract forward (ADR-090); a repo with no upcasters
/// passes them vacuously.
/// </summary>
public abstract class EventConventionTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    [Fact]
    public void IntegrationEvents_ShouldDeclare_SchemaVersion() => ArchitectureRules.IntegrationEventsDeclareSchemaVersion(Map);

    [Fact]
    public void IntegrationEvents_ShouldInherit_BaseIntegrationEvent() => ArchitectureRules.IntegrationEventsInheritBaseIntegrationEvent(Map);

    [Fact]
    public void IntegrationEvents_ShouldDeclare_EventName() => ArchitectureRules.IntegrationEventsDeclareEventName(Map);

    /// <summary>
    /// The uniqueness twin of the rule above: the outbox resolves a stored name to the first type
    /// that declares it, so two events sharing one <c>[EventName]</c> misroute rows at runtime.
    /// </summary>
    [Fact]
    public void EventNames_ShouldBe_Unique() => ArchitectureRules.EventNamesAreUnique(Map);

    [Fact]
    public void IntegrationEvents_ShouldNotHold_Entities() => ArchitectureRules.IntegrationEventPayloadsHoldNoEntities(Map);

    /// <summary>
    /// The internal-command twin of the entity rule above: a scheduled command's payload is serialized
    /// with the same default reference handling, so an entity on it is the same reference-cycle hazard.
    /// </summary>
    [Fact]
    public void InternalCommands_ShouldNotHold_Entities() => ArchitectureRules.InternalCommandPayloadsHoldNoEntities(Map);

    [Fact]
    public void IntegrationEvents_ShouldResideIn_SharedIntegrationEventsNamespace() => ArchitectureRules.IntegrationEventsResideInSharedIntegrationEventsNamespace(Map);

    [Fact]
    public void EventUpcasters_ShouldHave_UniqueSourceTypes() => ArchitectureRules.EventUpcastersHaveUniqueSourceTypes(Map);

    [Fact]
    public void EventUpcasters_ShouldIncrease_SchemaVersion() => ArchitectureRules.EventUpcastersIncreaseSchemaVersion(Map);
}
