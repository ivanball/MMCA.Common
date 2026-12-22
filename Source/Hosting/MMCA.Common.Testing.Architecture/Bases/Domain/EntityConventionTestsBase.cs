namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// DDD entity/aggregate fitness functions: entities are sealed and live only in Domain, aggregate roots
/// are built through a static <c>Create(...)</c> factory returning <c>Result&lt;T&gt;</c> with no public
/// constructor, every domain/value-object <c>Create</c> factory returns <c>Result&lt;T&gt;</c>, entity
/// properties carry no public setter (mutation goes through named domain methods), and DTOs/requests
/// stay out of Domain and Infrastructure.
/// </summary>
public abstract class EntityConventionTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// Full names of the aggregate roots that deliberately have no <c>Create</c> factory because the
    /// application never creates one. Empty by default; an entry that names no aggregate root, or one
    /// that has a valid factory, fails as stale.
    /// </summary>
    protected virtual IReadOnlyCollection<string> AggregatesWithoutCreatePath => [];

    [Fact]
    public void Domain_ShouldExpose_AggregateRoots() => ArchitectureRules.DomainExposesAggregateRoots(Map);

    [Fact]
    public void AggregateRoots_ShouldHave_ResultReturningCreateFactory() =>
        ArchitectureRules.AggregateRootsHaveResultFactory(Map, AggregatesWithoutCreatePath);

    [Fact]
    public void AggregateRoots_ShouldHave_NoPublicConstructors() => ArchitectureRules.AggregateRootsHaveNoPublicConstructors(Map);

    [Fact]
    public void DomainFactories_ShouldReturn_Result() => ArchitectureRules.DomainFactoriesReturnResult(Map);

    [Fact]
    public void DomainEntities_ShouldBe_Sealed() => ArchitectureRules.DomainEntitiesAreSealed(Map);

    [Fact]
    public void DomainEntities_ShouldReside_InDomainLayer() => ArchitectureRules.EntitiesResideInDomainLayer(Map);

    [Fact]
    public void DomainEntityProperties_ShouldNotHave_PublicSetters() => ArchitectureRules.EntityPropertySettersAreNonPublic(Map);

    [Fact]
    public void DtosAndRequests_ShouldNotResideIn_DomainOrInfrastructure() => ArchitectureRules.DtosAndRequestsAreNotInDomainOrInfrastructure(Map);
}
