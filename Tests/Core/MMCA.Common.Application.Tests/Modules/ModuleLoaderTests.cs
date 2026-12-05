using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Modules;
using MMCA.Common.Application.Settings;
using Moq;

namespace MMCA.Common.Application.Tests.Modules;

/// <summary>
/// Tests for <see cref="ModuleLoader"/> using fake modules declared in THIS assembly, handed to
/// <c>DiscoverAndRegister</c> as the assemblies to scan. The fakes use
/// static, benign-by-default configuration (see <see cref="FakeCycleModuleOne"/>) so that the
/// whole-assembly scan every test performs stays deterministic; tests within this class run
/// sequentially (xUnit default), so the static state is safe.
/// </summary>
public sealed class ModuleLoaderTests
{
    public ModuleLoaderTests()
    {
        FakeModuleTracker.Reset();
        FakeCycleModuleOne.ConfiguredDependencies = [];
        FakeCycleModuleTwo.ConfiguredDependencies = [];
        FakeRenameableModule.ConfiguredName = FakeRenameableModule.DefaultName;
        FakeRenameableSeeder.ConfiguredModuleName = FakeRenameableModule.DefaultName;
    }

    private static ModulesSettings CreateModulesSettings(params (string Name, bool Enabled)[] modules)
    {
        var settings = new ModulesSettings();
        foreach (var (name, enabled) in modules)
        {
            settings[name] = new ModuleSettings { Enabled = enabled };
        }

        return settings;
    }

    private static ApplicationSettings CreateApplicationSettings() => new();

    private static void Discover(ModuleLoader loader, IServiceCollection services, ModulesSettings modulesSettings) =>
        loader.DiscoverAndRegister(
            services,
            new ConfigurationBuilder(),
            CreateApplicationSettings(),
            modulesSettings,
            moduleAssemblies: [typeof(ModuleLoaderTests).Assembly]);

    // ── Kahn topological order: dependencies register before dependents ──
    [Fact]
    public void DiscoverAndRegister_RegistersDependenciesBeforeDependents()
    {
        var loader = new ModuleLoader();
        var services = new ServiceCollection();
        var modulesSettings = CreateModulesSettings(
            ("FakeCharlie", true),
            ("FakeBravo", true),
            ("FakeAlpha", true));

        Discover(loader, services, modulesSettings);

        // Charlie depends on Bravo which depends on Alpha; Charlie is declared FIRST in this
        // file, so only a real topological sort produces this order.
        FakeModuleTracker.RegistrationOrder.Should().Equal("FakeAlpha", "FakeBravo", "FakeCharlie");
        loader.EnabledModules.Select(m => m.Name).Should().Equal("FakeAlpha", "FakeBravo", "FakeCharlie");
    }

    // ── Circular dependency: throws naming the cycle ──
    [Fact]
    public void DiscoverAndRegister_CircularDependency_ThrowsNamingTheCycle()
    {
        FakeCycleModuleOne.ConfiguredDependencies = ["FakeCycleTwo"];
        FakeCycleModuleTwo.ConfiguredDependencies = ["FakeCycleOne"];
        var loader = new ModuleLoader();
        var modulesSettings = CreateModulesSettings(("FakeCycleOne", true), ("FakeCycleTwo", true));

        var act = () => Discover(loader, new ServiceCollection(), modulesSettings);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Circular dependency*")
            .Which.Message.Should().ContainAll("FakeCycleOne", "FakeCycleTwo");
    }

    // ── RequiresDependencies: disabled, non-remote dependency throws ──
    [Fact]
    public void DiscoverAndRegister_RequiredDependencyDisabledAndNotRemote_Throws()
    {
        var loader = new ModuleLoader();

        // FakeStrict requires FakeAlpha, which is absent from settings (treated as disabled)
        // and not declared remote.
        var act = () => Discover(loader, new ServiceCollection(), CreateModulesSettings(("FakeStrict", true)));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().ContainAll("FakeStrict", "FakeAlpha", "RemoteDependencies");
    }

    // ── Disabled module: nothing registered, name recorded ──
    [Fact]
    public void DiscoverAndRegister_DisabledModule_RegistersNothingAndRecordsName()
    {
        var loader = new ModuleLoader();
        var services = new ServiceCollection();
        var modulesSettings = CreateModulesSettings(("FakeExporting", false));

        Discover(loader, services, modulesSettings);

        loader.DisabledModuleNames.Should().Contain("FakeExporting");
        loader.EnabledModules.Should().NotContain(m => m.Name == "FakeExporting");
        FakeModuleTracker.RegistrationOrder.Should().NotContain("FakeExporting", "disabled modules must not Register()");
        services.Should().NotContain(
            d => d.ServiceType == typeof(IFakeRemoteContract),
            "a disabled module registers none of its services; the host registers any remote adapter");
    }

