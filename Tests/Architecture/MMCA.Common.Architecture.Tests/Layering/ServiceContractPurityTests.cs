using MMCA.Common.Architecture.Tests.ServiceContractFixtures;
using MMCA.Common.Architecture.Tests.ServiceContractFixtures.Internals;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Layering;

/// <summary>
/// <c>[ServiceContract]</c> purity rule (a published contract type must not reach into the producing
/// service's Domain/Application/Infrastructure), driven by the shared
/// <see cref="ServiceContractPurityTestsBase"/>. MMCA.Common marks no type today, so the inherited
/// framework run is a ratchet rather than an assertion; see the base for why the rule is
/// attribute-driven. The fixture facts below keep the rule honest: a map whose Domain root is the
/// namespace of <see cref="OrderAggregate"/> must flag the contract that exposes it, and must not flag
/// the contract that exposes only primitives.
/// </summary>
public sealed class ServiceContractPurityTests : ServiceContractPurityTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

    [Fact]
    public void ContractExposingAProducerInternal_IsFlagged()
    {
        var act = () => ArchitectureRules.ServiceContractsDoNotDependOnServiceInternals(new FixtureMap());

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain(nameof(ILeakyOrderContract));
        message.Should().NotContain(nameof(IOrderStatusContract), "a contract exposing only primitives is pure");
    }

    [Fact]
    public void MapWithNoInternalLayers_PassesWithoutScanning()
    {
        var act = () => ArchitectureRules.ServiceContractsDoNotDependOnServiceInternals(new SharedOnlyMap());

        act.Should().NotThrow("with no Domain, Application or Infrastructure root there is nothing a contract could leak");
    }

    /// <summary>The fixture assembly as a module's Shared layer, plus a Domain root at the fixture internals namespace.</summary>
    private sealed class FixtureMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            new LayerRef("Orders", Layer.Shared, typeof(ILeakyOrderContract).Assembly, typeof(ILeakyOrderContract).Namespace!),
            new LayerRef("Orders", Layer.Domain, typeof(OrderAggregate).Assembly, typeof(OrderAggregate).Namespace!),
        ];
    }

    private sealed class SharedOnlyMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            new LayerRef("Orders", Layer.Shared, typeof(ILeakyOrderContract).Assembly, typeof(ILeakyOrderContract).Namespace!),
        ];
    }
}
