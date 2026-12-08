using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

public sealed partial class OutboxProcessor
{
    /// <summary>
    /// Claims the eligible prefix of the fetched batch with a lease before dispatching: a
    /// concurrent replica's claim update wins or loses per row atomically, so two replicas can
    /// never dispatch the same message (scale-out safety by construction rather than by the
    /// minReplicas:1 deployment convention). A replica that dies mid-batch releases its rows
    /// implicitly when the lease expires. Returns the claimed tracked messages (empty when
    /// another replica claimed the whole prefix between fetch and claim).
    /// <para>
    /// Ordered delivery is enforced HERE rather than after the fetch, so it survives batching and
    /// scale-out: the claim predicate refuses a row carrying an <c>OrderingKey</c> while any earlier
    /// unprocessed, non-dead-lettered row shares that key (the <c>NOT EXISTS</c> below), and
    /// <see cref="SelectOrderedCandidates"/> keeps at most one row per key in this cycle's own
    /// candidate set. A predecessor still counts while it is retrying, which is the head-of-line
    /// blocking documented on <see cref="IHasOrderingKey"/>; once it is dead-lettered it stops
    /// blocking, so a poison event cannot freeze its key forever.
    /// </para>
    /// </summary>
    /// <remarks>
    /// The predecessor test is on <c>OccurredOn</c> alone. Two rows sharing a key AND an exact
    /// timestamp are ordered by <c>Id</c> within a cycle (the fetch orders by both), but neither
    /// blocks the other in SQL, because <see cref="Guid"/> has no order that both .NET and every
    /// provider agree on. A tie at tick resolution is not an ordering the outbox claims to observe.
    /// </remarks>
    private static async Task<(List<OutboxMessage> Claimed, bool DeferredKeyMates)> ClaimEligibleAsync(
        ApplicationDbContext context,
        List<OutboxMessage> messages,
        int eligibleCount,
        DateTime now,
        DateTime leaseUntil,
        Guid lockToken,
        CancellationToken cancellationToken)
    {
        var candidates = SelectOrderedCandidates(messages, eligibleCount);

        // Key-mates dropped by SelectOrderedCandidates wait only for this cycle's head row, so the
        // caller asks for an immediate re-poll when it delivers anything.
        var deferredKeyMates = candidates.Count < eligibleCount;
        if (candidates.Count == 0)
            return ([], deferredKeyMates);

        var eligibleIds = candidates.Select(m => m.Id).ToArray();
        var outbox = context.Set<OutboxMessage>();

        // A batch with no keyed row runs the plain claim (FilterClaimable): hosts that never declare
        // an ordering key pay nothing for the feature, not even a subquery the optimizer has to
        // prove away.
        var claim = candidates.Exists(m => m.OrderingKey is not null)
            ? FilterUnblocked(outbox, eligibleIds, now)
            : FilterClaimable(outbox, eligibleIds, now);

        var claimedCount = await claim
            .ExecuteUpdateAsync(
                s => s.SetProperty(m => m.LockedUntil, leaseUntil).SetProperty(m => m.LockToken, lockToken),
                cancellationToken)
            .ConfigureAwait(false);

        if (claimedCount == 0)
            return ([], deferredKeyMates);

        if (claimedCount == eligibleIds.Length)
            return (candidates, deferredKeyMates);

        // Partial claim: process only the rows carrying this replica's token.
        var claimedIds = await outbox.AsNoTracking()
            .Where(m => eligibleIds.Contains(m.Id) && m.LockToken == lockToken)
            .Select(m => m.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var claimedSet = claimedIds.ToHashSet();
        return ([.. candidates.Where(m => claimedSet.Contains(m.Id))], deferredKeyMates);
    }

    /// <summary>
    /// Narrows the eligible prefix to the rows this cycle may attempt: every unkeyed row, plus the
    /// FIRST row of each ordering key. The batch is already sorted by <c>OccurredOn</c> then
    /// <c>Id</c>, so "first" is the earliest, and dropping its key-mates here is what keeps a single
    /// cycle from dispatching two events of one key in parallel. Their turn comes on a later cycle,
    /// once this row is processed and stops satisfying the claim's predecessor test.
    /// </summary>
    private static List<OutboxMessage> SelectOrderedCandidates(List<OutboxMessage> messages, int eligibleCount)
    {
        List<OutboxMessage> candidates = [];
        var keysTaken = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < eligibleCount; i++)
        {
            var message = messages[i];

            if (message.OrderingKey is { } key && !keysTaken.Add(key))
                continue;

            candidates.Add(message);
        }

        return candidates;
    }