    // ── Remote dependency satisfies a strict module (no throw) ──
    [Fact]
    public void DiscoverAndRegister_RequiredDependencyDeclaredRemote_DoesNotThrow()
    {
        var loader = new ModuleLoader();
        var modulesSettings = CreateModulesSettings(("FakeConsumer", true), ("FakeExporting", false));
        modulesSettings["FakeConsumer"].RemoteDependencies = ["FakeExporting"];

        var act = () => Discover(loader, new ServiceCollection(), modulesSettings);

        act.Should().NotThrow("a disabled dependency declared in RemoteDependencies is satisfied externally");
        loader.EnabledModules.Should().Contain(m => m.Name == "FakeConsumer");
    }

    // -- Configuration: the loader adds no source of its own (no per-module JSON files) --
    [Fact]
    public void DiscoverAndRegister_AddsNoConfigurationSource()
    {
        var loader = new ModuleLoader();
        var configuration = new ConfigurationBuilder();

        loader.DiscoverAndRegister(
            new ServiceCollection(),
            configuration,
            CreateApplicationSettings(),
            CreateModulesSettings(("FakeAlpha", true)),
            moduleAssemblies: [typeof(ModuleLoaderTests).Assembly]);

        loader.EnabledModules.Should().Contain(m => m.Name == "FakeAlpha");
        configuration.Sources.Should().BeEmpty(
            "modules read the host's configuration; a per-module file appended here would override Key Vault and environment variables");
    }

    // ── SeedAllAsync: runs discovered seeders of enabled modules ──
    [Fact]
    public async Task SeedAllAsync_EnabledModuleWithSeeder_RunsSeeder()
    {
        var loader = new ModuleLoader();
        var services = new ServiceCollection();
        Discover(loader, services, CreateModulesSettings(("FakeAlpha", true)));
        await using var provider = services.BuildServiceProvider();

        await loader.SeedAllAsync(provider, CancellationToken.None);

        FakeModuleTracker.RegistrationOrder.Should().Equal("FakeAlpha", "Seed:FakeAlpha");
    }

    [Fact]
    public async Task SeedAllAsync_ModuleDisabled_DoesNotRunItsSeeder()
    {
        var loader = new ModuleLoader();
        Discover(loader, new ServiceCollection(), CreateModulesSettings(("FakeAlpha", false)));

        await loader.SeedAllAsync(new Mock<IServiceProvider>().Object, CancellationToken.None);

        FakeModuleTracker.RegistrationOrder.Should().BeEmpty();
    }

    // ── Assembly scan failures ──
    [Fact]
    public void DiscoverAndRegister_ReflectionTypeLoadException_StillRegistersTheLoadableModulesAndLogsAnError()
    {
        // A missing transitive reference fails GetTypes() for the whole assembly, but the exception
        // still carries every type that DID load. Dropping the assembly makes its modules vanish.
        var logger = CreateEnabledLogger();
        var loader = new ModuleLoader { Logger = logger.Object };
        var failure = new ReflectionTypeLoadException(
            new Type?[] { typeof(FakeModuleAlpha), null },
            new Exception?[] { new FileNotFoundException("Could not load file or assembly 'Missing.Dependency'.") });

        DiscoverFrom(loader, CreateModulesSettings(("FakeAlpha", true)), new ScanFailingAssembly(failure));

        loader.EnabledModules.Select(m => m.Name).Should().Equal(
            ["FakeAlpha"],
            "the loadable types of a partially loadable assembly must still register");
        VerifyLoggedOnce(logger, LogLevel.Error, "Missing.Dependency");
    }

    [Fact]
    public void DiscoverAndRegister_AnyOtherScanFailure_DropsTheAssemblyAndLogsAnError()
    {
        var logger = CreateEnabledLogger();
        var loader = new ModuleLoader { Logger = logger.Object };

        DiscoverFrom(
            loader,
            CreateModulesSettings(("FakeAlpha", true)),
            new ScanFailingAssembly(new InvalidOperationException("scan exploded")));

        loader.EnabledModules.Should().BeEmpty();
        VerifyLoggedOnce(logger, LogLevel.Error, "scan exploded");
    }

