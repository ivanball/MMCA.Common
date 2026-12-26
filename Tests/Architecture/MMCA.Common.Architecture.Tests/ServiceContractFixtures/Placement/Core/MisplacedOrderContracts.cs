using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.ServiceContractFixtures.Placement.Core;

/// <summary>
/// A published contract declared at the root namespace of a producer layer. It exposes only
/// primitives, so where it lives is the only thing wrong with it: the purity rule must flag it.
/// </summary>
[ServiceContract]
public interface IMisplacedOrderContract
{
    string StatusOf(int id);
}

/// <summary>An ordinary interface of the producer layer: not published, so the rule must pass it.</summary>
public interface IUnmarkedOrderLookup
{
    string StatusOf(int id);
}
