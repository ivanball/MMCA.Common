using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Settings;

namespace MMCA.Common.Application.Modules;

/// <summary>
/// Discovers <see cref="IModule"/> implementations via reflection and registers them in
/// dependency order. A disabled module registers nothing: its name is recorded, and any contract of it
/// that an enabled module resolves is the host's to register (for example a remote client).
/// </summary>
public sealed partial class ModuleLoader
{
    private readonly List<IModule> _enabledModules = [];
    private readonly List<IModuleSeeder> _seeders = [];
    private readonly List<string> _disabledModuleNames = [];

    /// <summary>Gets the modules that were successfully registered.</summary>
    public IReadOnlyList<IModule> EnabledModules => _enabledModules;

    /// <summary>Gets the names of modules that were skipped because they are disabled in configuration.</summary>
    public IReadOnlyList<string> DisabledModuleNames => _disabledModuleNames;

    /// <summary>
    /// Optional logger for structured module loading diagnostics.
    /// Defaults to <see cref="NullLogger{T}"/> when not set.
    /// </summary>
    public ILogger<ModuleLoader> Logger { get; init; } = NullLogger<ModuleLoader>.Instance;

    /// <summary>
    /// Scans the given assemblies for <see cref="IModule"/> implementations, sorts them in
    /// dependency order via topological sort, and registers each enabled module into the DI
    /// container. Disabled modules are skipped and recorded in <see cref="DisabledModuleNames"/>.
    /// </summary>
    /// <param name="services">The service collection to register module services into.</param>
    /// <param name="configurationBuilder">
    /// The host's configuration, handed unchanged to each enabled module's <see cref="IModule.Register"/>.
    /// The loader adds no configuration source of its own: a module reads the host's configuration.
    /// </param>
    /// <param name="applicationSettings">Global application settings shared across modules.</param>
    /// <param name="modulesSettings">Per-module enabled/disabled configuration.</param>
    /// <param name="moduleAssemblies">
    /// The assemblies to scan for <see cref="IModule"/> and <see cref="IModuleSeeder"/>
    /// implementations. The host names them explicitly: an AppDomain scan only sees assemblies
    /// already loaded, so a module assembly that is referenced but not yet touched by any code path
    /// would be silently absent from discovery.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when a module with <see cref="IModule.RequiresDependencies"/> set to <see langword="true"/>
    /// has disabled dependencies not declared remote, when two modules (or two seeders) share a name,
    /// compared case-insensitively (the message names both types), or when the modules' declared
    /// dependencies form a cycle.
    /// </exception>
    public void DiscoverAndRegister(
        IServiceCollection services,
        IConfigurationBuilder configurationBuilder,
        ApplicationSettings applicationSettings,
        ModulesSettings modulesSettings,
        IEnumerable<System.Reflection.Assembly> moduleAssemblies)
    {
        // Scan the host-named assemblies for concrete IModule implementations. A missing transitive
        // reference fails GetTypes() for the whole assembly with a ReflectionTypeLoadException that
        // still carries every type that DID load: those are kept, so one unloadable type does not
        // make the assembly's modules vanish. Both failure shapes log at Error, because a module
        // that silently fails to register is an outage that looks like a configuration choice.
        var allTypes = moduleAssemblies
            .SelectMany(a =>
            {
                try
                {
                    return a.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    var loaderErrors = string.Join(
                        " | ",
                        ex.LoaderExceptions.Where(e => e is not null).Select(e => e!.Message));
                    LogAssemblyPartiallyLoaded(Logger, a.FullName ?? a.GetName().Name ?? "unknown", loaderErrors, ex);
                    return [.. ex.Types.OfType<Type>()];
                }
#pragma warning disable CA1031 // One unloadable assembly must not stop module discovery: it is logged and skipped
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    LogAssemblyScanFailed(Logger, a.FullName ?? a.GetName().Name ?? "unknown", ex.Message, ex);
                    return [];
                }
            })
            .ToList();

