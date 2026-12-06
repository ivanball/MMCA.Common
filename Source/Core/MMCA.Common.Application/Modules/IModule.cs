using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Settings;

namespace MMCA.Common.Application.Modules;

public interface IModule
{
    /// <summary>
    /// The display name of the module (e.g., "Catalog", "Sales").
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Names of other modules this module depends on at runtime.
    /// </summary>
    IReadOnlyList<string> Dependencies => [];

    /// <summary>
    /// When true, registration throws if any declared dependency is disabled and not declared remote
    /// in the module's <c>RemoteDependencies</c> setting.
    /// When false (default), disabled dependencies are tolerated: the module starts and any contract of the
    /// disabled dependency it resolves must be registered by the host (for example a remote client).
    /// </summary>
    bool RequiresDependencies => false;

    /// <summary>
    /// Registers module services, configuration, and infrastructure into the DI container.
    /// </summary>
    void Register(IServiceCollection services, IConfigurationBuilder configuration, ApplicationSettings applicationSettings);
}
