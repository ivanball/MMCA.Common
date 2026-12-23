using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Retention;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// The framework's own recurring job: purges <see cref="AuditTrailEntry"/> rows older than
/// <see cref="AuditTrailSettings.RetentionDays"/> from every relational data source in use, and the
/// other audit record the framework keeps, the view-as grants older than
/// <see cref="ViewAsSettings.RetentionDays"/> (ADR-137).
/// </summary>
/// <remarks>
/// <para>
/// A change trail grows monotonically and stores values that may describe a data subject, so a
/// retention window is not optional housekeeping: it is what keeps the table from becoming both a
/// cost centre and an unbounded data-protection liability (ADR-005).
/// </para>
/// <para>
/// <b>A retention of <c>0</c> days turns the purge off.</b> The job then deletes nothing and logs
/// that it is disabled on each run. That is the host's explicit choice to keep the whole history
/// (an archive the business or a regulator requires) and to take over both consequences above.
/// </para>
/// <para>
/// <b>The view-as grants follow their own retention only.</b> Turning the trail or its purge off is a
/// choice about the change history, so the grants are deleted either way. On a host that does not
/// hold the grant table the store answers without a query.
/// </para>
/// <para>
/// <b>It only runs if the host also runs the scheduler.</b> <c>AddAuditTrail</c> registers this job,
/// but a job with no runner never executes: the host must also call <c>AddScheduledJobs</c> and set
/// <c>Scheduler:Enabled</c>. A host that records the trail without the scheduler is fully supported
/// and keeps recording; pruning is then the operator's job.
/// </para>
/// <para>
/// Deletion is set-based and batched: ids are read a page at a time and removed with
/// <c>ExecuteDelete</c>, so a first sweep over a long-neglected table does not become one enormous
/// transaction, and no row is ever materialized as an entity.
/// </para>
/// </remarks>
/// <param name="dbContextFactory">Scoped factory for the context of each data source being swept.</param>
/// <param name="tableTargets">
/// Decides which databases hold a trail table, including each tenant whose own database holds its
/// own copy (which the shared sweep never reaches).
/// </param>
/// <param name="logger">Logger for sweep diagnostics.</param>
/// <param name="options">Bound audit-trail settings (the retention window).</param>
/// <param name="timeProvider">Clock abstraction for the retention cutoff.</param>
/// <param name="scopeFactory">
/// Creates the per-tenant scope a database-per-tenant sweep needs. Defaulted: a host without
/// tenancy never leaves the job's own scope.
/// </param>
/// <param name="viewAsGrants">Deletes the old view-as grants; <c>AddAuditTrail</c> registers it.</param>
internal sealed partial class AuditTrailCleanupJob(
    IDbContextFactory dbContextFactory,
    FrameworkTableTargets tableTargets,
    ILogger<AuditTrailCleanupJob> logger,
    IOptions<AuditTrailSettings> options,
    TimeProvider timeProvider,
    IServiceScopeFactory? scopeFactory = null,
    ViewAsGrantRetention? viewAsGrants = null) : IScheduledJob
{
    private readonly AuditTrailSettings _settings = options.Value;

    /// <inheritdoc />
    public string Name => "audit-trail-cleanup";

    /// <inheritdoc />
    /// <remarks>Daily at 03:00 UTC: off the daily peak for every time zone this framework runs in.</remarks>
    public string CronExpression => "0 3 * * *";

    /// <inheritdoc />
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (viewAsGrants is not null)
        {
            await viewAsGrants.PurgeAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!_settings.Enabled)
        {
            return;
        }

        // 0 means "keep for ever". Returning here, before a cutoff exists, is what keeps the value
        // from ever being read as "older than now", which would purge the whole table.
        if (_settings.RetentionDays <= 0)
        {
            LogCleanupDisabled(logger);
            return;
        }

        var cutoff = timeProvider.GetUtcNow().UtcDateTime.Subtract(TimeSpan.FromDays(_settings.RetentionDays));

        foreach (var target in tableTargets.Relational())
        {
            await PurgeTargetAsync(target, cutoff, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sweeps one target. The shared database is swept on the job's own scope; a tenant that keeps
    /// its own database needs a fresh scope with that tenant set, because the scoped context factory
    /// binds one database per scope and the job's scope is already bound to the shared one.
    /// </summary>
    private async Task PurgeTargetAsync(
        TenantDataSourceTarget target,
        DateTime cutoff,
        CancellationToken cancellationToken)
    {
        if (target.TenantId is null || scopeFactory is null)
        {
            await PurgeWithFactoryAsync(dbContextFactory, target, cutoff, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var scope = scopeFactory.CreateTenantScope(target);
        await PurgeWithFactoryAsync(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory>(),
            target,
            cutoff,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves the target's context from <paramref name="factory"/> and purges it.</summary>
    private Task PurgeWithFactoryAsync(
        IDbContextFactory factory,
        TenantDataSourceTarget target,
        DateTime cutoff,
        CancellationToken cancellationToken)
    {
        var context = factory.GetDbContext(target.Source);

        // Cosmos is already excluded, but a relational source can still lack the table when the
        // host disabled the trail after it was written, so the model is the authority.
        if (context.Model.FindEntityType(typeof(AuditTrailEntry)) is null)
        {
            return Task.CompletedTask;
        }

        var sourceName = target.ToString();
        return BatchedDelete.DeleteAsync<AuditTrailEntry, DateTime>(
            context,
            row => row.ChangedOn < cutoff,
            row => row.ChangedOn,
            deleted =>
            {
                if (deleted > 0)
                {
                    LogPurged(logger, deleted, sourceName);
                }
            },
            cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Audit trail cleanup disabled: AuditTrail:RetentionDays is 0")]
    private static partial void LogCleanupDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} audit trail rows older than retention from {DataSourceName}")]
    private static partial void LogPurged(ILogger logger, int count, string dataSourceName);
}
