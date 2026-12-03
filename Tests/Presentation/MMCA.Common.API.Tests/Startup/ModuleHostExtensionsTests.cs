using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Startup;
using MMCA.Common.Application.Modules;
using MMCA.Common.Application.Settings;

namespace MMCA.Common.API.Tests.Startup;

/// <summary>
/// Unit tests for <c>AddModuleHost</c>, the settings-bind plus <see cref="ModuleLoader"/>
/// construction every module-hosting service repeated verbatim. The contract is deliberately narrow:
/// it binds, builds and registers, and it does NOT run discovery, because discovery has to sit at a
/// host-chosen position inside the ADR-014 application pipeline.
/// </summary>
public sealed class ModuleHostExtensionsTests
{
    /// <summary>The assemblies discovery scans in these tests: this test assembly alone.</summary>
    private static readonly Assembly[] TestModuleAssemblies = [typeof(ModuleHostExtensionsTests).Assembly];

    private static WebApplicationBuilder CreateBuilder(params (string Key, string? Value)[] settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
        });

        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(
            settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)));

        return builder;
    }

    private static (string Key, string? Value)[] MinimalApplicationSettings() =>
        [("ApplicationSettings:MaxPageSize", "250")];

    [Fact]
    public void BindsApplicationSettingsForBothTheOptionsGraphAndTheReturnedContext()
    {
        var builder = CreateBuilder(("ApplicationSettings:MaxPageSize", "250"));

        var moduleHost = builder.AddModuleHost(TestModuleAssemblies);

        moduleHost.ApplicationSettings.MaxPageSize.Should().Be(250);

        using var provider = builder.Services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<ApplicationSettings>>().Value.MaxPageSize.Should().Be(250);
    }

    [Fact]
    public void MissingApplicationSettingsSection_FailsFast()
    {
        var builder = CreateBuilder();

        var act = () => builder.AddModuleHost(TestModuleAssemblies);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("ApplicationSettings section is not configured.");
    }

    [Fact]
    public void BindsModulesSettings()
    {
        var builder = CreateBuilder(
            [.. MinimalApplicationSettings(), ("Modules:Tickets:Enabled", "true")]);

        var moduleHost = builder.AddModuleHost(TestModuleAssemblies);

        moduleHost.ModulesSettings.Should().ContainKey("Tickets");
        moduleHost.ModulesSettings["Tickets"].Enabled.Should().BeTrue();
    }

    [Fact]
    public void MissingModulesSection_YieldsEmptySettingsRatherThanNull()
    {
        var builder = CreateBuilder(MinimalApplicationSettings());

        var moduleHost = builder.AddModuleHost(TestModuleAssemblies);

        moduleHost.ModulesSettings.Should().BeEmpty(
            "a host with no Modules section runs every discovered module, exactly as before the hoist");
    }

    [Fact]
    public void RegistersTheLoaderAsASingletonSoTheRestOfTheHostResolvesTheSameInstance()
    {
        var builder = CreateBuilder(MinimalApplicationSettings());

        var moduleHost = builder.AddModuleHost(TestModuleAssemblies);

        using var provider = builder.Services.BuildServiceProvider();
        provider.GetRequiredService<ModuleLoader>().Should().BeSameAs(moduleHost.ModuleLoader);
    }

    [Fact]
    public void SuppliedLogger_IsUsedForDiscoveryDiagnostics()
    {
        var builder = CreateBuilder(MinimalApplicationSettings());
        ILogger<ModuleLoader> logger = NullLoggerFactory.Instance.CreateLogger<ModuleLoader>();

        var moduleHost = builder.AddModuleHost(TestModuleAssemblies, logger);

        moduleHost.ModuleLoader.Logger.Should().BeSameAs(logger);
    }

    [Fact]
    public void NoLogger_LeavesTheLoadersOwnNullLoggerDefault()
    {
        var builder = CreateBuilder(MinimalApplicationSettings());

        var moduleHost = builder.AddModuleHost(TestModuleAssemblies);

        moduleHost.ModuleLoader.Logger.Should().BeOfType<NullLogger<ModuleLoader>>();
    }

    [Fact]
    public void DoesNotRunDiscoveryItself()
    {
        var builder = CreateBuilder(MinimalApplicationSettings());
        var assemblies = new EnumerationProbe();

        var moduleHost = builder.AddModuleHost(assemblies);

        assemblies.Enumerated.Should().BeFalse(
            "discovery belongs inside the host's application pipeline, between AddApplication and AddApplicationDecorators");

        // The probe does detect discovery: RegisterModules scans it (an empty list, so no module
        // type from this assembly is swept in).
        moduleHost.RegisterModules(new ServiceCollection());
        assemblies.Enumerated.Should().BeTrue();
    }

    // There is deliberately no test driving RegisterModules through to a real discovery pass: the
    // scan would sweep in whatever IModule types other test classes in this assembly happen to have
    // created (Moq's dynamic proxies among them), which would make the outcome depend on run order.
    [Fact]
    public void RegisterModules_RejectsANullServiceCollection()
    {
        var builder = CreateBuilder(MinimalApplicationSettings());
        var moduleHost = builder.AddModuleHost(TestModuleAssemblies);

        var act = () => moduleHost.RegisterModules(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // MOD-1: a host whose discovered modules are all disabled (absent or misspelled Modules section)
    // fails start-up instead of serving nothing. The scan here is a fixed type list, not this
    // assembly, so the run-order caveat above does not apply.
    [Fact]
    public void RegisterModules_WhenEveryDiscoveredModuleIsDisabled_FailsNamingTheEnablingKey()
    {
        var builder = CreateBuilder(MinimalApplicationSettings());
        var moduleHost = builder.AddModuleHost([new TypeListAssembly(typeof(ProbeModule))]);

        var act = () => moduleHost.RegisterModules(new ServiceCollection());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Every discovered module is disabled (ProbeHostModule)*'Modules:ProbeHostModule:Enabled'*");
    }

    [Fact]
    public void RegisterModules_WhenADiscoveredModuleIsEnabled_Registers()
    {
        var builder = CreateBuilder([.. MinimalApplicationSettings(), ("Modules:ProbeHostModule:Enabled", "true")]);
        var moduleHost = builder.AddModuleHost([new TypeListAssembly(typeof(ProbeModule))]);

        moduleHost.RegisterModules(new ServiceCollection());

        moduleHost.ModuleLoader.EnabledModules.Select(m => m.Name).Should().Equal("ProbeHostModule");
    }

    /// <summary>A module the zero-enabled tests discover through <see cref="TypeListAssembly"/> only.</summary>
    private sealed class ProbeModule : IModule
    {
        public string Name => "ProbeHostModule";

        public void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings)
        {
        }
    }

    /// <summary>An assembly that yields exactly the supplied types.</summary>
    private sealed class TypeListAssembly(params Type[] types) : Assembly
    {
        public override string FullName => "MMCA.Common.API.Tests.TypeList, Version=1.0.0.0";

        public override Type[] GetTypes() => types;
    }

    /// <summary>
    /// An empty module-assembly list that records whether anything enumerated it: discovery is the
    /// only code that walks the list, so it is the observable proof of whether discovery ran (the
    /// loader is sealed and keeps no record of the call).
    /// </summary>
    private sealed class EnumerationProbe : IEnumerable<Assembly>
    {
        public bool Enumerated { get; private set; }

        public IEnumerator<Assembly> GetEnumerator()
        {
            Enumerated = true;
            return Enumerable.Empty<Assembly>().GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
