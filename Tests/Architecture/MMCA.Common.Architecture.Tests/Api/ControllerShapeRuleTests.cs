using System.Reflection.Emit;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Controllers;
using MMCA.Common.Architecture.Tests.ControllerConventionFixtures;
using MMCA.Common.Architecture.Tests.RuleShapeFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Api;

/// <summary>
/// Adversarial coverage for <c>ControllersAreSealed</c> and <c>ControllersInheritApiControllerBase</c>,
/// which Store and ADC run over their API layers. Both are pointed at THIS assembly, whose
/// <c>RuleShapeFixtures</c> compile a controller by name only, by base type only, sealed and unsealed,
/// on the framework base and on the raw ASP.NET one; the failure must name every violating shape and
/// none of the compliant ones.
/// </summary>
public sealed class ControllerShapeRuleTests
{
    private static readonly Assembly Fixtures = typeof(ShapeOrdersController).Assembly;

    // -- ControllersAreSealed --
    [Fact]
    public void UnsealedControllers_ByBaseTypeOrByName_AreFlagged()
    {
        var act = () => ArchitectureRules.ControllersAreSealed(Map(Module(Layer.Api, Fixtures)));

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain($"  - {typeof(ShapeOpenOrdersController).FullName}");
        message.Should().Contain($"  - {typeof(ShapeOpenReportsEndpoint).FullName}", "a ControllerBase subclass is a controller whatever its name");
        message.Should().Contain($"  - {typeof(ShapeOpenPlainController).FullName}", "the Controller suffix alone makes a controller");
        message.Should().Contain("controllers must be sealed");
        message.Should().NotContain(nameof(ShapeOrdersController), "a sealed controller is compliant");
        message.Should().NotContain(nameof(ShapeOpenRouteHelper), "an unsealed type that is no controller is not read");
    }

    [Fact]
    public void UnsealedControllers_InAFrameworkApiLayer_AreFlaggedToo()
    {
        var act = () => ArchitectureRules.ControllersAreSealed(Map(Framework(Layer.Api, Fixtures)));

        act.Should().Throw<XunitException>()
            .Which.Message.Should().Contain(nameof(ShapeOpenOrdersController), "the rule reads framework and module API layers alike");
    }

    [Fact]
    public void ControllersOutsideTheApiLayer_AndTheFrameworkApi_Pass()
    {
        var act = () => ArchitectureRules.ControllersAreSealed(Map(
            Module(Layer.Application, Fixtures),
            Framework(Layer.Api, typeof(Common.API.Controllers.ApiControllerBase).Assembly)));

        act.Should().NotThrow("only API layers are read, and every concrete framework controller is sealed");
    }

    // -- ControllersInheritApiControllerBase --
    [Fact]
    public void ControllerOnTheRawBase_IsFlagged_UnlessExempt()
    {
        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(Map(Module(Layer.Api, Fixtures)));

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain($"  - {typeof(ShapeRawController).FullName}");
        message.Should().Contain($"  - {typeof(ShapeWebhookController).FullName}", "nothing is exempt by default");
        message.Should().Contain("controllers must inherit ApiControllerBase/EntityControllerBase");
        message.Should().NotContain($"{typeof(ShapeOrdersController).FullName}", "ApiControllerBase is the expected base");
        message.Should().NotContain(
            nameof(BodyReadOverrideFixtureController),
            "EntityControllerBase is an accepted base as well");
    }

    [Fact]
    public void ExemptController_IsNotFlagged()
    {
        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(
            Map(Module(Layer.Api, Fixtures)),
            [typeof(ShapeWebhookController).FullName!]);

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().NotContain(nameof(ShapeWebhookController), "a controller listed by full name owns its own response semantics");
        message.Should().Contain(nameof(ShapeRawController), "the exemption is per type, not a blanket pass");
    }

    [Fact]
    public void StaleExemptions_NamingNoControllerOrAControllerOnTheFrameworkBase_AreFlagged()
    {
        const string ghost = "MMCA.Common.Shapes.Api.GhostController";
        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(
            Map(Module(Layer.Api, Fixtures)),
            [typeof(ShapeWebhookController).FullName!, ghost, typeof(ShapeOrdersController).FullName!]);

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain("ControllersExemptFromApiControllerBase");
        message.Should().Contain($"  - {ghost}", "an entry that names no controller is stale");
        message.Should().Contain(
            $"  - {typeof(ShapeOrdersController).FullName}",
            "an entry for a controller already on ApiControllerBase needs no exemption");
        message.Should().NotContain(nameof(ShapeWebhookController), "a raw-base controller is a real exemption");
    }

    [Fact]
    public void ControllerBase_IgnoresFrameworkApiLayers()
    {
        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(Map(Framework(Layer.Api, Fixtures)));

        act.Should().NotThrow("the rule reads module API layers only");
    }