    // ── MOD-2: duplicate names fail naming both types; an orphaned seeder warns ──
    [Fact]
    public void DiscoverAndRegister_TwoModulesWhoseNamesDifferOnlyByCase_ThrowsNamingBothTypes()
    {
        FakeRenameableModule.ConfiguredName = "fakealpha";
        var loader = new ModuleLoader();

        var act = () => DiscoverFrom(
            loader,
            CreateModulesSettings(("FakeAlpha", true)),
            new TypeListAssembly(typeof(FakeModuleAlpha), typeof(FakeRenameableModule)));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*'fakealpha'*{typeof(FakeModuleAlpha).FullName}*{typeof(FakeRenameableModule).FullName}*");
    }

    [Fact]
    public void DiscoverAndRegister_TwoSeedersForOneModule_ThrowsNamingBothTypes()
    {
        FakeRenameableSeeder.ConfiguredModuleName = "FakeAlpha";
        var loader = new ModuleLoader();

        var act = () => DiscoverFrom(
            loader,
            CreateModulesSettings(("FakeAlpha", true)),
            new TypeListAssembly(typeof(FakeModuleAlpha), typeof(FakeModuleAlphaSeeder), typeof(FakeRenameableSeeder)));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*seeder*{typeof(FakeModuleAlphaSeeder).FullName}*{typeof(FakeRenameableSeeder).FullName}*");
    }

    [Fact]
    public void DiscoverAndRegister_ASeederNamingNoDiscoveredModule_LogsAWarning()
    {
        FakeRenameableSeeder.ConfiguredModuleName = "FakeRenamedAway";
        var logger = CreateEnabledLogger();
        var loader = new ModuleLoader { Logger = logger.Object };

        DiscoverFrom(
            loader,
            CreateModulesSettings(("FakeAlpha", true)),
            new TypeListAssembly(typeof(FakeModuleAlpha), typeof(FakeRenameableSeeder)));

        VerifyLoggedOnce(logger, LogLevel.Warning, "FakeRenamedAway");
        loader.EnabledModules.Select(m => m.Name).Should().Equal("FakeAlpha");
    }

