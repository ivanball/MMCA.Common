using System.Globalization;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using MMCA.Common.Application.Notifications;
using MMCA.Common.Infrastructure;
using MMCA.Common.ServiceHost.Tests.Support;
using MMCA.Common.Testing.Registrations;

namespace MMCA.Common.ServiceHost.Tests.Registrations;

/// <summary>
/// Golden registration graphs of the composed service host (Application pipeline, Infrastructure,
/// API), captured with <see cref="RegistrationGraphSnapshot"/>. A change to any registration,
/// lifetime, scan result or decorator position shows up as a reviewable diff of the golden file.
/// Regenerate deliberately with <c>MMCA_UPDATE_REGISTRATION_SNAPSHOTS=1</c>, then review the diff.
/// </summary>
public sealed class ServiceHostRegistrationSnapshotTests
{
    private const string UpdateVariable = "MMCA_UPDATE_REGISTRATION_SNAPSHOTS";

    [Fact]
    public void ComposedServiceHost_MatchesTheGoldenRegistrationGraph()
    {
        var builder = ServiceHostTestHost.CreateBuilder();
        builder.AddMmcaServiceHost(ServiceHostTestHost.Options());

        AssertGolden(builder, "ServiceHost");
    }

    [Fact]
    public void ComposedServiceHost_WithStoredGrantsAndReloadableFlags_MatchesTheGoldenRegistrationGraph()
    {
        var builder = ServiceHostTestHost.CreateBuilder();
        builder.AddMmcaServiceHost(ServiceHostTestHost.Options());
        builder.Services.AddStoredPermissionGrants(builder.Configuration);
        builder.Services.AddReloadableFeatureFlags(builder.Configuration, typeof(ServiceHostTestModule).Assembly);

        AssertGolden(builder, "ServiceHost.optins");
    }

    [Fact]
    public void ComposedServiceHost_WithEveryOptIn_HasNoSingletonHoldingAScopedService()
    {
        var builder = ServiceHostTestHost.CreateBuilder();
        builder.AddMmcaServiceHost(ServiceHostTestHost.Options(configurePipeline: (pipeline, moduleHost) =>
        {
            ServiceHostTestHost.RegisterModules(pipeline, moduleHost);
            pipeline.Register(services => services.AddNotificationApplicationServices());
        }));
        builder.Services.AddStoredPermissionGrants(builder.Configuration);
        builder.Services.AddReloadableFeatureFlags(builder.Configuration, typeof(ServiceHostTestModule).Assembly);

        ScopedCaptureCheck.Find(builder.Services).Should().BeEmpty("the framework's own registrations must pass the check it ships");
    }

    private static void AssertGolden(WebApplicationBuilder builder, string name, [CallerFilePath] string callerPath = "")
    {
        // One golden per runtime: the ASP.NET Core shared framework registers different internals on
        // each major version.
        var fileName = string.Create(CultureInfo.InvariantCulture, $"{name}.net{Environment.Version.Major}.registrations.txt");
        // Only the lines that name a framework type: the ASP.NET Core host's own logging, options and
        // metrics registrations differ in order between Windows and the Linux CI runner, and they are
        // not what this golden pins.
        var actual = string.Concat(RegistrationGraphSnapshot.Capture(builder.Services)
            .Where(line => line.Contains("MMCA.", StringComparison.Ordinal))
            .Select(line => line + "\n"));
        var goldenPath = Path.Combine(Path.GetDirectoryName(callerPath)!, fileName);

        if (string.Equals(Environment.GetEnvironmentVariable(UpdateVariable), "1", StringComparison.Ordinal))
        {
            File.WriteAllText(goldenPath, actual);
            return;
        }

        File.Exists(goldenPath).Should().BeTrue(
            $"the golden file {fileName} must exist; generate it with {UpdateVariable}=1 and review it");

        var expected = File.ReadAllText(goldenPath).ReplaceLineEndings("\n");
        actual.Should().Be(expected,
            "the composed host's registration graph changed; if the change is intended, regenerate the golden "
            + $"file with {UpdateVariable}=1 and review the diff");
    }
}
