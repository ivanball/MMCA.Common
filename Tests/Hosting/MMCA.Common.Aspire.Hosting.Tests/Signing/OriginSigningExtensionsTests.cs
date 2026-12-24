using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using static MMCA.Common.Aspire.Hosting.Tests.Support.PublishModeEnvironment;

namespace MMCA.Common.Aspire.Hosting.Tests.Signing;

/// <summary>
/// Unit tests for the local-stack settings of a background hop: the generated origin signing key every
/// service shares, the signing settings each service gets with it, and the switch that turns the
/// anonymous per-address window off. The settings are bound through the framework's own option types, so
/// a renamed option fails here.
/// </summary>
public sealed class OriginSigningExtensionsTests
{
    private static readonly DateTimeOffset EnforceAfter = new(2026, 12, 12, 13, 0, 0, TimeSpan.FromHours(-5));

    [Fact]
    public async Task TheSigningKey_IsAGeneratedSecret_UnderTheNameAppHostsAlreadyPersist()
    {
        var builder = DistributedApplication.CreateBuilder([]);

        var signingKey = builder.AddOriginSigningKey();

        signingKey.Resource.Name.Should().Be("origin-signing-key");
        signingKey.Resource.Secret.Should().BeTrue();
        (await signingKey.Resource.GetValueAsync(TestContext.Current.CancellationToken))
            .Should().MatchRegex("^[A-Za-z0-9]{64}$");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankKeyName_Throws(string name)
    {
        var builder = DistributedApplication.CreateBuilder([]);

        var act = () => builder.AddOriginSigningKey(name);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task WithOriginSigning_BindsToTheSigningOptions_EnforcedFromTheGivenInstant()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var signingKey = builder.AddOriginSigningKey();
        var control = builder.AddResource(new DotnetProjectResource("control", ".")).WithEnvironment("Expected", signingKey);
        var service = builder.AddResource(new DotnetProjectResource("orders", "."));

        service.WithOriginSigning(signingKey, EnforceAfter).Should().BeSameAs(service);

        var environment = await EnvironmentOf(builder, service.Resource);
        var settings = Bind<OriginSigningSettings>(environment, OriginSigningSettings.SectionName);

        settings.Mode.Should().Be(OriginSigningMode.Enforce);
        settings.EnforceAfterUtc.Should().Be(EnforceAfter);
        settings.CurrentKeyId.Should().NotBeNull();
        settings.Keys.Should().ContainKey(settings.CurrentKeyId!)
            .WhoseValue.Should().Be((await EnvironmentOf(builder, control.Resource))["Expected"]);
        environment["MessageBus__OriginSigning__EnforceAfterUtc"].Should().Be("2026-12-12T18:00:00Z");
    }

    [Fact]
    public async Task WithoutAnonymousRateLimit_BindsToAPermitLimitOfZero()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var service = builder.AddResource(new DotnetProjectResource("orders", "."));

        service.WithoutAnonymousRateLimit().Should().BeSameAs(service);

        Bind<RateLimitingSettings>(await EnvironmentOf(builder, service.Resource), RateLimitingSettings.SectionName)
            .AnonymousPermitLimit.Should().Be(0);
    }

    [Fact]
    public void NullArguments_Throw()
    {
        IDistributedApplicationBuilder nullBuilder = null!;
        IResourceBuilder<DotnetProjectResource> nullService = null!;
        var builder = DistributedApplication.CreateBuilder([]);
        var signingKey = builder.AddOriginSigningKey();
        var service = builder.AddResource(new DotnetProjectResource("orders", "."));

        FluentActions.Invoking(() => nullBuilder.AddOriginSigningKey()).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => nullService.WithOriginSigning(signingKey, EnforceAfter)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => service.WithOriginSigning(null!, EnforceAfter)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => nullService.WithoutAnonymousRateLimit()).Should().Throw<ArgumentNullException>();
    }

    private static TSettings Bind<TSettings>(IEnumerable<KeyValuePair<string, string>> environment, string section)
        where TSettings : class =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(environment.Select(pair => KeyValuePair.Create(
                pair.Key.Replace("__", ":", StringComparison.Ordinal),
                (string?)pair.Value)))
            .Build()
            .GetSection(section)
            .Get<TSettings>()!;
}
