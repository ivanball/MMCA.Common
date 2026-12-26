using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Notifications;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.UserNotifications;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

namespace MMCA.Common.Infrastructure.Notifications;

/// <summary>
/// Background service that retires notification rows past
/// <see cref="NotificationSettings.RetentionDays"/>: every inbox row (<see cref="UserNotification"/>)
/// created before the cutoff, then every sent notification (<see cref="PushNotification"/>) created
/// before the cutoff that no live inbox row still points at.
/// <para>
/// <b>Why soft delete.</b> The sibling sweeps (outbox, internal commands, refresh sessions, audit
/// trail) hard-delete framework bookkeeping rows, and their shared batching helper refuses an
/// auditable entity because such rows are deleted by setting <c>IsDeleted</c>. Both notification
/// tables are auditable aggregates, so the sweep follows the same rule: it sets <c>IsDeleted</c> and
/// <c>DeletedOn</c>, which removes the rows from every inbox, unread count and history read (and from
/// the soft-delete-filtered indexes those reads seek), without erasing them from audit and erasure
/// accounting. The update is set-based and batched, like the hard-delete sweeps.
/// </para>
/// <para>
/// <b>One logical source.</b> Both tables live in the <c>Notification</c> logical database, so the
/// sweep resolves that one physical source through the entity registry, as the refresh-session sweep
/// does, and like it also visits each tenant that keeps its own copy of the source. Registered by <c>AddNotificationInfrastructure(configuration)</c> when
/// <see cref="NotificationSettings.RetentionEnabled"/> is set.
/// </para>
/// </summary>
/// <param name="scopeFactory">Factory for the DI scope each sweep resolves its context from.</param>
/// <param name="logger">Logger for sweep diagnostics; the per-sweep counts are logged here.</param>
/// <param name="options">Bound notification settings (retention window and sweep interval).</param>
/// <param name="timeProvider">Clock for the sweep interval and the retention cutoff.</param>
/// <param name="cycleLock">
/// The lock that runs the sweep on one replica per interval (see
/// <see cref="PeriodicBackgroundService.CycleLock"/>), or <see langword="null"/> to sweep on every replica.
/// </param>
internal sealed partial class NotificationCleanupService(
    IServiceScopeFactory scopeFactory,
    ILogger<NotificationCleanupService> logger,
    IOptions<NotificationSettings> options,
    TimeProvider timeProvider,
    IDistributedLock? cycleLock = null)
    : PeriodicBackgroundService(timeProvider, logger)
{
    /// <summary>The most rows one update statement retires.</summary>
    internal const int BatchSize = 1000;

    private readonly NotificationSettings _settings = options.Value;

    // Not the timeProvider parameter itself: the base constructor already receives it, and capturing
    // the same parameter into this type's state would be CS9107.
    private readonly TimeProvider _timeProvider = timeProvider;

    /// <inheritdoc />
    /// <remarks>
    /// The purge is idempotent, so it runs on one replica per interval when the host registers a lock
    /// (<c>AddInfrastructure</c> always does) rather than once per replica.
    /// </remarks>
    protected override IDistributedLock? CycleLock => cycleLock;

    /// <inheritdoc />
    protected override IBackgroundWorkHold? WorkHold => BackgroundWorkGate.FindHold(scopeFactory);

    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromHours(_settings.CleanupIntervalHours);

    /// <summary>
    /// Gets one full interval: the first sweep waits a whole interval so cleanup never competes with
    /// startup or migration work.
    /// </summary>
    protected override TimeSpan StartupDelay => Interval;

    /// <inheritdoc />
    protected override bool IsEnabled
    {
        get
        {
            // Registration is already gated on the switch; this second check keeps a host that
            // registers the service by hand honest.
            if (!_settings.RetentionEnabled)
            {
                LogCleanupDisabled(logger);
                return false;
            }

            return true;
        }
    }

    /// <inheritdoc />
    protected override Task ExecuteCycleAsync(CancellationToken stoppingToken) => PurgeAsync(stoppingToken);

    /// <inheritdoc />
    protected override void LogCycleFailure(Exception exception) => LogCleanupError(logger, exception);

    /// <summary>
    /// Runs one sweep. Internal so tests can drive one sweep without advancing the hour-scale loop.
    /// </summary>
    /// <param name="cancellationToken">Stops the sweep between batches.</param>
    internal async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoff = now.Subtract(TimeSpan.FromDays(_settings.RetentionDays));

        foreach (var target in GetTargets())
        {
            var sourceName = target.ToString();
            try
            {
                await PurgeTargetAsync(target, sourceName, cutoff, now, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // One unreachable database must not stop the others from being swept
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogSourcePurgeError(logger, sourceName, ex);
            }
        }
    }

    /// <summary>The databases holding both tables: the shared one, then each tenant's own copy.</summary>
    private List<TenantDataSourceTarget> GetTargets()
    {
        using var scope = scopeFactory.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IEntityDataSourceRegistry>();
        if (registry.TryGetDataSourceKey(typeof(UserNotification).FullName!, out var key))
        {
            return TenantDataSourceTargets.ExpandHome(scope.ServiceProvider, key);
        }

        LogTablesNotMapped(logger);
        return [];
    }

    private async Task PurgeTargetAsync(
        TenantDataSourceTarget target,
        string sourceName,
        DateTime cutoff,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // The tenant is set before the context is asked for (see CreateTenantScope).
        using var scope = scopeFactory.CreateTenantScope(target);
        var context = scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(target.Source);
        if (context.Model.FindEntityType(typeof(UserNotification)) is null
            || context.Model.FindEntityType(typeof(PushNotification)) is null)
        {
            LogTablesNotMapped(logger);
            return;
        }

        // Logged on every sweep, zero included: the line is the operator's evidence that retention runs.
        var (inboxRows, notifications) = await RetireAsync(context, cutoff, now, BatchSize, cancellationToken).ConfigureAwait(false);
        LogPurged(logger, inboxRows, notifications, _settings.RetentionDays, sourceName);
    }

    /// <summary>
    /// Retires the rows of one context: inbox rows created before <paramref name="cutoff"/> first,
    /// then the notifications created before it that no live inbox row still points at, so a
    /// notification is only retired once nothing visible refers to it. Internal so tests can run it
    /// against a real context.
    /// </summary>
    /// <param name="context">The context holding both tables.</param>
    /// <param name="cutoff">Rows created before this instant are past retention.</param>
    /// <param name="now">The instant stamped as <c>DeletedOn</c>.</param>
    /// <param name="batchSize">The most rows one update statement retires (<see cref="BatchSize"/> in the sweep).</param>
    /// <param name="cancellationToken">Stops the sweep between batches.</param>
    /// <returns>The inbox rows and the notifications retired.</returns>
    internal static async Task<(int InboxRows, int Notifications)> RetireAsync(
        DbContext context,
        DateTime cutoff,
        DateTime now,
        int batchSize,
        CancellationToken cancellationToken)
    {
        int inboxRows = await SoftDeleteAsync<UserNotification>(
            context,
            u => u.CreatedOn < cutoff,
            now,
            batchSize,
            cancellationToken).ConfigureAwait(false);

        var liveInbox = context.Set<UserNotification>();
        int notifications = await SoftDeleteAsync<PushNotification>(
            context,
            p => p.CreatedOn < cutoff && !liveInbox.Any(u => u.PushNotificationId == p.Id),
            now,
            batchSize,
            cancellationToken).ConfigureAwait(false);

        return (inboxRows, notifications);
    }

    /// <summary>
    /// Soft-deletes every live row matching <paramref name="predicate"/>, a batch at a time: ids are
    /// read in key order and retired by id, so a first sweep over a long-neglected table is many short
    /// statements rather than one long one. The soft-delete query filter keeps already-retired rows
    /// out of every batch. Cancellation is observed between batches.
    /// </summary>
    private static async Task<int> SoftDeleteAsync<TEntity>(
        DbContext context,
        Expression<Func<TEntity, bool>> predicate,
        DateTime now,
        int batchSize,
        CancellationToken cancellationToken)
        where TEntity : AuditableBaseEntity<int>
    {
        var total = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            List<int> ids = await context.Set<TEntity>().AsNoTracking()
                .Where(predicate)
                .OrderBy(e => e.Id)
                .Select(e => e.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (ids.Count == 0)
            {
                break;
            }

            total += await context.Set<TEntity>()
                .Where(e => ids.Contains(e.Id))
                .ExecuteUpdateAsync(
                    s => s.SetProperty(e => e.IsDeleted, true)
                          .SetProperty(e => e.DeletedOn, (DateTime?)now),
                    cancellationToken)
                .ConfigureAwait(false);

            if (ids.Count < batchSize)
            {
                break;
            }
        }

        return total;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification retention disabled: Notifications:RetentionEnabled is false")]
    private static partial void LogCleanupDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retired {InboxCount} inbox rows and {NotificationCount} notifications older than {RetentionDays} days in {DataSourceName}")]
    private static partial void LogPurged(ILogger logger, int inboxCount, int notificationCount, int retentionDays, string dataSourceName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification retention found no notification tables in this host's model; nothing to sweep")]
    private static partial void LogTablesNotMapped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Notification retention sweep failed for data source {DataSourceName}")]
    private static partial void LogSourcePurgeError(ILogger logger, string dataSourceName, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Notification retention sweep encountered an error")]
    private static partial void LogCleanupError(ILogger logger, Exception exception);
}