        var allModules = allTypes
            .Where(t => typeof(IModule).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
            .Select(t => (IModule)Activator.CreateInstance(t)!)
            .ToList();

        var allSeeders = IndexByName(
            allTypes
                .Where(t => typeof(IModuleSeeder).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
                .Select(t => (IModuleSeeder)Activator.CreateInstance(t)!),
            s => s.ModuleName,
            "module seeder");

        // Names are matched case-insensitively everywhere (settings, dependencies, seeders), so two
        // modules whose names differ only by case are the same module to the loader.
        var modulesByName = IndexByName(allModules, m => m.Name, "module");
        WarnOnUnmatchedSeeders(allSeeders, modulesByName);

        // Topological sort ensures each module's dependencies are registered before the module itself
        var sorted = TopologicalSort(allModules);

        foreach (var module in sorted)
        {
            if (!modulesSettings.IsModuleEnabled(module.Name))
            {
                LogModuleDisabled(Logger, module.Name);
                _disabledModuleNames.Add(module.Name);
                continue;
            }

            ValidateModuleDependencies(module, modulesSettings);
            RegisterEnabledModule(module, services, configurationBuilder, applicationSettings);

            if (allSeeders.TryGetValue(module.Name, out var seeder))
            {
                _seeders.Add(seeder);
            }
        }
    }

    /// <summary>
    /// Indexes <paramref name="items"/> by name, case-insensitively, failing with both types named when
    /// two share a name: the loader would otherwise register one silently or fail with a bare
    /// duplicate-key error that names neither type.
    /// </summary>
    private static Dictionary<string, T> IndexByName<T>(IEnumerable<T> items, Func<T, string> nameOf, string kind)
        where T : class
    {
        var byName = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var name = nameOf(item);
            if (byName.TryGetValue(name, out var existing))
            {
                throw new InvalidOperationException(
                    $"Two {kind}s share the name '{name}' (names match case-insensitively): " +
                    $"'{existing.GetType().FullName}' ({existing.GetType().Assembly.GetName().Name}) and " +
                    $"'{item.GetType().FullName}' ({item.GetType().Assembly.GetName().Name}). Rename one of them.");
            }

            byName.Add(name, item);
        }

        return byName;
    }

    /// <summary>
    /// Warns once per seeder whose <see cref="IModuleSeeder.ModuleName"/> names no discovered module: it
    /// can never run, which after a module rename silently drops that module's seeding. A seeder of a
    /// discovered but disabled module is skipped by design and not reported.
    /// </summary>
    private void WarnOnUnmatchedSeeders(Dictionary<string, IModuleSeeder> seeders, Dictionary<string, IModule> modulesByName)
    {
        foreach (var (moduleName, seeder) in seeders)
        {
            if (!modulesByName.ContainsKey(moduleName))
            {
                LogSeederUnmatched(Logger, seeder.GetType().FullName ?? seeder.GetType().Name, moduleName);
            }
        }
    }

    private void ValidateModuleDependencies(IModule module, ModulesSettings modulesSettings)
    {
        // A dependency is considered satisfied if the dependency module is enabled in-process
        // OR the consumer's ModuleSettings.RemoteDependencies declares it as remote (extracted
        // service). The host is responsible for actually wiring the cross-process replacement
        // (e.g., a typed gRPC client) after ModuleLoader.DiscoverAndRegister returns.
        var disabledDeps = module.Dependencies
            .Where(d => !modulesSettings.IsModuleEnabled(d))
            .ToList();

        var unsatisfiedDeps = disabledDeps
            .Where(d => !modulesSettings.IsDependencyRemote(module.Name, d))
            .ToList();

        if (unsatisfiedDeps.Count > 0 && module.RequiresDependencies)
        {
            throw new InvalidOperationException(
                $"Module '{module.Name}' requires [{string.Join(", ", unsatisfiedDeps)}] " +
                "which are disabled and not declared as remote dependencies. Either enable the " +
                "required modules, disable this module, or add the dependency name to " +
                $"Modules:{module.Name}:RemoteDependencies in configuration if it is satisfied " +
                "by an extracted microservice.");
        }

        foreach (var dependency in unsatisfiedDeps)
        {
            LogDependencyDisabledWarning(Logger, module.Name, dependency);
        }

        foreach (var dependency in disabledDeps.Except(unsatisfiedDeps, StringComparer.OrdinalIgnoreCase))
        {
            LogDependencyRemote(Logger, module.Name, dependency);
        }
    }

