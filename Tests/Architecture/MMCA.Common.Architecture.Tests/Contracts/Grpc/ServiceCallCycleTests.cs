using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Contracts.Grpc;

/// <summary>
/// Self-tests for the synchronous service call graph (C14): building the graph from source
/// (<see cref="ArchitectureRules.BuildServiceCallGraph"/>), finding its cycles in canonical rotation,
/// and the allow-list rule that fails on an unapproved, stale or unexplained cycle.
/// </summary>
public sealed class ServiceCallCycleTests
{
    [Fact]
    public void FindCycles_ReportsATwoCycleOnce()
    {
        var graph = Graph(("Billing", ["Orders"]), ("Orders", ["Billing"]));

        ArchitectureRules.FindServiceCallCycles(graph).Should().Equal("Billing -> Orders -> Billing");
    }

    [Fact]
    public void FindCycles_ReportsAThreeCycleOnceInCanonicalRotation()
    {
        // Declared starting at Orders; the canonical form starts at the ordinally smallest service.
        var graph = Graph(
            ("Orders", ["Billing"]),
            ("Billing", ["Catalog"]),
            ("Catalog", ["Orders"]));

        ArchitectureRules.FindServiceCallCycles(graph).Should().Equal("Billing -> Catalog -> Orders -> Billing");
    }

    [Fact]
    public void FindCycles_ReportsEachCycleOfAGraphWithTwo()
    {
        var graph = Graph(
            ("A", ["B"]),
            ("B", ["A", "C"]),
            ("C", ["D"]),
            ("D", ["B"]));

        ArchitectureRules.FindServiceCallCycles(graph).Should().Equal(
            "A -> B -> A",
            "B -> C -> D -> B");
    }

    [Fact]
    public void FindCycles_IgnoresAnAcyclicGraph()
    {
        var graph = Graph(
            ("Orders", ["Billing", "Catalog"]),
            ("Billing", ["Catalog"]),
            ("Catalog", []));

        ArchitectureRules.FindServiceCallCycles(graph).Should().BeEmpty();
    }

    [Fact]
    public void FindCycles_HandlesACalleeThatIsNotAKey()
    {
        var graph = Graph(("Orders", ["Payments"]));

        ArchitectureRules.FindServiceCallCycles(graph).Should().BeEmpty();
    }

    [Fact]
    public void Assert_PassesOnAnAcyclicGraph()
    {
        var act = () => ArchitectureRules.AssertNoUnapprovedServiceCallCycles(
            Graph(("Orders", ["Billing"]), ("Billing", [])), Allowed());

        act.Should().NotThrow();
    }

    [Fact]
    public void Assert_FailsOnAnUnapprovedCycle()
    {
        var act = () => ArchitectureRules.AssertNoUnapprovedServiceCallCycles(
            Graph(("Billing", ["Orders"]), ("Orders", ["Billing"])), Allowed());

        act.Should().Throw<Exception>().Which.Message.Should().Contain("Billing -> Orders -> Billing");
    }

    [Fact]
    public void Assert_PassesOnACycleAllowedWithAReason()
    {
        var act = () => ArchitectureRules.AssertNoUnapprovedServiceCallCycles(
            Graph(("Billing", ["Orders"]), ("Orders", ["Billing"])),
            Allowed(("Billing -> Orders -> Billing", "refund lookup until the event lands")));

        act.Should().NotThrow();
    }

