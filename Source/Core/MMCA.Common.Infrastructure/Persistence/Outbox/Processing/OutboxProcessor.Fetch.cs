using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

public sealed partial class OutboxProcessor
{
    /// <summary>
    /// Fetches one source's work for this cycle and observes its backlog. The plain fetch drives the
    /// two backlog gauges (depth and oldest pending age) in every case; when its window holds any
    /// keyed row, the window is fetched again without the rows their key blocks
    /// (<see cref="UnblockedCandidates"/>), so a blocked or bursty key occupies at most one of the
    /// <c>BatchSize</c> slots instead of the whole window. A host that never declares a key pays
    /// for no second query.
    /// </summary>
    private async Task<(List<OutboxMessage> Messages, bool KeyAware, long PendingDepth)> FetchWorkAsync(
        ApplicationDbContext context,
        string sourceName,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var fetched = await FetchCandidatesAsync(context, sourceName, now, cancellationToken).ConfigureAwait(false);
        var pendingDepth = await CountPendingAsync(context, sourceName, fetched.Count, now, cancellationToken)
            .ConfigureAwait(false);

        // The fetch is ordered by OccurredOn over exactly the pending predicate, so its first row IS
        // the oldest pending row: the gauge costs no extra query, only a subtraction.
        OutboxMetrics.SetOldestPendingAge(
            sourceName,
            fetched.Count == 0 ? 0 : Math.Max((now - fetched[0].OccurredOn).TotalSeconds, 0));

        if (!fetched.Exists(m => m.OrderingKey is not null))
            return (fetched, false, pendingDepth);

        var unblocked = await FetchUnblockedCandidatesAsync(context, sourceName, now, cancellationToken).ConfigureAwait(false);
        return (unblocked, true, pendingDepth);
    }

