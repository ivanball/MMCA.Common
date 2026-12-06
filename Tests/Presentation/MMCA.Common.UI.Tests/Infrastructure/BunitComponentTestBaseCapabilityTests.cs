using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Services.Capabilities;
using MMCA.Common.UI.Services.Capabilities.DeviceStatus;
using MMCA.Common.UI.Services.Capabilities.Files;
using MMCA.Common.UI.Services.Capabilities.Interop;
using MMCA.Common.UI.Services.Navigation;

namespace MMCA.Common.UI.Tests.Infrastructure;

/// <summary>
/// Guards the capability half of the shipped bUnit base's registration contract: every device
/// capability contract <c>AddDeviceCapabilityDefaults</c> registers, and the browser-origin
/// <see cref="IPublicLinkBuilder"/> <c>AddUIShared</c> registers, resolve under
/// <see cref="BunitComponentTestBase"/> with no per-repo call, and a test's own later registration
/// still wins. Derived from the SHIPPED base, not this repo's <c>BunitTestBase</c>, for the same
/// reason as <see cref="BunitComponentTestBaseFacadeTests"/>.
/// </summary>
public sealed class BunitComponentTestBaseCapabilityTests : BunitComponentTestBase
{
    [Fact]
    public void EveryCapabilityDefaultIsRegistered()
    {
        var expected = new ServiceCollection().AddDeviceCapabilityDefaults()
            .Select(descriptor => descriptor.ServiceType)
            .ToList();

        expected.Should().NotBeEmpty();
        foreach (var serviceType in expected)
        {
            Services.Should().Contain(
                descriptor => descriptor.ServiceType == serviceType,
                $"{serviceType.Name} is a capability default every head resolves");
        }
    }

    [Fact]
    public void TheCapabilityDefaultsResolveToTheNullImplementations()
    {
        Services.GetRequiredService<IConnectivityStatusService>().Should().BeOfType<AlwaysOnlineConnectivityStatusService>();
        Services.GetRequiredService<IShareService>().Should().BeOfType<NullShareService>();
        Services.GetRequiredService<ISensitiveFileSaver>().Should().BeOfType<NullSensitiveFileSaver>();
    }

    [Fact]
    public void ThePublicLinkBuilderIsTheBrowserOriginDefault() =>
        Services.GetRequiredService<IPublicLinkBuilder>().BuildAbsolute("sessions/7")
            .Should().Be(new Uri("http://localhost/sessions/7"));

    [Fact]
    public void ATestsOwnRegistrationStillWins()
    {
        var saver = new RecordingSaver();
        Services.AddSingleton<ISensitiveFileSaver>(saver);

        Services.GetRequiredService<ISensitiveFileSaver>().Should().BeSameAs(saver);
    }

    private sealed class RecordingSaver : ISensitiveFileSaver
    {
        public Task<bool> SaveAsync(
            string fileName,
            string contentType,
            byte[] content,
            string shareTitle,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
