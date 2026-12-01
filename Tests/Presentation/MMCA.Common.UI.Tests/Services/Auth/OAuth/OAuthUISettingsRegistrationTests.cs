using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Services.Auth.OAuth;

namespace MMCA.Common.UI.Tests.Services.Auth.OAuth;

/// <summary>
/// <c>AddUIShared</c> registers <see cref="ConfigurationOAuthUISettings"/> as the default
/// <see cref="IOAuthUISettings"/> (G25-8), read from the configuration handed to the call, so a head
/// gets its configured providers without a registration of its own and a head with no <c>OAuth</c>
/// section gets no provider. A head's own registration still wins either way.
/// </summary>
public sealed class OAuthUISettingsRegistrationTests
{
    [Fact]
    public void TheDefault_ReadsTheProvidersFromTheConfigurationHandedToAddUIShared()
    {
        var configuration = Configuration(new()
        {
            ["OAuth:Google:ClientId"] = "google-client",
            ["OAuth:GitHubEnabled"] = "true",
        });
        var services = new ServiceCollection();

        // No IConfiguration in the container: the default reads the instance passed to the call.
        services.AddUIShared(configuration);
        using var provider = services.BuildServiceProvider();

        var settings = provider.GetRequiredService<IOAuthUISettings>();
        settings.Should().BeOfType<ConfigurationOAuthUISettings>();
        settings.GoogleEnabled.Should().BeTrue();
        settings.GitHubEnabled.Should().BeTrue();
        settings.AppleEnabled.Should().BeFalse();
    }

    [Fact]
    public void TheDefault_OffersNoProvider_WithoutAnOAuthSection()
    {
        var services = new ServiceCollection();
        services.AddUIShared(Configuration([]));
        using var provider = services.BuildServiceProvider();

        var settings = provider.GetRequiredService<IOAuthUISettings>();
        settings.GoogleEnabled.Should().BeFalse();
        settings.GitHubEnabled.Should().BeFalse();
        settings.AppleEnabled.Should().BeFalse();
        settings.OidcProviders.Should().BeEmpty();
    }

    [Fact]
    public void TheDefault_ReadsASourceAddedAfterTheCall()
    {
        var configuration = new ConfigurationManager();
        var services = new ServiceCollection();
        services.AddUIShared(configuration);
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["OAuth:AppleEnabled"] = "true" });
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOAuthUISettings>().AppleEnabled.Should().BeTrue();
    }

    [Fact]
    public void AHeadRegistrationBeforeTheCall_Wins()
    {
        var own = new HeadSettings();
        var services = new ServiceCollection();
        services.AddSingleton<IOAuthUISettings>(own);
        services.AddUIShared(Configuration([]));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOAuthUISettings>().Should().BeSameAs(own);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class HeadSettings : IOAuthUISettings;
}