    [Fact]
    public void DiscoverAndRegister_ASeederOfADisabledModule_IsNotReported()
    {
        var logger = CreateEnabledLogger();
        var loader = new ModuleLoader { Logger = logger.Object };

        DiscoverFrom(
            loader,
            CreateModulesSettings(("FakeAlpha", false)),
            new TypeListAssembly(typeof(FakeModuleAlpha), typeof(FakeModuleAlphaSeeder)));

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    private static Mock<ILogger<ModuleLoader>> CreateEnabledLogger()
    {
        var logger = new Mock<ILogger<ModuleLoader>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static void DiscoverFrom(ModuleLoader loader, ModulesSettings modulesSettings, Assembly assembly) =>
        loader.DiscoverAndRegister(
            new ServiceCollection(),
            new ConfigurationBuilder(),
            CreateApplicationSettings(),
            modulesSettings,
            moduleAssemblies: [assembly]);

    private static void VerifyLoggedOnce(Mock<ILogger<ModuleLoader>> logger, LogLevel level, string messageFragment) =>
        logger.Verify(
            l => l.Log(
                level,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state != null && state.ToString()!.Contains(messageFragment, StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

    // ── ModulesSettings: IsModuleEnabled ──
    [Fact]
    public void IsModuleEnabled_WhenModuleExistsAndEnabled_ReturnsTrue()
    {
        var settings = CreateModulesSettings(("Catalog", true));

        settings.IsModuleEnabled("Catalog").Should().BeTrue();
    }

    [Fact]
    public void IsModuleEnabled_WhenModuleExistsAndDisabled_ReturnsFalse()
    {
        var settings = CreateModulesSettings(("Catalog", false));

        settings.IsModuleEnabled("Catalog").Should().BeFalse();
    }

    [Fact]
    public void IsModuleEnabled_WhenModuleDoesNotExist_ReturnsFalse()
    {
        var settings = new ModulesSettings();

        settings.IsModuleEnabled("NonExistent").Should().BeFalse();
    }

    // ── ModulesSettings: IsDependencyRemote ──
    [Fact]
    public void IsDependencyRemote_DeclaredRemote_IsCaseInsensitive()
    {
        var settings = CreateModulesSettings(("Sales", true));
        settings["Sales"].RemoteDependencies = ["Catalog"];

        settings.IsDependencyRemote("Sales", "catalog").Should().BeTrue();
        settings.IsDependencyRemote("Sales", "Identity").Should().BeFalse();
        settings.IsDependencyRemote("Unknown", "Catalog").Should().BeFalse();
    }
}

/// <summary>
/// An assembly whose <see cref="Assembly.GetTypes"/> fails with the supplied exception, standing in
/// for a module assembly with a missing transitive reference.
/// </summary>
internal sealed class ScanFailingAssembly(Exception failure) : Assembly
{
    public override string FullName => "MMCA.Common.Application.Tests.ScanFailing, Version=1.0.0.0";

    public override Type[] GetTypes() => throw failure;
}

/// <summary>An assembly that yields exactly the supplied types, so a test scans only the fakes it names.</summary>
internal sealed class TypeListAssembly(params Type[] types) : Assembly
{
    public override string FullName => "MMCA.Common.Application.Tests.TypeList, Version=1.0.0.0";

    public override Type[] GetTypes() => types;
}

/// <summary>Records the order in which fake modules register (and seed), per test.</summary>
internal static class FakeModuleTracker
{
    public static List<string> RegistrationOrder { get; } = [];

    public static void Reset() => RegistrationOrder.Clear();
}

/// <summary>Cross-module contract <see cref="FakeExportingModule"/> registers when enabled.</summary>
public interface IFakeRemoteContract;

/// <summary>The in-process implementation of <see cref="IFakeRemoteContract"/>.</summary>
public sealed class FakeRemoteContractService : IFakeRemoteContract;

// Deliberately declared before its dependencies so discovery order differs from dependency
// order and only a real topological sort passes the ordering test.
public sealed class FakeModuleCharlie : IModule
{
    public string Name => "FakeCharlie";

    public IReadOnlyList<string> Dependencies => ["FakeBravo"];

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

public sealed class FakeModuleBravo : IModule
{
    public string Name => "FakeBravo";

    public IReadOnlyList<string> Dependencies => ["FakeAlpha"];

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

public sealed class FakeModuleAlpha : IModule
{
    public string Name => "FakeAlpha";

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

/// <summary>Seeder for <see cref="FakeModuleAlpha"/>; discovered alongside the modules.</summary>
public sealed class FakeModuleAlphaSeeder : IModuleSeeder
{
    public string ModuleName => "FakeAlpha";

    public Task SeedAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken)
    {
        FakeModuleTracker.RegistrationOrder.Add("Seed:FakeAlpha");
        return Task.CompletedTask;
    }
}

/// <summary>A module that refuses to start when a dependency is disabled and not remote.</summary>
public sealed class FakeStrictModule : IModule
{
    public string Name => "FakeStrict";

    public IReadOnlyList<string> Dependencies => ["FakeAlpha"];

    public bool RequiresDependencies => true;

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

/// <summary>A module that exports <see cref="IFakeRemoteContract"/> when enabled.</summary>
public sealed class FakeExportingModule : IModule
{
    public string Name => "FakeExporting";

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings)
    {
        FakeModuleTracker.RegistrationOrder.Add(Name);
        services.AddScoped<IFakeRemoteContract, FakeRemoteContractService>();
    }
}

/// <summary>A strict consumer whose dependency is declared remote in the RemoteDependencies test.</summary>
public sealed class FakeConsumerModule : IModule
{
    public string Name => "FakeConsumer";

    public IReadOnlyList<string> Dependencies => ["FakeExporting"];

    public bool RequiresDependencies => true;

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

/// <summary>Cycle fakes: dependencies are static and benign-by-default (empty) so the
/// assembly-wide scan other tests perform never sees a cycle unless a test opts in.</summary>
public sealed class FakeCycleModuleOne : IModule
{
    internal static IReadOnlyList<string> ConfiguredDependencies { get; set; } = [];

    public string Name => "FakeCycleOne";

    public IReadOnlyList<string> Dependencies => ConfiguredDependencies;

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

public sealed class FakeCycleModuleTwo : IModule
{
    internal static IReadOnlyList<string> ConfiguredDependencies { get; set; } = [];

    public string Name => "FakeCycleTwo";

    public IReadOnlyList<string> Dependencies => ConfiguredDependencies;

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

/// <summary>
/// A module whose name a test may set (benign by default: a name no other fake uses), so the
/// assembly-wide scan other tests perform never sees a duplicate unless a test opts in.
/// </summary>
public sealed class FakeRenameableModule : IModule
{
    internal const string DefaultName = "FakeRenameable";

    internal static string ConfiguredName { get; set; } = DefaultName;

    public string Name => ConfiguredName;

    public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings) =>
        FakeModuleTracker.RegistrationOrder.Add(Name);
}

/// <summary>A seeder whose module name a test may set; matches <see cref="FakeRenameableModule"/> by default.</summary>
public sealed class FakeRenameableSeeder : IModuleSeeder
{
    internal static string ConfiguredModuleName { get; set; } = FakeRenameableModule.DefaultName;

    public string ModuleName => ConfiguredModuleName;

    public Task SeedAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken) => Task.CompletedTask;
}
