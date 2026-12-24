using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <content>Reads one source's runnable rows: the step this loop and every dedicated lane share.</content>
public sealed partial class InternalCommandProcessor
{
    /// <summary>
    /// Reads the oldest runnable rows of one source, counts its backlog, publishes how overdue its
    /// oldest row is, and splits the rows into those due now and those that only inform the wait.
    /// </summary>
    /// <param name="context">The context to read through.</param>
    /// <param name="sourceName">The source name, used as a telemetry tag.</param>
    /// <param name="lane">The dedicated lane that reads, or <see langword="null"/> for the shared loop.</param>
    /// <param name="now">The cycle's instant.</param>
    /// <param name="slice">Narrows the runnable rows to the command types this reader drains.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The rows in <c>ScheduledOn</c> order, with the split and the backlog.</returns>
    internal async Task<DueRows> ReadDueRowsAsync(
        ApplicationDbContext context,
        string sourceName,
        string? lane,
        DateTime now,
        Func<IQueryable<InternalCommandMessage>, IQueryable<InternalCommandMessage>> slice,
        CancellationToken cancellationToken)
    {
        // Rows under another replica's unexpired lease are skipped entirely.
        var runnable = slice(context.Set<InternalCommandMessage>().AsNoTracking()
            .Where(c => c.ProcessedOn == null
                && c.DeadLetteredOn == null
                && (c.ClaimedUntil == null || c.ClaimedUntil < now)));

        var candidates = await FetchCandidatesAsync(runnable, sourceName, lane, cancellationToken).ConfigureAwait(false);
        var pendingDepth = await CountPendingAsync(runnable, sourceName, lane, candidates.Count, cancellationToken)
            .ConfigureAwait(false);

        // The fetch is ordered by ScheduledOn over exactly the pending predicate, so its first row IS
        // the oldest: the gauge costs no extra query, only a subtraction, and a row still in the
        // future reports zero because it is not yet late.
        var oldestDueAge = candidates.Count == 0 ? 0 : Math.Max((now - candidates[0].ScheduledOn).TotalSeconds, 0);
        if (lane is null)
        {
            InternalCommandMetrics.SetOldestDueAge(sourceName, oldestDueAge);
        }
        else
        {
            InternalCommandMetrics.SetLaneOldestDueAge(lane, sourceName, oldestDueAge);
        }

        // Split the ordered batch: the due prefix runs now, the remainder only informs the wait.
        var cutoff = now.Subtract(TimeSpan.FromSeconds(Settings.ProcessingDelaySeconds));
        var dueCount = 0;
        while (dueCount < candidates.Count && candidates[dueCount].ScheduledOn <= cutoff)
        {
            dueCount++;
        }

        return new DueRows(
            candidates,
            dueCount,
            dueCount < candidates.Count ? candidates[dueCount].ScheduledOn : null,
            pendingDepth);
    }

    /// <summary>
    /// Fetches the oldest runnable rows. No <c>ScheduledOn</c> cutoff in SQL, so the caller can
    /// smart-wait until the earliest upcoming row becomes due; ordering by <c>ScheduledOn</c>
    /// guarantees due rows sort before upcoming ones.
    /// </summary>
    private async Task<List<InternalCommandMessage>> FetchCandidatesAsync(
        IQueryable<InternalCommandMessage> runnable,
        string sourceName,
        string? lane,
        CancellationToken cancellationToken)
    {
        using var pollActivity = StartPollActivity(sourceName, lane);

        return await runnable
            .OrderBy(c => c.ScheduledOn)
            .ThenBy(c => c.Id)
            .Take(Settings.BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Backlog depth, derived from the fetch wherever it can be: a batch that came back short IS the
    /// whole backlog, so the steady state costs nothing extra. Only a saturated batch (exactly the
    /// state an operator alerts on) pays for a COUNT, inside the same suppressed poll activity.
    /// </summary>
    private async Task<long> CountPendingAsync(
        IQueryable<InternalCommandMessage> runnable,
        string sourceName,
        string? lane,
        int fetchedCount,
        CancellationToken cancellationToken)
    {
        if (fetchedCount < Settings.BatchSize)
        {
            return fetchedCount;
        }

        using var pollActivity = StartPollActivity(sourceName, lane);

        return await runnable.LongCountAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the activity every queue read runs inside, so <c>OutboxPollFilterProcessor</c> can
    /// suppress it and its SqlClient child span from export: an idle fleet polling around the clock
    /// would otherwise dominate telemetry ingestion.
    /// </summary>
    private static Activity? StartPollActivity(string sourceName, string? lane)
    {
        var pollActivity = InternalCommandActivitySource.StartActivity(PollActivityName);
        pollActivity?.SetTag("messaging.internal_commands.data_source", sourceName);
        if (lane is not null)
        {
            pollActivity?.SetTag("messaging.internal_commands.lane", lane);
        }

        return pollActivity;
    }

    /// <summary>One source's runnable rows for a cycle.</summary>
    /// <param name="Candidates">The rows, oldest first, at most one batch.</param>
    /// <param name="DueCount">How many of them, from the start, are due now.</param>
    /// <param name="EarliestUpcoming">When the first row that is not due yet becomes due, if there is one.</param>
    /// <param name="PendingDepth">The source's whole backlog.</param>
    internal sealed record DueRows(
        List<InternalCommandMessage> Candidates,
        int DueCount,
        DateTime? EarliestUpcoming,
        long PendingDepth);
}
