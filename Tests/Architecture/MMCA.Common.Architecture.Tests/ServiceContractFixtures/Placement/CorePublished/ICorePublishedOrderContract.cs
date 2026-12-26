using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.ServiceContractFixtures.Placement.CorePublished;

/// <summary>
/// A published contract whose namespace starts with the characters of the producer layer's root but is
/// a sibling of it, not a part of it: the purity rule must pass it.
/// </summary>
[ServiceContract]
public interface ICorePublishedOrderContract
{
    string StatusOf(int id);
}
