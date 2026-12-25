using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.ServiceContractFixtures.Placement.Core.Billing;

/// <summary>A published contract declared below the root namespace of a producer layer: the purity rule must flag it.</summary>
[ServiceContract]
public interface IMisplacedInvoiceContract
{
    decimal TotalOf(int id);
}
