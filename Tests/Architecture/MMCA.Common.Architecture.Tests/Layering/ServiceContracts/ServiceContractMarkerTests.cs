using System.Reflection.Emit;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Layering.ServiceContracts;

/// <summary>
/// <c>[ServiceContract]</c> is mandatory on what an adapter serves: a module's Shared interface that a
/// class in a <c>*.Contracts</c> assembly implements crosses a process boundary, so it carries the
/// marker the purity rules key on. Each case runs every fact a consumer inherits from
/// <see cref="ServiceContractPurityTestsBase"/>, so the requirement reaches a repo through the base it
/// already subclasses.
/// </summary>
/// <remarks>The layers are emitted into runtime assemblies, one set per case.</remarks>
public sealed class ServiceContractMarkerTests
{
    [Fact]
    public void ServedSharedInterfaceWithoutTheMarker_IsReportedByName()
    {
        var shared = Interfaces("Orders.Shared", ("IOrderLookupService", false), ("IOrderExportService", true));
        var contracts = Adapters("Orders.Contracts", shared);

        var message = RunFacts(Module(Layer.Shared, shared), Module(Layer.Contracts, contracts))
            .Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("Orders.Shared.IOrderLookupService");
        message.Should().NotContain("Orders.Shared.IOrderExportService", "that one carries the marker");
    }

    [Fact]
    public void ServedSharedInterfaceWithTheMarker_Passes()
    {
        var shared = Interfaces("Orders.Shared", ("IOrderExportService", true));

        RunFacts(Module(Layer.Shared, shared), Module(Layer.Contracts, Adapters("Orders.Contracts", shared)))
            .Should().NotThrow();
    }

    [Fact]
    public void ServedInterfaceOfTheFramework_IsNotReported()
    {
        // The framework's own Shared assembly is mapped with no module; an unmapped one is the same case.
        var framework = Interfaces("MMCA.Common.Shared", ("ILivePublisher", false));
        var unmapped = Interfaces("Vendor.Abstractions", ("IVendorClient", false));
        var shared = Interfaces("Orders.Shared", ("IOrderExportService", true));

        RunFacts(
            new LayerRef(string.Empty, Layer.Shared, framework, "MMCA.Common.Shared"),
            Module(Layer.Shared, shared),
            Module(Layer.Contracts, Adapters("Orders.Contracts", framework, unmapped, shared)))
            .Should().NotThrow("only a module's own Shared interfaces are its published surface");
    }

    [Fact]
    public void SharedInterfaceNoAdapterServes_IsNotReported()
    {
        var served = Interfaces("Orders.Shared", ("IOrderExportService", true));
        var inProcess = Interfaces("Billing.Shared", ("IInvoiceFormatter", false));

        RunFacts(
            Module(Layer.Shared, served),
            Module(Layer.Shared, inProcess, "Billing"),
            Module(Layer.Contracts, Adapters("Orders.Contracts", served)))
            .Should().NotThrow("an interface no adapter serves never leaves the process");
    }

    [Fact]
    public void MapWithNoContractsAssembly_FailsOnlyWhenAModuleInterfaceIsMarked_NamingTheAssembliesToRegister()
    {
        RunFacts(Module(Layer.Shared, Interfaces("Orders.Shared", ("IOrderLookupService", false))))
            .Should().NotThrow("a repo that extracted nothing has no adapter to register");

        RunFacts(Module(Layer.Shared, Interfaces("Orders.Shared", ("IOrderExportService", true))))
            .Should().Throw<XunitException>("a map that hides the adapters would pass without checking anything")
            .Which.Message.Should().Contain(".Contracts");
    }

    /// <summary>Runs every fact the base hands its subclasses, over a map of <paramref name="layers"/>.</summary>
    private static Action RunFacts(params LayerRef[] layers) => () =>
    {
        var probe = new Probe(new FixtureMap(layers));
        var facts = typeof(ServiceContractPurityTestsBase)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => method.IsDefined(typeof(FactAttribute), inherit: true));

        foreach (var fact in facts)
        {
            fact.CreateDelegate<Action>(probe)();
        }
    };

    private static LayerRef Module(Layer layer, Assembly assembly, string module = "Orders") =>
        new(module, layer, assembly, $"{module}.{layer}");

    private static ModuleBuilder NewAssembly(string name) =>
        AssemblyBuilder.DefineDynamicAssembly(new AssemblyName($"{name}.{Guid.NewGuid():N}"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule(name);

    private static Assembly Interfaces(string rootNamespace, params (string Name, bool Marked)[] interfaces)
    {
        var module = NewAssembly(rootNamespace);
        foreach (var (name, marked) in interfaces)
        {
            var type = module.DefineType($"{rootNamespace}.{name}", TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
            if (marked)
            {
                type.SetCustomAttribute(new CustomAttributeBuilder(typeof(ServiceContractAttribute).GetConstructor(Type.EmptyTypes)!, []));
            }

            type.CreateType();
        }

        return module.GetTypes()[0].Assembly;
    }

    /// <summary>Emits one non-public adapter per interface of <paramref name="served"/>, as a gRPC adapter is.</summary>
    private static Assembly Adapters(string rootNamespace, params Assembly[] served)
    {
        var module = NewAssembly(rootNamespace);
        foreach (var contract in served.SelectMany(assembly => assembly.GetTypes()))
        {
            module.DefineType($"{rootNamespace}.{contract.Name[1..]}GrpcAdapter", TypeAttributes.Sealed, typeof(object), [contract]).CreateType();
        }

        return module.GetTypes()[0].Assembly;
    }

    private sealed class FixtureMap(LayerRef[] layers) : ArchitectureMapBase
    {
        public override string RepoToken => "Fixture";

        protected override IEnumerable<LayerRef> DefineLayers() => layers;
    }

    private sealed class Probe(IArchitectureMap map) : ServiceContractPurityTestsBase
    {
        protected override IArchitectureMap Map => map;
    }
}