    /// <summary>
    /// The claim predicate every batch shares: these ids, still unprocessed, not dead-lettered, not
    /// under another replica's unexpired lease.
    /// </summary>
    private static IQueryable<OutboxMessage> FilterClaimable(
        IQueryable<OutboxMessage> outbox,
        Guid[] eligibleIds,
        DateTime now) =>
        outbox.Where(m => eligibleIds.Contains(m.Id)
            && m.ProcessedOn == null
            && m.DeadLetteredOn == null
            && (m.LockedUntil == null || m.LockedUntil < now));

    /// <summary>
    /// The claim predicate plus the ordering guard: a keyed row is refused while any EARLIER
    /// unprocessed, non-dead-lettered row shares its key. Expressed as a correlated <c>NOT EXISTS</c>
    /// inside the claim itself, so the guard is evaluated by the database at the instant of the
    /// update: a second replica racing the same key loses on the row rather than on a check it made
    /// before the race started.
    /// </summary>
    private static IQueryable<OutboxMessage> FilterUnblocked(
        IQueryable<OutboxMessage> outbox,
        Guid[] eligibleIds,
        DateTime now) =>
        WhereNotBlocked(FilterClaimable(outbox, eligibleIds, now), outbox);

    /// <summary>
    /// Checks this replica's lease before the row at <paramref name="index"/> is dispatched. While
    /// at least half of <c>Outbox:LeaseSeconds</c> remains (by the injected clock) nothing is
    /// written. Once less remains, the buffered stamps are flushed and every row not yet dispatched
    /// is renewed (<see cref="RenewRemainingLeasesAsync"/>). Returns whether the row is still this
    /// replica's, so a row a renewal found under another token is never dispatched.
    /// </summary>
    private async Task<bool> RenewLeaseIfDueAsync(
        ApplicationDbContext context,
        ClaimedBatch batch,
        int index,
        CancellationToken cancellationToken)
    {
        var remaining = batch.LeaseUntil - _timeProvider.GetUtcNow().UtcDateTime;
        if (remaining < TimeSpan.FromSeconds(_settings.LeaseSeconds / 2.0))
        {
            await FlushDeliveredAsync(context, batch, cancellationToken).ConfigureAwait(false);
            await RenewRemainingLeasesAsync(context, batch, index, cancellationToken).ConfigureAwait(false);
        }

        return !batch.LostIds.Contains(batch.Messages[index].Id);
    }

    /// <summary>
    /// Renews this replica's lease on every row of the batch from <paramref name="fromIndex"/> on that
    /// is not already known lost, in one statement guarded on the batch's lock token (per chunk of
    /// <see cref="MaxIdsPerStatement"/> ids), and records the renewed expiry on the batch. When fewer
    /// rows are renewed than asked for, one query finds the rows still carrying the token, and the
    /// rest join <see cref="ClaimedBatch.LostIds"/> so they are skipped rather than dispatched a
    /// second time.
    /// </summary>
    private async Task RenewRemainingLeasesAsync(
        ApplicationDbContext context,
        ClaimedBatch batch,
        int fromIndex,
        CancellationToken cancellationToken)
    {
        var leaseUntil = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(_settings.LeaseSeconds);
        var lockToken = batch.LockToken;
        var lostIds = batch.LostIds;
        var outbox = context.Set<OutboxMessage>();

        Guid[] remainingIds = [.. batch.Messages
            .Skip(fromIndex)
            .Select(m => m.Id)
            .Where(id => !lostIds.Contains(id))];

        foreach (var ids in remainingIds.Chunk(MaxIdsPerStatement))
        {
            var renewed = await outbox
                .Where(m => ids.Contains(m.Id) && m.LockToken == lockToken)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.LockedUntil, leaseUntil), cancellationToken)
                .ConfigureAwait(false);

            if (renewed == ids.Length)
            {
                continue;
            }

            var keptIds = await outbox.AsNoTracking()
                .Where(m => ids.Contains(m.Id) && m.LockToken == lockToken)
                .Select(m => m.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var keptSet = keptIds.ToHashSet();
            lostIds.UnionWith(ids.Where(id => !keptSet.Contains(id)));
        }

        batch.LeaseUntil = leaseUntil;
    }
}
