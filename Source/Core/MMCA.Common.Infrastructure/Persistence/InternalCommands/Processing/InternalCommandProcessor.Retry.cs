using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Polling;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <content>When a failed command runs again.</content>
public sealed partial class InternalCommandProcessor
{
    /// <summary>The longest wait a failure's own <see cref="Error.RetryAfter"/> can impose on a row.</summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromDays(1);

    /// <summary>
    /// Re-leases a failed row for its backoff instead of releasing it. The claim is not cleared
    /// outright because the poll skips leased rows: parking the row under its own lease is what turns
    /// the backoff into an actual wait rather than an immediate re-attempt on the next signal.
    /// </summary>
    private Task<bool> ScheduleRetryAsync(
        ApplicationDbContext context,
        InternalCommandMessage row,
        Guid claimToken,
        int attempts,
        TimeSpan delay,
        string message,
        CancellationToken cancellationToken)
    {
        var retryAt = _timeProvider.GetUtcNow().UtcDateTime.Add(delay);
        var truncated = ColumnWidth.Truncate(message, MaxErrorLength);

        return StampAsync(
            context,
            row.Id,
            claimToken,
            guarded => guarded.ExecuteUpdateAsync(
                s => s.SetProperty(c => c.Attempts, attempts)
                      .SetProperty(c => c.LastError, truncated)
                      .SetProperty(c => c.ClaimedUntil, (DateTime?)retryAt),
                cancellationToken));
    }

    /// <summary>
    /// Exponential backoff for a failed command: <c>base * 2^(attempts - 1)</c>, multiplied by a
    /// random jitter factor in <c>[0.8, 1.2]</c> and then capped at
    /// <c>InternalCommands:MaxRetryBackoffSeconds</c>. The jitter is what keeps a batch that failed
    /// together (one dependency outage fails every row in the same instant) from retrying in lockstep
    /// and re-hammering that dependency on a single shared schedule.
    /// </summary>
    /// <param name="attempts">The attempt number that just failed, counting from one.</param>
    /// <returns>The wait, in seconds, before the row becomes claimable again.</returns>
    internal double ComputeRetryBackoffSeconds(int attempts) =>
        PollingLoop.ComputeRetryBackoffSeconds(attempts, Settings.RetryBackoffBaseSeconds, Settings.MaxRetryBackoffSeconds);

    /// <summary>
    /// How long a failed command waits: its backoff, or the longest <see cref="Error.RetryAfter"/> its
    /// errors carry when that is longer. A handler that says when to come back (a throttled mailer, for
    /// example) would otherwise be asked again inside the closed window until its attempts are spent.
    /// The stated wait is deliberately not held to <c>InternalCommands:MaxRetryBackoffSeconds</c>, which
    /// limits a guess, but it never exceeds <see cref="MaxRetryAfter"/>.
    /// </summary>
    /// <param name="attempts">The attempt number that just failed, counting from one.</param>
    /// <param name="result">The handler's failed result; null when it threw.</param>
    /// <returns>The wait before the row becomes claimable again.</returns>
    private TimeSpan ComputeRetryDelay(int attempts, Result? result)
    {
        var backoff = TimeSpan.FromSeconds(ComputeRetryBackoffSeconds(attempts));
        var requested = result?.Errors.Max(error => error.RetryAfter) ?? TimeSpan.Zero;
        if (requested > MaxRetryAfter)
            requested = MaxRetryAfter;

        return requested > backoff ? requested : backoff;
    }
}
