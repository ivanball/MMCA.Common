using System.Diagnostics;
using MMCA.Common.Infrastructure.Diagnostics;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.Polling;
using MMCA.Common.Shared.Resilience;
using Polly.CircuitBreaker;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

public sealed partial class OutboxProcessor
{
    /// <summary>
    /// Writes a failed delivery's retry state onto the row, in memory (the caller persists it), and
    /// reports it. Returns the batch's circuit-open log latch.
    /// </summary>
    /// <param name="message">The row that failed.</param>
    /// <param name="ex">Why it failed.</param>
    /// <param name="activity">The row's span, if any.</param>
    /// <param name="sourceName">The data source, for the circuit-open log line.</param>
    /// <param name="circuitOpenLogged">Whether this batch has already logged an open circuit.</param>
    private bool ApplyDeliveryFailure(
        OutboxMessage message,
        Exception ex,
        Activity? activity,
        string sourceName,
        bool circuitOpenLogged)
    {
        // An open circuit is a rejection, not a delivery attempt: the publish never left the process,
        // so it does not consume a retry and it cannot dead-letter the row. A long outage would
        // otherwise walk every undelivered row through its whole retry budget without one real
        // attempt. Real publish failures, and the failure of the single half-open probe (which
        // reaches the broker), keep counting.
        var circuitOpen = ex is BrokenCircuitException;
        if (!circuitOpen)
        {
            message.RetryCount++;
        }

        var error = ExceptionChain.Describe(ex);
        message.LastError = ColumnWidth.Truncate(error, MaxErrorLength);

        // Re-lease the row for an explicit backoff instead of leaving this cycle's claim on it. The
        // claim is not cleared outright: the fetch skips leased rows, so a failure that kept the
        // original lease would be retried only after the full LeaseSeconds (300s by default) no matter
        // what the polling interval or a signal said, making the retry cadence an accident of the lease.
        // Capping at the lease keeps a permanently failing message from becoming unclaimable for
        // longer than a dead replica's rows would. A rejected row waits out the break (with jitter, so
        // a whole batch does not return in the same instant) rather than a backoff keyed on a count it
        // did not spend, and it cannot hot-spin: it is leased, so the next cycle's fetch skips it.
        message.LockedUntil = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(
            circuitOpen
                ? PollingLoop.ComputeCircuitOpenBackoffSeconds(BrokerResilienceDefaults.BreakDuration, _settings.LeaseSeconds)
                : ComputeRetryBackoffSeconds(message.RetryCount));

        activity?.SetStatus(ActivityStatusCode.Error, error);

        if (circuitOpen)
        {
            // Its own counter and its own log line, because "the broker refused 50 messages" and "we
            // did not try, the broker is known-dead" are different operational facts.
            BrokerMetrics.CircuitOpenCounter.Add(
                1,
                new KeyValuePair<string, object?>("event_type", message.EventType));

            if (!circuitOpenLogged)
            {
                LogBrokerCircuitOpen(logger, sourceName);
            }

            return true;
        }

        if (message.RetryCount >= _settings.MaxRetries)
        {
            // The moment of exhaustion is the operator's last loud signal. The row is dead-lettered
            // explicitly: from here it leaves the poll (DeadLetteredOn filter) whatever MaxRetries is
            // later changed to, and is eventually purged by OutboxCleanupService once the dead-letter
            // retention window has run from this stamp.
            DeadLetter(message, RetriesExhaustedReason);
            OutboxMetrics.DeadLetterCounter.Add(
                1,
                new KeyValuePair<string, object?>("event_type", message.EventType),
                new KeyValuePair<string, object?>("reason", RetriesExhaustedReason));
            LogRetriesExhausted(logger, message.Id, message.EventType, message.RetryCount, ex);
        }
        else
        {
            LogMessageRetry(logger, message.Id, message.RetryCount, ex);
        }

        return circuitOpenLogged;
    }

    /// <summary>
    /// Handles a row whose stored <c>EventType</c> resolved to nothing. The FIRST such attempt is
    /// treated as transient and retried through the normal backoff path: the assembly declaring the
    /// type may simply not be loaded yet (a module assembly resolved lazily, a host still coming up),
    /// and a name that resolves one cycle later was never a dead letter. Only the second attempt is
    /// terminal, which is also the point at which an operator has had a Warning naming the row.
    /// The terminal attempt dead-letters the row the way exhausted retries do (<c>ProcessedOn</c>
    /// stays null, <see cref="OutboxMessage.DeadLetteredOn"/> and
    /// <see cref="OutboxMessage.DeadLetterReason"/> are stamped), so it leaves the poll but is
    /// listed and replayable by the outbox administration and kept for the dead-letter retention
    /// window, instead of being purged as delivered.
    /// </summary>
    /// <param name="message">The row that could not be deserialized.</param>
    /// <returns>
    /// <see langword="true"/> when the row reached a terminal state this cycle (progress),
    /// <see langword="false"/> when it was merely scheduled for one more attempt.
    /// </returns>
    private bool HandleUnresolvableType(OutboxMessage message)
    {
        message.LastError = $"Cannot resolve type: {message.EventType}";

        // MaxRetries of 1 means the host asked for no retries at all, so the first attempt is
        // already the terminal one.
        if (message.RetryCount == 0 && _settings.MaxRetries > 1)
        {
            message.RetryCount++;
            message.LockedUntil = _timeProvider.GetUtcNow().UtcDateTime
                .AddSeconds(ComputeRetryBackoffSeconds(message.RetryCount));
            LogTypeUnresolvableRetry(logger, message.Id, message.EventType);
            return false;
        }

        // The terminal attempt counts like any other, so RetryCount stays the number of attempts
        // actually made; the dead-letter state is what takes the row out of the poll.
        message.RetryCount++;
        DeadLetter(message, TypeUnresolvableReason);
        OutboxMetrics.DeadLetterCounter.Add(
            1,
            new KeyValuePair<string, object?>("event_type", message.EventType),
            new KeyValuePair<string, object?>("reason", TypeUnresolvableReason));
        LogDeadLetter(logger, message.Id, message.EventType);
        return true;
    }

    /// <summary>
    /// Dead-letters <paramref name="message"/> in memory (the caller persists it through
    /// <see cref="RecordFailureAsync"/>): stamps <see cref="OutboxMessage.DeadLetteredOn"/> from
    /// the processor's clock and records <paramref name="reason"/>. The lease is cleared, because a
    /// dead letter is excluded from the poll by its own state and has nothing left to wait out; the
    /// retention window runs from the dead-letter stamp.
    /// </summary>
    /// <param name="message">The row being abandoned.</param>
    /// <param name="reason">The dead-letter reason (<see cref="RetriesExhaustedReason"/> or <see cref="TypeUnresolvableReason"/>).</param>
    private void DeadLetter(OutboxMessage message, string reason)
    {
        message.DeadLetteredOn = _timeProvider.GetUtcNow().UtcDateTime;
        message.DeadLetterReason = reason;
        message.LockedUntil = null;
    }

    /// <summary>
    /// Exponential backoff with jitter for a failed message (see
    /// <see cref="PollingLoop.ComputeRetryBackoffSeconds"/>), capped at the lease so a failing row
    /// never holds its claim longer than a dead replica's rows would.
    /// </summary>
    internal double ComputeRetryBackoffSeconds(int retryCount) =>
        PollingLoop.ComputeRetryBackoffSeconds(retryCount, _settings.RetryBackoffBaseSeconds, _settings.LeaseSeconds);
}
