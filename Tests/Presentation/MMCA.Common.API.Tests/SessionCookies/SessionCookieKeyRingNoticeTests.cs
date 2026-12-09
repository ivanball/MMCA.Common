using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// The session cookie is protected under the DataProtection key ring, so <c>AddServerAuthSessionCookie</c>
/// joins the key-ring persistence notice: a multi-replica host running on the process-default ring is
/// told at startup why a cookie written by one replica reads as absent on another. The notice's types
/// are internal to MMCA.Common.Infrastructure, so they are matched by name.
/// </summary>
public sealed class SessionCookieKeyRingNoticeTests
{
    [Fact]
    public void AddServerAuthSessionCookie_RegistersTheKeyRingPersistenceNotice()
    {
        var services = new ServiceCollection();

        services.AddServerAuthSessionCookie("http://identity/");

        services.Should().ContainSingle(d =>
            d.ServiceType == typeof(IHostedService)
            && d.ImplementationType != null
            && d.ImplementationType.Name == "KeyRingPersistenceNoticeService");
        services.Should().ContainSingle(d => d.ServiceType.Name == "KeyRingDependentFeature")
            .Which.ImplementationInstance!.ToString().Should().Contain("session cookies");
    }
}
