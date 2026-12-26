using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Scheduling;

/// <content>The store side of a registration: the row of every registered job and its schedule.</content>
public sealed partial class ScheduledJobRunner
{
    /// <summary>
    /// Reconciles the store against the registered jobs: inserts a row for a job seen for the first
    /// time, and rewrites the expression plus the next occurrence for a job whose schedule changed
    /// in code or configuration. An unparsable expression parks the row at
    /// <see cref="DateTime.MaxValue"/> and records <see cref="OutcomeSkipped"/> instead of throwing:
    /// one bad cron string in configuration must not stop every other job in the host. An expression
    /// longer than its column is parked the same way, and a job whose NAME does not fit, which cannot
    /// have a row at all, is left out: the database would refuse either, and with it the whole cycle.
    /// </summary>
    private async Task SyncRegistrationsAsync(
        ApplicationDbContext context,
        Dictionary<string, IScheduledJob> jobs,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        string[] names = [.. jobs.Keys];

        var existing = await context.Set<ScheduledJobEntry>().AsNoTracking()
            .Where(e => names.Contains(e.JobName))
            .Select(e => new { e.JobName, e.CronExpression })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var storedCron = existing.ToDictionary(e => e.JobName, e => e.CronExpression, StringComparer.Ordinal);
        var inserted = false;

        foreach (var job in jobs.Values)
        {
            if (job.Name.Length > MaxJobNameLength)
            {
                LogJobNameTooLong(logger, job.Name, job.Name.Length, MaxJobNameLength);
                continue;
            }

            var resolvedCron = ResolveCronExpression(_settings, job);
            var cron = StoredCronExpression(resolvedCron);
            if (storedCron.TryGetValue(job.Name, out var current)
                && string.Equals(current, cron, StringComparison.Ordinal))
            {
                // Unchanged: leave the row (and its computed NextRunOn) exactly as it is. Recomputing
                // here would push every schedule forward on every cycle and nothing would ever fire.
                continue;
            }

            var nextRun = ComputeFirstRun(job.Name, resolvedCron, now, out var parseError);

            if (storedCron.ContainsKey(job.Name))
            {
                await UpdateScheduleAsync(context, job.Name, cron, nextRun, parseError, cancellationToken)
                    .ConfigureAwait(false);
                LogScheduleChanged(logger, job.Name, current!, cron);
            }
            else
            {
                context.Add(new ScheduledJobEntry
                {
                    JobName = job.Name,
                    CronExpression = cron,
                    NextRunOn = nextRun ?? DateTime.MaxValue,
                    LastOutcome = parseError is null ? null : OutcomeSkipped,
                    LastError = ColumnWidth.Truncate(parseError, MaxErrorLength),
                });
                inserted = true;
                LogJobRegistered(logger, job.Name, cron);
            }
        }

        if (inserted)
        {
            // Plain SaveChangesAsync without a user id: ScheduledJobEntry is neither auditable nor an
            // aggregate root, so the interceptors have nothing to stamp and no events to capture.
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The text the row keeps for an expression: the expression itself, or a note in its place when it
    /// is longer than the column. The note is no valid expression, so a later correction always differs
    /// from it, and it is the same in every cycle, so an unchanged expression is not written again.
    /// </summary>
    private static string StoredCronExpression(string cron) =>
        cron.Length <= MaxCronExpressionLength
            ? cron
            : string.Create(CultureInfo.InvariantCulture, $"too long: {cron.Length} characters, limit {MaxCronExpressionLength}");

    /// <summary>
    /// Computes a new or changed job's first occurrence. A schedule that cannot be honored is logged
    /// and answers null with the reason in <paramref name="error"/>, which parks the row.
    /// </summary>
    private DateTime? ComputeFirstRun(string jobName, string cron, DateTime now, out string? error)
    {
        if (cron.Length > MaxCronExpressionLength)
        {
            LogCronExpressionTooLong(logger, jobName, cron.Length, MaxCronExpressionLength);
            error = string.Create(
                CultureInfo.InvariantCulture,
                $"The cron expression of job {jobName} has {cron.Length} characters; the limit is {MaxCronExpressionLength}.");
            return null;
        }

        var nextRun = TryGetNextOccurrence(cron, now, out error);
        if (error is not null)
        {
            LogInvalidCronExpression(logger, jobName, cron, error);
        }

        return nextRun;
    }

    /// <summary>
    /// Rewrites one row's expression and next occurrence through a set-based update, so a row a
    /// replica is currently executing is not disturbed by the change tracker.
    /// </summary>
    private static async Task UpdateScheduleAsync(
        ApplicationDbContext context,
        string jobName,
        string cron,
        DateTime? nextRun,
        string? parseError,
        CancellationToken cancellationToken)
    {
        var effectiveNextRun = nextRun ?? DateTime.MaxValue;

        if (parseError is null)
        {
            await context.Set<ScheduledJobEntry>()
                .Where(e => e.JobName == jobName)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(e => e.CronExpression, cron)
                          .SetProperty(e => e.NextRunOn, effectiveNextRun),
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var truncated = ColumnWidth.Truncate(parseError, MaxErrorLength);
        await context.Set<ScheduledJobEntry>()
            .Where(e => e.JobName == jobName)
            .ExecuteUpdateAsync(
                s => s.SetProperty(e => e.CronExpression, cron)
                      .SetProperty(e => e.NextRunOn, effectiveNextRun)
                      .SetProperty(e => e.LastOutcome, OutcomeSkipped)
                      .SetProperty(e => e.LastError, truncated),
                cancellationToken)
            .ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled job {JobName} registered with schedule \"{CronExpression}\"")]
    private static partial void LogJobRegistered(ILogger logger, string jobName, string cronExpression);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled job {JobName} schedule changed from \"{PreviousCronExpression}\" to \"{CronExpression}\"; next occurrence recomputed")]
    private static partial void LogScheduleChanged(ILogger logger, string jobName, string previousCronExpression, string cronExpression);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobName} has a cron expression of {Length} characters and will never run: the limit is {MaxLength}")]
    private static partial void LogCronExpressionTooLong(ILogger logger, string jobName, int length, int maxLength);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled job {JobName} has a name of {Length} characters and is not scheduled: the limit is {MaxLength}")]
    private static partial void LogJobNameTooLong(ILogger logger, string jobName, int length, int maxLength);
}
