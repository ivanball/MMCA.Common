using MMCA.Common.Architecture.Tests.ServiceContractFixtures.Internals;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.ServiceContractFixtures;

/// <summary>A published contract that leaks the producer's internal aggregate: the purity rule must flag it.</summary>
[ServiceContract]
public interface ILeakyOrderContract
{
    OrderAggregate Find(int id);
}

/// <summary>A published contract that exposes only primitives: the purity rule must pass it.</summary>
[ServiceContract]
public interface IOrderStatusContract
{
    string StatusOf(int id);
}

/// <summary>A public class serving a contract: the implementation rule must flag it.</summary>
public sealed class PublicOrderStatusService : IOrderStatusContract
{
    public string StatusOf(int id) => "Open";
}

/// <summary>A non-public class serving a contract: the implementation rule must pass it.</summary>
internal sealed class InternalLeakyOrderService : ILeakyOrderContract
{
    public OrderAggregate Find(int id) => new() { Id = id };
}

/// <summary>An abstract public base serving a contract is a deliberate extension point and passes.</summary>
public abstract class OrderStatusServiceBase : IOrderStatusContract
{
    public abstract string StatusOf(int id);
}
