using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace MMCA.Common.UI.Tests.Registrations;

/// <summary>
/// The snackbar configuration <c>AddUIShared</c> applies on every head (top centre, three on screen),
/// so a MAUI head that calls a bare <c>AddMudServices()</c> places and caps toasts like the web heads,
/// while a host that configures the snackbar itself still has the last word.
/// </summary>
public sealed class SnackbarDefaultsTests
{
    [Fact]
    public void BareAddMudServices_ThenAddUIShared_GetsTheFrameworkDefaults()
    {
        var configuration = Resolve(services => services.AddMudServices());

        configuration.PositionClass.Should().Be(Defaults.Classes.Position.TopCenter);
        configuration.MaxDisplayedSnackbars.Should().Be(3);
    }

    [Fact]
    public void AddUIShared_BeforeAddMudServices_StillGetsTheFrameworkDefaults()
    {
        var configuration = Resolve(services => services.AddMudServices(), mudFirst: false);

        configuration.PositionClass.Should().Be(Defaults.Classes.Position.TopCenter);
        configuration.MaxDisplayedSnackbars.Should().Be(3);
    }

    [Fact]
    public void AHostThatConfiguresTheSnackbar_KeepsItsOwnValues()
    {
        var configuration = Resolve(services => services.AddMudServices(config =>
        {
            config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomLeft;
            config.SnackbarConfiguration.MaxDisplayedSnackbars = 7;
        }));

        configuration.PositionClass.Should().Be(Defaults.Classes.Position.BottomLeft);
        configuration.MaxDisplayedSnackbars.Should().Be(7);
    }

    [Fact]
    public void CallingAddUISharedTwice_RegistersTheDefaultsOnce()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddMudServices();
        services.AddUIShared(configuration);
        services.AddUIShared(configuration);

        services.Count(d => d.ImplementationType?.Name == "SnackbarDefaults").Should().Be(1);
    }

    private static SnackbarConfiguration Resolve(Action<IServiceCollection> addMud, bool mudFirst = true)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Api:ApiEndpoint"] = "https://localhost:6001" })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        if (mudFirst)
        {
            addMud(services);
            services.AddUIShared(configuration);
        }
        else
        {
            services.AddUIShared(configuration);
            addMud(services);
        }

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ISnackbar>().Configuration;
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/");
    }
}
