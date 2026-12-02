using MMCA.Common.Architecture.Tests.ServiceContractFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Contracts;

/// <summary>
/// <c>[ServiceContract]</c> encapsulation rule (the class serving a published contract interface must
/// not be public), driven by the shared <see cref="ContractImplementationTestsBase"/>. MMCA.Common
/// marks no interface today, so the inherited framework run is a ratchet rather than an assertion; see
/// the base for why the rule is attribute-driven. The fixture facts below keep the rule honest over
/// this assembly's <c>ServiceContractFixtures</c>: a public implementation fails and is named, while a
/// non-public one, an abstract public base and an allow-listed public one pass.
/// </summary>
public sealed class ContractImplementationTests : ContractImplementationTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

    [Fact]
    public void PublicImplementationOfAContract_IsFlagged()
    {
        var act = () => ArchitectureRules.ServiceContractImplementationsAreNotPublic(new FixtureMap(), []);

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain(nameof(PublicOrderStatusService));
        message.Should().NotContain("InternalLeakyOrderService", "a non-public implementation is the intended shape");
        message.Should().NotContain(nameof(OrderStatusServiceBase), "an abstract base is an extension point, not a resolvable implementation");
    }

    [Fact]
    public void AllowListedPublicImplementation_Passes()
    {
        var act = () => ArchitectureRules.ServiceContractImplementationsAreNotPublic(
            new FixtureMap(), [typeof(PublicOrderStatusService).FullName!]);

        act.Should().NotThrow();
    }

    private sealed class FixtureMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            new LayerRef("Orders", Layer.Infrastructure, typeof(PublicOrderStatusService).Assembly, typeof(PublicOrderStatusService).Namespace!),
        ];
    }
}
