using MMCA.Common.Architecture.Tests.CqrsContractFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Contracts;

/// <summary>
/// Self-test for <see cref="CqrsContractTestsBase"/>: a subclass whose map points at THIS assembly,
/// whose <c>CqrsContractFixtures</c> compile a synthetic internal command handled with the wrong
/// result type, must fail and name both types, and must not name the internal command whose handler
/// agrees with its contract.
/// </summary>
public sealed class CqrsContractFitnessTests
{
    [Fact]
    public void InternalCommandWhoseHandlerReturnsResultOfInt_FailsTheBase()
    {
        var act = () => new FixtureCqrsContractTests().CqrsContracts_ShouldMatch_TheirHandlers();

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain(nameof(ReindexCatalogInternalCommand));
        message.Should().Contain(nameof(ReindexCatalogInternalCommandHandler));
    }

    [Fact]
    public void InternalCommandWhoseHandlerAgrees_IsNotFlagged()
    {
        var act = () => new FixtureCqrsContractTests().CqrsContracts_ShouldMatch_TheirHandlers();

        act.Should().Throw<XunitException>()
            .Which.Message.Should().NotContain(nameof(ArchiveCatalogInternalCommandHandler));
    }

    [Fact]
    public void FixtureMarkedRequests_SatisfyAFloorOfTwo()
    {
        var act = () => new FlooredFixtureCqrsContractTests(minimum: 2).CqrsContracts_AreDiscovered_GateIsNotVacuous();

        act.Should().NotThrow("the fixture assembly compiles at least the two marked internal commands");
    }

    [Fact]
    public void FloorAboveTheDiscoveredCount_FailsTheNonVacuityGuard()
    {
        var act = () => new FlooredFixtureCqrsContractTests(minimum: int.MaxValue).CqrsContracts_AreDiscovered_GateIsNotVacuous();

        act.Should().Throw<XunitException>().Which.Message.Should().Contain("marked requests");
    }

    [Fact]
    public void DefaultFloor_IsZero_SoAnEmptyMapStillPasses()
    {
        var act = () => new EmptyMapCqrsContractTests().CqrsContracts_AreDiscovered_GateIsNotVacuous();

        act.Should().NotThrow("the floor defaults to 0 and only a subclass that raises it opts in");
    }

    private sealed class FixtureCqrsContractTests : CqrsContractTestsBase
    {
        protected override IArchitectureMap Map { get; } = new FixtureModuleMap();
    }

    private sealed class FlooredFixtureCqrsContractTests(int minimum) : CqrsContractTestsBase
    {
        protected override IArchitectureMap Map { get; } = new FixtureModuleMap();

        protected override int MinimumContracts => minimum;
    }

    private sealed class EmptyMapCqrsContractTests : CqrsContractTestsBase
    {
        protected override IArchitectureMap Map { get; } = new EmptyMap();
    }

    private sealed class EmptyMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() => [];
    }

    private sealed class FixtureModuleMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Module("Catalog", Layer.Application, typeof(ReindexCatalogInternalCommand).Assembly),
        ];
    }
}
