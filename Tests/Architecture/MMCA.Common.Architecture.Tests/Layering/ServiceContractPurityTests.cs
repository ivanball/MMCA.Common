using MMCA.Common.Architecture.Tests.ServiceContractFixtures;
using MMCA.Common.Architecture.Tests.ServiceContractFixtures.Internals;
using MMCA.Common.Architecture.Tests.ServiceContractFixtures.Placement.Core;
using MMCA.Common.Architecture.Tests.ServiceContractFixtures.Placement.Core.Billing;
using MMCA.Common.Architecture.Tests.ServiceContractFixtures.Placement.CorePublished;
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
/// the contract that exposes only primitives. A contract declared inside a producer layer is reported
/// for where it lives, whatever it exposes.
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

    [Theory]
    [InlineData(Layer.Domain)]
    [InlineData(Layer.Application)]
    [InlineData(Layer.Infrastructure)]
    public void ContractDeclaredInsideAProducerLayer_IsFlagged_EvenWhenItExposesOnlyPrimitives(Layer producerLayer)
    {
        var act = () => ArchitectureRules.ServiceContractsDoNotDependOnServiceInternals(new PlacementMap(producerLayer));

        var message = act.Should().Throw<XunitException>(
            "a published contract belongs in a Contracts or Shared namespace, not inside the service it describes").Which.Message;
        message.Should().Contain(nameof(IMisplacedOrderContract), "it is declared at the layer's root namespace");
        message.Should().Contain(nameof(IMisplacedInvoiceContract), "it is declared below the layer's root namespace");
        message.Should().NotContain(nameof(ICorePublishedOrderContract), "its namespace only starts with the same characters");
        message.Should().NotContain(nameof(IOrderStatusContract), "it shares the assembly but is declared under the Shared root");
        message.Should().NotContain(nameof(IUnmarkedOrderLookup), "an interface without the marker is not a published contract");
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

    /// <summary>The fixture assembly as a Shared layer and as a producer layer rooted where the misplaced contracts live.</summary>
    private sealed class PlacementMap(Layer producerLayer) : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            new LayerRef("Orders", Layer.Shared, typeof(IOrderStatusContract).Assembly, typeof(IOrderStatusContract).Namespace!),
            new LayerRef("Orders", producerLayer, typeof(IMisplacedOrderContract).Assembly, typeof(IMisplacedOrderContract).Namespace!),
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