    [Fact]
    public void Assert_FailsOnAStaleAllowedCycle()
    {
        var act = () => ArchitectureRules.AssertNoUnapprovedServiceCallCycles(
            Graph(("Orders", ["Billing"]), ("Billing", [])),
            Allowed(("Billing -> Orders -> Billing", "refund lookup until the event lands")));

        act.Should().Throw<Exception>().Which.Message.Should().Contain(
            "Billing -> Orders -> Billing", "an allow-list entry for a cycle that is gone must be removed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Assert_FailsOnAnAllowedCycleWithABlankReason(string reason)
    {
        var act = () => ArchitectureRules.AssertNoUnapprovedServiceCallCycles(
            Graph(("Billing", ["Orders"]), ("Orders", ["Billing"])),
            Allowed(("Billing -> Orders -> Billing", reason)));

        act.Should().Throw<Exception>().Which.Message.Should().Contain("Billing -> Orders -> Billing");
    }

    [Fact]
    public void BuildGraph_ReadsEdgesFromClientRegistrationCalls()
    {
        using var repo = ServiceRepo();

        var graph = ArchitectureRules.BuildServiceCallGraph(repo.Root, Hosts(), Contracts());

        graph.Keys.Should().BeEquivalentTo("Billing", "Orders");
        graph["Orders"].Should().ContainSingle().Which.Should().Be("Billing", "Orders' host calls AddBillingClient, which Billing's contracts own");
    }

    [Fact]
    public void BuildGraph_DropsSelfCalls()
    {
        using var repo = ServiceRepo();

        var graph = ArchitectureRules.BuildServiceCallGraph(repo.Root, Hosts(), Contracts());

        graph["Orders"].Should().NotContain("Orders", "a host registering its own client is not a call to another service");
    }

    [Fact]
    public void BuildGraph_IgnoresBuildOutput()
    {
        using var repo = ServiceRepo();

        var graph = ArchitectureRules.BuildServiceCallGraph(repo.Root, Hosts(), Contracts());

        graph["Billing"].Should().BeEmpty("the only Billing call to AddOrdersClient is under bin/ and obj/");
    }

    [Fact]
    public void BuildGraph_IgnoresAnAddClientMethodThatRegistersNoTypedGrpcClient()
    {
        using var repo = ServiceRepo()
            .Write(
                "Source/Services/Billing.Contracts/AuditRegistration.cs",
                "public static class AuditRegistration { public static IServiceCollection AddAuditClient(this IServiceCollection services) => services; }")
            .Write("Source/Services/Orders.Service/Audit.cs", "class Audit { void M(IServiceCollection s) => s.AddAuditClient(); }");

        var graph = ArchitectureRules.BuildServiceCallGraph(repo.Root, Hosts(), Contracts());

        graph["Orders"].Should().ContainSingle().Which.Should().Be("Billing", "AddAuditClient is in a file with no AddTypedGrpcClient, so it is not a typed client");
    }

    [Fact]
    public void BuildGraph_ACycleInSourceFailsTheRule()
    {
        using var repo = ServiceRepo()
            .Write("Source/Services/Billing.Service/Program.cs", "builder.Services.AddOrdersClient();");

        var graph = ArchitectureRules.BuildServiceCallGraph(repo.Root, Hosts(), Contracts());

        graph["Billing"].Should().Equal("Orders");
        ArchitectureRules.FindServiceCallCycles(graph).Should().Equal("Billing -> Orders -> Billing");
    }

    // Concatenated strings (no multi-line raw literal) to stay clear of MA0136.
    private static TempRepo ServiceRepo() => new TempRepo()
        .Write(
            "Source/Services/Billing.Contracts/BillingClientRegistration.cs",
            "public static class BillingClientRegistration\n{\n"
            + "    public static IServiceCollection AddBillingClient(this IServiceCollection services, Uri address) =>\n"
            + "        services.AddTypedGrpcClient<BillingService.BillingServiceClient>(address);\n}\n")
        .Write(
            "Source/Services/Orders.Contracts/OrdersClientRegistration.cs",
            "public static class OrdersClientRegistration\n{\n"
            + "    public static IServiceCollection AddOrdersClient (this IServiceCollection services, Uri address) =>\n"
            + "        services.AddTypedGrpcClient<OrdersService.OrdersServiceClient>(address);\n}\n")
        .Write(
            "Source/Services/Orders.Service/Program.cs",
            "builder.Services\n    .AddBillingClient(billingAddress)\n    .AddOrdersClient(selfAddress);\n")
        .Write("Source/Services/Billing.Service/Program.cs", "var app = builder.Build();")
        .Write("Source/Services/Billing.Service/bin/Debug/Generated.cs", "services.AddOrdersClient(address);")
        .Write("Source/Services/Billing.Service/obj/Generated.cs", "services.AddOrdersClient(address);");

    private static Dictionary<string, string> Hosts() => new(StringComparer.Ordinal)
    {
        ["Orders"] = "Source/Services/Orders.Service",
        ["Billing"] = "Source/Services/Billing.Service",
    };

    private static Dictionary<string, string> Contracts() => new(StringComparer.Ordinal)
    {
        ["Orders"] = "Source/Services/Orders.Contracts",
        ["Billing"] = "Source/Services/Billing.Contracts",
    };

    private static Dictionary<string, IReadOnlyList<string>> Graph(params (string Caller, string[] Callees)[] edges) =>
        edges.ToDictionary(static e => e.Caller, static e => (IReadOnlyList<string>)e.Callees, StringComparer.Ordinal);

    private static Dictionary<string, string> Allowed(params (string Cycle, string Reason)[] entries) =>
        entries.ToDictionary(static e => e.Cycle, static e => e.Reason, StringComparer.Ordinal);
}
