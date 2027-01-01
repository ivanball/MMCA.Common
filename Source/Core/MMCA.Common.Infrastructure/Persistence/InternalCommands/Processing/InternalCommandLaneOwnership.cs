using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <summary>
/// One dedicated lane's claim on a command type. A host has one of these per lane; the shared
/// <see cref="InternalCommandProcessor"/> reads them once, on its first cycle, and its fetch and count
/// exclude every owned type. It is registered only together with the lane that drains the type
/// (<see cref="Register"/>), so a host without lanes polls exactly the pending predicate.
/// </summary>
/// <param name="LaneName">The lane name, unique in the host: it tags the lane's metrics and keys its wake-up.</param>
/// <param name="CommandType">The stored command name the lane owns.</param>
internal sealed record InternalCommandLaneOwnership(string LaneName, string CommandType)
{
    /// <summary>
    /// Registers a lane: this claim and the hosted service that drains it. Does nothing when
    /// <c>InternalCommands:Enabled</c> is false (this host drains no queue) or when the command type
    /// already has a lane.
    /// </summary>
    /// <param name="services">The collection being configured.</param>
    /// <param name="configuration">Application configuration, read for the queue's own flag.</param>
    /// <param name="createLane">Builds the lane once the provider exists.</param>
    /// <exception cref="ArgumentException">Another command type already has a lane of this name.</exception>
    public void Register(
        IServiceCollection services,
        IConfiguration configuration,
        Func<IServiceProvider, InternalCommandLane> createLane)
    {
        var queue = configuration.GetSection(InternalCommandsSettings.SectionName).Get<InternalCommandsSettings>()
            ?? new InternalCommandsSettings();
        var existing = services.Select(d => d.IsKeyedService ? null : d.ImplementationInstance)
            .OfType<InternalCommandLaneOwnership>()
            .ToList();

        if (!queue.Enabled || existing.Exists(o => string.Equals(o.CommandType, CommandType, StringComparison.Ordinal)))
        {
            return;
        }

        if (existing.Exists(o => string.Equals(o.LaneName, LaneName, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"The internal-command lane '{LaneName}' already drains another command type; give '{CommandType}' a lane name of its own.",
                nameof(services));
        }

        services.AddSingleton(this);

        // A plain singleton with a factory: AddHostedService goes through TryAddEnumerable, which
        // refuses a factory registration of IHostedService.
        services.AddSingleton<IHostedService>(provider => new InternalCommandLaneProcessor(
            ActivatorUtilities.CreateInstance<InternalCommandProcessor>(provider),
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<InternalCommandLaneProcessor>>(),
            provider.GetRequiredService<IInternalCommandSignal>(),
            provider.GetRequiredService<FrameworkTableTargets>(),
            provider.GetRequiredService<TimeProvider>(),
            createLane(provider)));
    }
}