    private void RegisterEnabledModule(
        IModule module,
        IServiceCollection services,
        IConfigurationBuilder configurationBuilder,
        ApplicationSettings applicationSettings)
    {
        LogModuleRegistering(Logger, module.Name, module.Dependencies.Count);

        var sw = Stopwatch.StartNew();
        module.Register(services, configurationBuilder, applicationSettings);
        sw.Stop();
        LogModuleRegistered(Logger, module.Name, sw.ElapsedMilliseconds);
        _enabledModules.Add(module);
    }

    /// <summary>
    /// Invokes <see cref="IModuleSeeder.SeedAsync"/> on each discovered seeder
    /// whose module is enabled, in registration order.
    /// </summary>
    /// <param name="serviceProvider">The root service provider for resolving seeder dependencies.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when all module seeders have finished.</returns>
    public async Task SeedAllAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken)
    {
        foreach (var seeder in _seeders)
        {
            await seeder.SeedAsync(serviceProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Topological sort using Kahn's algorithm (BFS-based).
    /// Produces an ordering where each module appears after all of its declared dependencies,
    /// guaranteeing that DI registrations are available when dependents register.
    /// </summary>
    /// <param name="modules">All discovered module instances.</param>
    /// <returns>Modules sorted so that dependencies precede dependents.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a circular dependency is detected.</exception>
    private static List<IModule> TopologicalSort(List<IModule> modules)
    {
        var modulesByName = modules.ToDictionary(m => m.Name, m => m, StringComparer.OrdinalIgnoreCase);

        // inDegree[X] = number of unprocessed dependencies that X still requires
        var inDegree = modules.ToDictionary(m => m.Name, _ => 0, StringComparer.OrdinalIgnoreCase);

        // dependents[X] = list of modules that depend on X (reverse adjacency list)
        var dependents = modules.ToDictionary(m => m.Name, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);

        // Build the dependency graph
        foreach (var m in modules)
        {
            foreach (var dep in m.Dependencies)
            {
                if (!modulesByName.ContainsKey(dep))
                    continue; // dependency not discovered — validation happens during registration

                dependents[dep].Add(m.Name);
                inDegree[m.Name]++;
            }
        }

        // Seed the queue with modules that have no dependencies (in-degree = 0)
        var queue = new Queue<string>(
            inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var sorted = new List<IModule>(modules.Count);

        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            sorted.Add(modulesByName[name]);

            // Decrement in-degree for each dependent; enqueue when all dependencies are satisfied
            foreach (var dependent in dependents[name])
            {
                if (--inDegree[dependent] == 0)
                    queue.Enqueue(dependent);
            }
        }

        // If not all modules were emitted, the remaining ones form a cycle
        if (sorted.Count != modules.Count)
        {
            var cyclic = modules.Select(m => m.Name).Except(sorted.Select(m => m.Name));
            throw new InvalidOperationException(
                $"Circular dependency detected among modules: {string.Join(", ", cyclic)}");
        }

        return sorted;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Module '{ModuleName}' is disabled — skipping registration")]
    private static partial void LogModuleDisabled(ILogger logger, string moduleName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registering module '{ModuleName}' (dependencies: {DependencyCount})")]
    private static partial void LogModuleRegistering(ILogger logger, string moduleName, int dependencyCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Module '{ModuleName}' registered in {DurationMs}ms")]
    private static partial void LogModuleRegistered(ILogger logger, string moduleName, long durationMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Module '{ModuleName}' depends on '{DependencyName}' which is disabled; the host must register any of its contracts this module resolves")]
    private static partial void LogDependencyDisabledWarning(ILogger logger, string moduleName, string dependencyName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Module '{ModuleName}' depends on '{DependencyName}' which is satisfied by a remote service (declared in RemoteDependencies)")]
    private static partial void LogDependencyRemote(ILogger logger, string moduleName, string dependencyName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Module seeder '{SeederType}' names module '{ModuleName}', which no discovered module is called; it will never run")]
    private static partial void LogSeederUnmatched(ILogger logger, string seederType, string moduleName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to scan assembly '{AssemblyName}' for modules; none of its modules are registered: {Error}")]
    private static partial void LogAssemblyScanFailed(ILogger logger, string assemblyName, string error, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Assembly '{AssemblyName}' loaded only partially; its loadable modules are registered and the rest are missing. Loader errors: {LoaderErrors}")]
    private static partial void LogAssemblyPartiallyLoaded(ILogger logger, string assemblyName, string loaderErrors, Exception exception);
}
