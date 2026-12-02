namespace MMCA.Common.Architecture.Tests.ServiceContractFixtures.Internals;

/// <summary>
/// Stands in for a producing service's internal (Domain, Application or Infrastructure) type, which a
/// published contract must never expose. The fixture map registers this namespace as a Domain root.
/// </summary>
public sealed class OrderAggregate
{
    public int Id { get; init; }
}
