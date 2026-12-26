using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Persistence.Retention;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Administration;

/// <summary>
/// Background service that periodically purges spent outbox and inbox rows from every relational
/// data source in use. It runs three sweeps, each on its OWN retention window, so turning one off
/// never silently turns another off with it; the service is enabled when any window is above zero.
/// <list type="bullet">
///   <item><b>Processed</b> outbox rows older than <see cref="OutboxSettings.RetentionDays"/>: without
///   this sweep the outbox table, which stores serialized event payloads that may contain personal
///   data, grows without bound (ADR-003 / ADR-005). <c>0</c> keeps them forever.</item>
///   <item><b>Dead-lettered</b> outbox rows (retries exhausted or event type unresolvable, never
///   delivered) once <see cref="OutboxSettings.DeadLetterRetentionDays"/> has elapsed since they were
///   dead-lettered, each deletion logged at Warning with its count. Set that window wider than
///   <see cref="OutboxSettings.RetentionDays"/> to keep undelivered payloads around long enough to
///   diagnose them and replay them through <c>IOutboxAdministration</c>.</item>
///   <item><b>Inbox</b> rows older than <see cref="InboxSettings.RetentionDays"/>, the host's dedup
///   horizon, only where the inbox is enabled (<see cref="MessageBusSettings.IsInboxEnabled"/>).
///   <c>0</c> keeps them forever.</item>
/// </list>
/// </summary>
/// <param name="scopeFactory">Factory for creating a DI scope per sweep.</param>
/// <param name="logger">Logger for cleanup diagnostics.</param>
/// <param name="outboxOptions">Configurable outbox settings (the two outbox windows + sweep interval).</param>
/// <param name="inboxPosture">The resolved inbox posture supplying the inbox window; the inbox sweep
/// runs only when <see cref="MessageBusSettings.IsInboxEnabled"/> is true.</param>
/// <param name="tableTargets">
/// Decides which databases hold an outbox (and inbox) table this host sweeps, including the
/// per-tenant copies the shared sweep would never reach.
/// </param>
/// <param name="timeProvider">Clock abstraction for the sweep interval and the retention cutoff;
/// injected so tests can drive the hour-scale loop deterministically.</param>
/// <param name="cycleLock">
/// The lock that runs the sweep on one replica per interval (see
/// <see cref="PeriodicBackgroundService.CycleLock"/>), or <see langword="null"/> to sweep on every replica.
/// </param>
public sealed partial class OutboxCleanupService(
    IServiceScopeFactory scopeFactory,
    ILogger<OutboxCleanupService> logger,
    IOptions<OutboxSettings> outboxOptions,
    InboxPosture inboxPosture,
    FrameworkTableTargets tableTargets,
    TimeProvider timeProvider,
    IDistributedLock? cycleLock = null)
    : PeriodicBackgroundService(timeProvider, logger)
{
    private readonly OutboxSettings _settings = outboxOptions.Value;

    /// <summary>The processed-row window in days; 0 keeps processed rows forever.</summary>
    private readonly int _processedDays = outboxOptions.Value.RetentionDays;

    /// <summary>
    /// The dead-letter window in days: <c>DeadLetterRetentionDays</c>, falling back to
    /// <c>RetentionDays</c> when it is 0; 0 keeps dead letters forever.
    /// </summary>
    private readonly int _deadLetterDays = outboxOptions.Value.DeadLetterRetentionDays > 0
        ? outboxOptions.Value.DeadLetterRetentionDays
        : outboxOptions.Value.RetentionDays;

    /// <summary>The inbox window in days; 0 when the host has no inbox or keeps its rows forever.</summary>
    private readonly int _inboxDays = inboxPosture.RetentionDays;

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
            if (_processedDays <= 0 && _deadLetterDays <= 0 && _inboxDays <= 0)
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

    private async Task PurgeAsync(CancellationToken cancellationToken)
    {
        // One clock read per cycle, so the three windows are measured from the same instant.
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        foreach (var target in GetRelationalTargets())
        {
            var sourceName = target.ToString();
            try
            {
                // The tenant is set before the context is asked for (see CreateTenantScope).
                using var scope = scopeFactory.CreateTenantScope(target);

                var dbContextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory>();
                var context = dbContextFactory.GetDbContext(target.Source);

                if (_processedDays > 0)
                {
                    await PurgeProcessedAsync(context, CutoffFor(now, _processedDays), sourceName, cancellationToken).ConfigureAwait(false);
                }

                if (_deadLetterDays > 0)
                {
                    await SweepDeadLettersAsync(context, CutoffFor(now, _deadLetterDays), sourceName, cancellationToken).ConfigureAwait(false);
                }

                if (_inboxDays > 0)
                {
                    await PurgeInboxAsync(context, CutoffFor(now, _inboxDays), sourceName, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // One unreachable database must not stop the others from being purged
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // One unreachable database must not stop the others from being purged.
                LogSourcePurgeError(logger, sourceName, ex);
            }
        }
    }

    /// <summary>
    /// Handles the dead-lettered rows of one source. They keep <c>ProcessedOn</c> null forever, so
    /// the <see cref="OutboxProcessor"/>'s poll excludes them (<c>DeadLetteredOn IS NULL</c>) but the
    /// processed sweep never reaches them either: they accumulate AND stay in the
    /// <c>ProcessedOn IS NULL</c> pending index that every poll re-scans.
    /// <para>
    /// Their window is <c>Outbox:DeadLetterRetentionDays</c>, falling back to <c>RetentionDays</c>
    /// (it runs even when <c>RetentionDays</c> is 0 and only processed rows are kept forever), and
    /// it runs from the moment the row was dead-lettered: the sweep keys on
    /// <c>DeadLetteredOn</c>, which the processor stamps on both dead-letter paths (retries
    /// exhausted, unresolvable type), a replay clears, and the next dead-lettering re-stamps. A
    /// replayed row therefore gets a full window again instead of being purged on the next sweep,
    /// and a row is never judged by a <c>MaxRetries</c> value that has since changed. Past it they are
    /// deleted, and the deletion is logged at Warning with its count, because it destroys the only
    /// record that the event was ever raised. Widen the window to keep them available for diagnosis
    /// and for replay through <c>IOutboxAdministration.ReplayDeadLettersAsync</c>.
    /// </para>
    /// </summary>
    private Task SweepDeadLettersAsync(
        ApplicationDbContext context,
        DateTime deadLetterCutoff,
        string sourceName,
        CancellationToken cancellationToken) =>

        // Reported even when a later batch fails: this deletes the only record the event was raised.
        BatchedDelete.DeleteAsync<OutboxMessage, DateTime?>(
            context,
            m => m.ProcessedOn == null
                && m.DeadLetteredOn != null
                && m.DeadLetteredOn < deadLetterCutoff,
            m => m.DeadLetteredOn,
            deadLettered =>
            {
                if (deadLettered > 0)
                {
                    LogDeadLetterPurged(logger, deadLettered, sourceName);
                }
            },
            cancellationToken);

    private Task PurgeProcessedAsync(
        ApplicationDbContext context,
        DateTime cutoff,
        string sourceName,
        CancellationToken cancellationToken) =>
        BatchedDelete.DeleteAsync<OutboxMessage, DateTime?>(
            context,
            m => m.ProcessedOn != null && m.ProcessedOn < cutoff,
            m => m.ProcessedOn,
            deleted =>
            {
                if (deleted > 0)
                {
                    LogPurged(logger, deleted, sourceName);
                }
            },
            cancellationToken);

    private Task PurgeInboxAsync(
        DbContext context,
        DateTime cutoff,
        string sourceName,
        CancellationToken cancellationToken) =>
        BatchedDelete.DeleteAsync<InboxMessage, DateTime>(
            context,
            m => m.ProcessedOn < cutoff,
            m => m.ProcessedOn,
            inboxDeleted =>
            {
                if (inboxDeleted > 0)
                {
                    LogInboxPurged(logger, inboxDeleted, sourceName);
                }
            },
            cancellationToken);

    /// <summary>
    /// The units this sweep visits: the same relational sources the <see cref="OutboxProcessor"/>
    /// drains (every source backing a registered entity plus the configured publish target; Cosmos
    /// has no outbox table) against the shared database, plus one extra unit per tenant that keeps
    /// its own copy of a source (whose outbox and inbox tables live in a database nothing else opens).
    /// </summary>
    internal IReadOnlyList<TenantDataSourceTarget> GetRelationalTargets() =>
        tableTargets.Relational(_settings.DataSource, _settings.DatabaseName);

    private static DateTime CutoffFor(DateTime now, int days) => now.Subtract(TimeSpan.FromDays(days));

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox cleanup disabled: Outbox:RetentionDays, the dead-letter window (Outbox:DeadLetterRetentionDays, falling back to RetentionDays) and Inbox:RetentionDays (or the inbox itself) are all off")]
    private static partial void LogCleanupDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} processed outbox messages older than retention from {DataSourceName}")]
    private static partial void LogPurged(ILogger logger, int count, string dataSourceName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Purged {Count} dead-lettered (retries exhausted or event type unresolvable) outbox messages older than retention from {DataSourceName}")]
    private static partial void LogDeadLetterPurged(ILogger logger, int count, string dataSourceName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} processed inbox messages older than retention from {DataSourceName}")]
    private static partial void LogInboxPurged(ILogger logger, int count, string dataSourceName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox cleanup encountered an error")]
    private static partial void LogCleanupError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox cleanup failed for data source {DataSourceName}")]
    private static partial void LogSourcePurgeError(ILogger logger, string dataSourceName, Exception exception);
}
