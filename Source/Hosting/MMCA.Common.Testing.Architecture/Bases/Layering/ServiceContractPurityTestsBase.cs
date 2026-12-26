namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Purity fitness function for the <c>[ServiceContract]</c> wire surface: a type marked as part of a
/// published service contract (ADR-007) must not depend on the producing service's Domain, Application
/// or Infrastructure, nor be declared in one of those layers' namespaces, so a consumer takes the
/// contract package without taking the producer's internals.
/// The marker itself is mandatory on every module interface a gRPC adapter serves.
/// </summary>
/// <remarks>
/// The purity rule is attribute-driven, not <see cref="Layer.Contracts"/>-driven: it scans every assembly
/// the map registers for types carrying the marker, wherever those types live. The marker rule supplies
/// what that depends on: it reads the adapters in the <see cref="Layer.Contracts"/> assemblies and
/// requires the marker on each module Shared interface they implement, so register those assemblies in
/// the map (it fails when marked interfaces exist and no such assembly is registered).
/// <para>
/// Honest about the vacuous case, like <see cref="ProtoContractTestsBase"/>: a repo that marks no type
/// yet (MMCA.Common itself ships no <c>[ServiceContract]</c> type) passes without asserting anything.
/// The value is the ratchet: the invariant is enforced from the first marked type onward, with no test
/// to remember to write. It complements, and does not replace, the transport- and layer-purity rules
/// (ADR-015) that guard the same boundary from the layer side.
/// </para>
/// </remarks>
public abstract class ServiceContractPurityTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    [Fact]
    public void ServiceContracts_ShouldNotDependOn_ServiceInternals() =>
        ArchitectureRules.ServiceContractsDoNotDependOnServiceInternals(Map);

    [Fact]
    public void ServedInterfaces_ShouldCarry_ServiceContract() =>
        ArchitectureRules.ServedInterfacesCarryServiceContract(Map);
}
