using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// Deletes the view-as grants older than <see cref="ViewAsSettings.RetentionDays"/> (ADR-137), as one
/// step of <see cref="AuditTrailCleanupJob"/>. A tenant that keeps its own copy of the grant table's
/// source is swept too, through a store resolved in that tenant's scope.
/// </summary>
/// <param name="scopeFactory">
/// Creates the scope of each database. Its grant store deletes nothing on a host that does not hold
/// the table.
/// </param>
/// <param name="registry">The entity-to-source registry.</param>
/// <param name="dataSourceResolver">Resolves the engine of the default source.</param>
/// <param name="options">Bound view-as settings (the retention window).</param>
/// <param name="timeProvider">Clock abstraction for the retention cutoff.</param>
/// <param name="logger">Logger for sweep diagnostics.</param>
internal sealed partial class ViewAsGrantRetention(
    IServiceScopeFactory scopeFactory,
    IEntityDataSourceRegistry registry,
    IDataSourceResolver dataSourceResolver,
    IOptions<ViewAsSettings> options,
    TimeProvider timeProvider,
    ILogger<ViewAsGrantRetention> logger)
{
    /// <summary>Deletes every grant whose view started before the retention window.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the grants are deleted.</returns>
    public async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().UtcDateTime.AddDays(-options.Value.RetentionDays);
        List<TenantDataSourceTarget> targets;
        using (var scope = scopeFactory.CreateScope())
        {
            targets = TenantDataSourceTargets.ExpandHome(
                scope.ServiceProvider,
                FrameworkTableTargets.ResolveHome<ViewAsGrant>(registry, dataSourceResolver, options.Value.DataSourceName));
        }

        foreach (var target in targets)
        {
            var sourceName = target.ToString();
            using var scope = scopeFactory.CreateTenantScope(target);
            var deleted = await scope.ServiceProvider.GetRequiredService<IViewAsGrantStore>()
                .DeleteIssuedBeforeAsync(cutoff, cancellationToken)
                .ConfigureAwait(false);
            if (deleted > 0)
            {
                LogPurged(logger, deleted, sourceName);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} view-as grants older than ViewAs:RetentionDays from {DataSourceName}")]
    private static partial void LogPurged(ILogger logger, int count, string dataSourceName);
}