    [Fact]
    public void ControllersOnAnyFrameworkControllerBase_NeedNoExemption()
    {
        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(Map(Module(Layer.Api, Fixtures)));

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain($"  - {typeof(ShapeRawController).FullName}", "a controller on the raw ASP.NET base is still flagged");
        message.Should().NotContain(
            nameof(ShapeOAuthController),
            "the external sign-in base ships with the framework and owns its responses");
        message.Should().NotContain(
            nameof(ShapeServiceInfoController),
            "the service discovery base ships with the framework and owns its responses");
    }

    [Fact]
    public void ExemptionsForControllersOnAFrameworkControllerBase_AreStale()
    {
        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(
            Map(Module(Layer.Api, Fixtures)),
            [
                typeof(ShapeRawController).FullName!,
                typeof(ShapeWebhookController).FullName!,
                typeof(ShapeOAuthController).FullName!,
                typeof(ShapeServiceInfoController).FullName!,
            ]);

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain("ControllersExemptFromApiControllerBase");
        message.Should().Contain($"  - {typeof(ShapeOAuthController).FullName}", "the framework base needs no exemption");
        message.Should().Contain($"  - {typeof(ShapeServiceInfoController).FullName}", "the framework base needs no exemption");
        message.Should().NotContain(nameof(ShapeRawController), "a raw-base controller is a real exemption");
        message.Should().NotContain(nameof(ShapeWebhookController), "a raw-base controller is a real exemption");
    }

    [Theory]
    [InlineData("Shop.Sales.API.Controllers.OAuthControllerBase", "the framework's simple name in an app namespace")]
    [InlineData("Shop.MMCA.Common.API.Controllers.OAuthControllerBase", "the framework's namespace as the tail of an app one")]
    [InlineData("MMCA.Common.API.ControllersLegacy.OAuthControllerBase", "a namespace that only starts like the framework's")]
    [InlineData("MMCA.Common.API.Controllers.CheckoutControllerBase", "the framework's namespace, declared by the app")]
    [InlineData("MMCA.Common.API.Controllers.OAuthControllerBase", "the framework's full name, declared by the app")]
    [InlineData("MMCA.Common.API.Controllers.ApiControllerBaseOfTheApp", "a type name that only starts like the framework's")]
    public void ControllerOnAnAppBaseThatOnlyLooksLikeTheFrameworks_IsFlagged(string baseFullName, string shape)
    {
        var controller = AppControllerOn(baseFullName);

        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(Map(Module(Layer.Api, controller.Assembly)));

        act.Should().Throw<XunitException>(shape).Which.Message.Should().Contain($"  - {controller.FullName}");
    }

    [Fact]
    public void ControllerOnAnAppBaseThatDerivesFromAFrameworkBase_Passes()
    {
        var controller = AppControllerOn("Shop.Sales.API.Controllers.SalesInfoControllerBase", typeof(ServiceInfoControllerBase));

        var act = () => ArchitectureRules.ControllersInheritApiControllerBase(Map(Module(Layer.Api, controller.Assembly)));

        act.Should().NotThrow("the framework base is reached through the app's own");
    }

    /// <summary>
    /// Emits an app assembly holding one abstract controller base with the given full name and one
    /// sealed controller on it, and returns the controller. Emitted rather than compiled, so no type of
    /// this assembly sits in the framework's namespace.
    /// </summary>
    private static Type AppControllerOn(string baseFullName, Type? baseParent = null)
    {
        var module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName($"Shop.Sales.API.{Guid.NewGuid():N}"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Main");

        var appBase = module
            .DefineType(baseFullName, TypeAttributes.Public | TypeAttributes.Abstract, baseParent ?? typeof(ControllerBase))
            .CreateType();

        var controller = module.DefineType(
            "Shop.Sales.API.Controllers.CheckoutController",
            TypeAttributes.Public | TypeAttributes.Sealed,
            appBase);

        // ServiceInfoControllerBase asks for a service name; the rule never calls it.
        var serviceName = appBase.GetProperty("ServiceName", BindingFlags.Instance | BindingFlags.NonPublic)?.GetMethod;
        if (serviceName is not null)
        {
            var getter = controller.DefineMethod(
                serviceName.Name,
                MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                typeof(string),
                Type.EmptyTypes);
            var body = getter.GetILGenerator();
            body.Emit(OpCodes.Ldstr, "Sales");
            body.Emit(OpCodes.Ret);
        }

        return controller.CreateType();
    }

    private static FixtureMap Map(params LayerRef[] layers) => new(layers);

    private static LayerRef Module(Layer layer, Assembly assembly) =>
        new("Shapes", layer, assembly, $"MMCA.Common.Shapes.{layer}");

    private static LayerRef Framework(Layer layer, Assembly assembly) =>
        new(string.Empty, layer, assembly, $"MMCA.Common.{layer}");

    /// <summary>A map over exactly the layers a test declares.</summary>
    private sealed class FixtureMap(LayerRef[] layers) : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() => layers;
    }
}
