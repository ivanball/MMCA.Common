using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Modules;
using MMCA.Common.Application.Settings;

namespace MMCA.Common.API.Startup;

/// <summary>
/// The result of <c>AddModuleHost</c>: the settings a service host binds once at startup plus the
/// <see cref="ModuleLoader"/> it discovers its modules with.
/// <para>
/// Module discovery itself is NOT run here. It has to happen inside the host's ADR-014 application
/// pipeline, between <c>AddApplication()</c> and <c>AddApplicationDecorators()</c>, and its position
/// relative to the host's other pipeline steps (gRPC client replacements, broker messaging) is a
/// per-host decision. <see cref="RegisterModules"/> is therefore handed to the pipeline as a step,
/// and <c>AddModuleHealthChecks(ModuleLoader)</c> is called by the host afterwards, since it can
/// only enumerate modules that discovery has already found.
/// </para>
/// </summary>
public sealed class ModuleHostContext
{
    private readonly IConfigurationManager _configuration;
    private readonly IEnumerable<Assembly> _moduleAssemblies;

    internal ModuleHostContext(
        IConfigurationManager configuration,
        ApplicationSettings applicationSettings,
        ModulesSettings modulesSettings,
        ModuleLoader moduleLoader,
        IEnumerable<Assembly> moduleAssemblies)
    {
        _configuration = configuration;
        _moduleAssemblies = moduleAssemblies;
        ApplicationSettings = applicationSettings;
        ModulesSettings = modulesSettings;
        ModuleLoader = moduleLoader;
    }

    /// <summary>Gets the bound application settings the host was configured with.</summary>
    public ApplicationSettings ApplicationSettings { get; }

    /// <summary>Gets the bound per-module enabled/disabled configuration.</summary>
    public ModulesSettings ModulesSettings { get; }

    /// <summary>
    /// Gets the loader registered as a singleton by <c>AddModuleHost</c>. Pass it to
    /// <c>AddModuleHealthChecks</c> after the application pipeline has run
    /// <see cref="RegisterModules"/>, and to <c>InitializeDatabaseAsync</c>.
    /// </summary>
    public ModuleLoader ModuleLoader { get; }

    /// <summary>
    /// Runs <see cref="ModuleLoader.DiscoverAndRegister(IServiceCollection, IConfigurationBuilder, ApplicationSettings, ModulesSettings, IEnumerable{Assembly})"/>
    /// with the configuration, settings and module assemblies captured at
    /// <c>AddModuleHost</c> time.
    /// Register it as a step of the host's application pipeline
    /// (<c>pipeline.Register(moduleHost.RegisterModules)</c>) so every module handler lands in the
    /// container before <c>AddApplicationDecorators()</c> closes the pipeline.
    /// </summary>
    /// <param name="services">The service collection module registrations are added to.</param>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// Modules were discovered but none is enabled. A module is enabled only by a
    /// <c>Modules:{Name}</c> entry (its <c>Enabled</c> defaults to true), so a host whose
    /// <c>Modules</c> section is missing or misspelled would otherwise start healthy with no controllers, handlers or consumers: an outage
    /// that looks like a successful deploy.
    /// </exception>
    public void RegisterModules(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        ModuleLoader.DiscoverAndRegister(
            services,
            _configuration,
            ApplicationSettings,
            ModulesSettings,
            _moduleAssemblies);

        ThrowWhenNoModuleIsEnabled(ModuleLoader);
    }

    /// <summary>
    /// Fails start-up when discovery found modules and every one of them is disabled. A host that
    /// names no module assembly (none discovered) is left alone: it has nothing to enable.
    /// </summary>
    internal static void ThrowWhenNoModuleIsEnabled(ModuleLoader moduleLoader)
    {
        if (moduleLoader.EnabledModules.Count > 0 || moduleLoader.DisabledModuleNames.Count == 0)
        {
            return;
        }

        var names = string.Join(", ", moduleLoader.DisabledModuleNames);
        throw new InvalidOperationException(
            $"Every discovered module is disabled ({names}), so this host would serve nothing. " +
            $"A module is enabled only by 'Modules:{{Name}}:Enabled' = true (for example " +
            $"'Modules:{moduleLoader.DisabledModuleNames[0]}:Enabled'); check that the host's Modules " +
            "configuration section is present and spelled correctly.");
    }
}
