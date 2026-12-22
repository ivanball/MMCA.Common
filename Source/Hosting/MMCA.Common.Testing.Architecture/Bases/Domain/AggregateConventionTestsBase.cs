namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Minimal DDD aggregate fitness functions scoped to the whole Domain layer, for repos that have no
/// business modules: the Domain layer exposes aggregate roots, each is built via a static
/// <c>Create(...)</c> factory returning <c>Result&lt;T&gt;</c> with no public constructor, and the same
/// Result-returning factory convention holds for every domain/value-object <c>Create</c>.
/// Module-bearing repos use the fuller <see cref="EntityConventionTestsBase"/>; MMCA.Common runs
/// both, this one over its Domain layer and the fuller base through an architecture map that
/// registers the framework's own domain as a module.
/// </summary>
public abstract class AggregateConventionTestsBase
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
    public void AggregateRoots_ShouldHave_NoPublicConstructors() => ArchitectureRules.DomainAggregateRootsHaveNoPublicConstructors(Map);

    [Fact]
    public void DomainFactories_ShouldReturn_Result() => ArchitectureRules.DomainFactoriesReturnResult(Map);
}
