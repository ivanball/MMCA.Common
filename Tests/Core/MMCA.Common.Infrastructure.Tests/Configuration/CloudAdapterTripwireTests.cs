using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Passkeys;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Storage;
using MMCA.Common.Infrastructure.Configuration;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Infrastructure.Storage;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Configuration;

/// <summary>
/// The Infrastructure startup tripwire: an enabled <c>NativePush</c> section whose sender still
/// resolves to the inert core default fails the host, naming the adapter call; a real implementation,
/// or no configuration, stays silent. A <c>FileStorage</c> section never trips it.
/// </summary>
public sealed class CloudAdapterTripwireTests
{
    private static ValidateOptionsResult Validate(
        Dictionary<string, string?> settings,
        INativePushSender? nativePush = null,
        IPasskeyCeremony? passkeyCeremony = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddTransient<IFileStorageService, NullFileStorageService>();
        services.AddTransient<INativePushSender, NullNativePushSender>();
        if (nativePush is not null)
        {
            services.AddSingleton(nativePush);
        }

        if (passkeyCeremony is not null)
        {
            services.AddSingleton(passkeyCeremony);
        }

        using var provider = services.BuildServiceProvider();
        return new CloudAdapterTripwire(provider).Validate(Options.DefaultName, new CloudAdapterTripwireOptions());
    }

    [Fact]
    public void PasskeysEnabled_WithoutTheAdapterCall_FailsNamingIt()
    {
        var result = Validate(new() { ["Passkeys:Enabled"] = "true" });

        result.Failed.Should().BeTrue("an enabled section the host cannot serve would otherwise answer 404 on every passkey route");
        result.FailureMessage.Should().Contain("Passkeys:Enabled")
            .And.Contain("MMCA.Common.Passkeys").And.Contain("AddPasskeys(configuration)");
    }

    [Fact]
    public void PasskeysEnabled_WithTheAdapterCall_Succeeds() =>
        Validate(new() { ["Passkeys:Enabled"] = "true" }, passkeyCeremony: Mock.Of<IPasskeyCeremony>())
            .Succeeded.Should().BeTrue();

    [Theory]
    [InlineData("false")]
    [InlineData("")]
    public void PasskeysNotEnabled_StaysSilent(string enabled) =>
        Validate(new() { ["Passkeys:Enabled"] = enabled, ["Passkeys:RelyingPartyId"] = "example.test" })
            .Succeeded.Should().BeTrue();

    [Fact]
    public void AuditTrailEnabled_WithoutAddAuditTrail_FailsNamingIt()
    {
        var result = Validate(new() { ["AuditTrail:Enabled"] = "true" });

        result.Failed.Should().BeTrue("ApplicationDbContext resolves the trail interceptor with GetService, so an enabled section without the call records nothing and says nothing");
        result.FailureMessage.Should().Contain("AuditTrail:Enabled").And.Contain("AddAuditTrail(configuration)");
    }

    [Fact]
    public void AuditTrailEnabled_WithAddAuditTrail_Succeeds()
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal) { ["AuditTrail:Enabled"] = "true" };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(TimeProvider.System);
        services.AddAuditTrail(configuration);
        using var provider = services.BuildServiceProvider();

        new CloudAdapterTripwire(provider).Validate(Options.DefaultName, new CloudAdapterTripwireOptions())
            .Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("false")]
    [InlineData("")]
    public void AuditTrailNotEnabled_StaysSilent(string enabled) =>
        Validate(new() { ["AuditTrail:Enabled"] = enabled, ["AuditTrail:RetentionDays"] = "30" })
            .Succeeded.Should().BeTrue();

    [Fact]
    public async Task AuditTrailEnabled_WithoutAddAuditTrail_FailsHostStartupNamingIt()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["AuditTrail:Enabled"] = "true",
            ["ConnectionStrings:SqliteConnectionString"] = "Data Source=:memory:",
        });
        builder.Services.AddInfrastructure(builder.Configuration);

        // Only the options validation is under test: the background services AddInfrastructure adds
        // need the application layer, which this host does not register.
        builder.Services.RemoveAll<IHostedService>();
        using var host = builder.Build();

        var start = async () => await host.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("AuditTrail:Enabled").And.Contain("AddAuditTrail(configuration)");
    }

    [Fact]
    public void FileStorageConfigured_WithTheNullDefault_StaysSilent() =>
        Validate(new() { ["FileStorage:ContainerName"] = "avatars", ["FileStorage:ConnectionString"] = "UseDevelopmentStorage=true" })
            .Succeeded.Should().BeTrue(
                "a FileStorage section is shared configuration (one user-secrets id across every service of a solution), not a declaration that this host stores files");

    [Fact]
    public void NativePushEnabled_WithTheNullDefault_FailsNamingAllThreeAdapterCalls()
    {
        var result = Validate(new() { ["NativePush:Enabled"] = "true" });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("NativePush:Enabled")
            .And.Contain("MMCA.Common.Azure").And.Contain("AddAzureNotificationHubsPush(configuration)")
            .And.Contain("NativePush:ConnectionString").And.Contain("NativePush:HubName")
            .And.Contain("MMCA.Common.Aws").And.Contain("AddAmazonSnsPush(configuration)")
            .And.Contain("NativePush:Sns:InstallationsTable")
            .And.Contain("NativePush:Sns:FcmPlatformApplicationArn").And.Contain("NativePush:Sns:ApnsPlatformApplicationArn")
            .And.Contain("MMCA.Common.Gcp").And.Contain("AddFirebaseCloudMessagingPush(configuration)")
            .And.Contain("NativePush:Fcm:ProjectId").And.Contain("NativePush:Fcm:InstallationsCollection")
            .And.NotContain("BroadcastTopic");
    }

    [Fact]
    public void NativePushEnabled_WithAnAdapter_Succeeds() =>
        Validate(new() { ["NativePush:Enabled"] = "true" }, nativePush: Mock.Of<INativePushSender>())
            .Succeeded.Should().BeTrue();

    [Theory]
    [InlineData("false")]
    [InlineData("")]
    [InlineData("not-a-bool")]
    public void NativePushNotEnabled_StaysSilent(string enabled) =>
        Validate(new() { ["NativePush:Enabled"] = enabled, ["NativePush:HubName"] = "hub" })
            .Succeeded.Should().BeTrue("the section ships disabled until the hub has platform credentials");

    [Fact]
    public void NothingConfigured_StaysSilent() =>
        Validate([]).Succeeded.Should().BeTrue();

    [Fact]
    public void FileStorageAlongsideEnabledNativePush_ReportsOnlyNativePush() =>
        Validate(new() { ["FileStorage:ConnectionString"] = "UseDevelopmentStorage=true", ["NativePush:Enabled"] = "true" })
            .Failures.Should().ContainSingle().Which.Should().Contain("NativePush:Enabled");

    [Fact]
    public void NoConfigurationRegistered_Skips()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        new CloudAdapterTripwire(provider).Validate(Options.DefaultName, new CloudAdapterTripwireOptions())
            .Skipped.Should().BeTrue();
    }

    [Fact]
    public void AddInfrastructure_RegistersTheTripwireToValidateOnStart()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure(new ConfigurationBuilder().Build());

        services.Should().Contain(d =>
            d.ServiceType == typeof(IValidateOptions<CloudAdapterTripwireOptions>) && d.ImplementationType == typeof(CloudAdapterTripwire));
    }
}
