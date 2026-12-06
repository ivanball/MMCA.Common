using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Aspire.Security;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Web.Services;

namespace MMCA.Common.UI.Web.Tests.Services;

/// <summary>
/// Covers the UI.Web registration extensions: the host registrations in the extension class wire
/// the documented lifetimes (scoped cookie-backed token storage, singleton Blazor CSP provider).
/// </summary>
public sealed class WebRegistrationExtensionsTests
{
    [Fact]
    public void AddCommonServerTokenStorage_RegistersTheCircuitRoutedCookieBackedStorageAndTheContextAccessor()
    {
        var services = new ServiceCollection();

        services.AddCommonServerTokenStorage();

        services.Should().ContainSingle(d =>
                d.ServiceType == typeof(ITokenStorageService)
                && d.ImplementationType == typeof(CircuitRoutedTokenStorage))
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped, "token state is per circuit/request");
        services.Should().ContainSingle(d => d.ServiceType == typeof(ServerTokenStorageService))
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped);
        services.Should().ContainSingle(d =>
                d.ServiceType == typeof(Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler)
                && d.ImplementationType == typeof(CircuitServicesAccessorHandler))
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped, "the circuit handler publishes one circuit's services");
        services.Should().Contain(d => d.ServiceType == typeof(Microsoft.AspNetCore.Http.IHttpContextAccessor));
    }

    [Fact]
    public void AddCommonBlazorCsp_RegistersTheSingletonDynamicCspProvider()
    {
        var services = new ServiceCollection();

        services.AddCommonBlazorCsp();

        var descriptor = services.Should().ContainSingle(d => d.ServiceType == typeof(ICspPolicyProvider)).Which;
        descriptor.ImplementationType!.Name.Should().Be(
            "BlazorCspPolicyProvider", "the dynamic provider is internal, so its descriptor is checked by name");
        descriptor.Lifetime.Should().Be(
            ServiceLifetime.Singleton,
            "it must win over the default static provider, which is registered with TryAdd");
    }
}