    /// <summary>
    /// Backlog depth for one source, derived from the fetch wherever it can be: a batch that came
    /// back short IS the whole backlog, so the steady state costs nothing extra. Only a saturated
    /// batch (exactly the state an operator alerts on) pays for a COUNT, and that query runs inside
    /// its own <c>OutboxPoll</c> activity so OutboxPollFilterProcessor suppresses it from export
    /// exactly like the poll itself. The predicate mirrors <see cref="FetchCandidatesAsync"/> so
    /// the gauge counts the rows this processor considers workable.
    /// </summary>
    private async Task<long> CountPendingAsync(
        ApplicationDbContext context,
        string sourceName,
        int fetchedCount,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (fetchedCount < _settings.BatchSize)
        {
            return fetchedCount;
        }

        using var pollActivity = OutboxActivitySource.StartActivity(PollActivityName);
        pollActivity?.SetTag("messaging.outbox.data_source", sourceName);

        return await context.Set<OutboxMessage>()
            .Where(m => m.ProcessedOn == null
                && m.DeadLetteredOn == null
                && (m.LockedUntil == null || m.LockedUntil < now))
            .LongCountAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the oldest pending rows for one source. The query runs inside its own activity
    /// (explicit using block) so OutboxPollFilterProcessor in MMCA.Common.Aspire can suppress it
    /// and its SqlClient child span from export — an idle fleet polling around the clock would
    /// otherwise dominate telemetry ingestion. No OccurredOn cutoff in SQL: rows younger than
    /// the processing delay are fetched too, so the caller can smart-wait until the earliest
    /// becomes eligible; ordering by OccurredOn guarantees eligible rows sort before pending
    /// ones. Rows under another replica's unexpired lease are skipped entirely.
    /// </summary>
    private async Task<List<OutboxMessage>> FetchCandidatesAsync(
        ApplicationDbContext context,
        string sourceName,
        DateTime now,
        CancellationToken cancellationToken)
    {
        using var pollActivity = OutboxActivitySource.StartActivity(PollActivityName);
        pollActivity?.SetTag("messaging.outbox.data_source", sourceName);

        return await PendingCandidates(context.Set<OutboxMessage>(), now, _settings.BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The key-aware fetch, run only when the plain fetch returned a keyed row: the same oldest
    /// pending rows, minus every keyed row an earlier unprocessed, non-dead-lettered row of its key
    /// blocks (see <see cref="UnblockedCandidates"/>). Inside its own <c>OutboxPoll</c> activity
    /// for the same telemetry reason as <see cref="FetchCandidatesAsync"/>.
    /// </summary>
    private async Task<List<OutboxMessage>> FetchUnblockedCandidatesAsync(
        ApplicationDbContext context,
        string sourceName,
        DateTime now,
        CancellationToken cancellationToken)
    {
        using var pollActivity = OutboxActivitySource.StartActivity(PollActivityName);
        pollActivity?.SetTag("messaging.outbox.data_source", sourceName);

        return await UnblockedCandidates(context.Set<OutboxMessage>(), now, _settings.BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The plain fetch: the oldest <paramref name="batchSize"/> unprocessed, non-dead-lettered rows
    /// not under an unexpired lease, ordered by <c>OccurredOn</c> then <c>Id</c>. No key awareness,
    /// so a host that never declares an ordering key runs exactly this statement and nothing else.
    /// </summary>
    /// <param name="outbox">The outbox set.</param>
    /// <param name="now">The poll instant leases are compared against.</param>
    /// <param name="batchSize">The fetch window, <c>Outbox:BatchSize</c>.</param>
    /// <returns>The fetch query, not yet executed.</returns>
    internal static IQueryable<OutboxMessage> PendingCandidates(IQueryable<OutboxMessage> outbox, DateTime now, int batchSize) =>
        Ordered(outbox.Where(m => m.ProcessedOn == null
                && m.DeadLetteredOn == null
                && (m.LockedUntil == null || m.LockedUntil < now)), batchSize);

    /// <summary>
    /// The key-aware fetch: <see cref="PendingCandidates"/> with the claim's ordering guard applied
    /// BEFORE the window is cut. A keyed row whose key still has an earlier unprocessed,
    /// non-dead-lettered row (a head under backoff, a head another replica holds, or simply the head
    /// of a burst) can never be claimed this cycle, so it is not allowed to take one of the
    /// <paramref name="batchSize"/> slots: each key contributes at most its head row, and unkeyed
    /// rows and other keys behind a large backlog are reached on this very poll. Ordering itself
    /// still rests on the claim (<see cref="FilterUnblocked"/>), which re-checks the same guard
    /// atomically at update time, so this filter changes which rows are fetched, never which are
    /// delivered out of turn.
    /// </summary>
    /// <param name="outbox">The outbox set.</param>
    /// <param name="now">The poll instant leases are compared against.</param>
    /// <param name="batchSize">The fetch window, <c>Outbox:BatchSize</c>.</param>
    /// <returns>The fetch query, not yet executed.</returns>
    internal static IQueryable<OutboxMessage> UnblockedCandidates(IQueryable<OutboxMessage> outbox, DateTime now, int batchSize) =>
        Ordered(
            WhereNotBlocked(
                outbox.Where(m => m.ProcessedOn == null
                    && m.DeadLetteredOn == null
                    && (m.LockedUntil == null || m.LockedUntil < now)),
                outbox),
            batchSize);

    private static IQueryable<OutboxMessage> Ordered(IQueryable<OutboxMessage> pending, int batchSize) =>
        pending.OrderBy(m => m.OccurredOn).ThenBy(m => m.Id).Take(batchSize);

    /// <summary>
    /// The ordering guard shared by the key-aware fetch and the claim: an unkeyed row always passes,
    /// a keyed row passes only while no EARLIER unprocessed, non-dead-lettered row shares its key (a
    /// correlated <c>NOT EXISTS</c>, seekable on the <c>(OrderingKey, OccurredOn)</c> index).
    /// </summary>
    private static IQueryable<OutboxMessage> WhereNotBlocked(IQueryable<OutboxMessage> rows, IQueryable<OutboxMessage> outbox) =>
        rows.Where(m => m.OrderingKey == null
            || !outbox.Any(p => p.OrderingKey == m.OrderingKey
                && p.ProcessedOn == null
                && p.DeadLetteredOn == null
                && p.OccurredOn < m.OccurredOn));

    /// <summary>
    /// Whether any key of the rows this cycle processed still has a pending, non-dead-lettered row:
    /// the key-aware fetch hides those successors, so this is how a cycle that delivered a key's head
    /// learns its successor is now claimable and asks for an immediate re-poll.
    /// </summary>
    private static Task<bool> HasPendingKeyMatesAsync(
        ApplicationDbContext context,
        List<OutboxMessage> processed,
        CancellationToken cancellationToken)
    {
        string[] keys = [.. processed.Select(m => m.OrderingKey).OfType<string>().Distinct(StringComparer.Ordinal)];
        if (keys.Length == 0)
            return Task.FromResult(false);

        Guid[] processedIds = [.. processed.Select(m => m.Id)];

        return context.Set<OutboxMessage>()
            .AnyAsync(
                m => m.OrderingKey != null
                    && keys.Contains(m.OrderingKey)
                    && !processedIds.Contains(m.Id)
                    && m.ProcessedOn == null
                    && m.DeadLetteredOn == null,
                cancellationToken);
    }
}
