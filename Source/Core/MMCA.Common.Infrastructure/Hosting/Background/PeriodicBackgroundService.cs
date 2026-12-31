using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Concurrency;

namespace MMCA.Common.Infrastructure.Hosting.Background;

/// <summary>
/// Base class for fixed-interval background sweeps: an optional enablement gate, a short
/// startup delay so the host finishes initializing, then a loop of
/// <see cref="ExecuteCycleAsync"/> + interval wait until shutdown. A failing cycle is logged
/// and NEVER kills the loop; the next interval retries. All waits go through the injected
/// <see cref="TimeProvider"/> so tests can drive the loop deterministically with a fake clock.
/// <para>
/// Use this for periodic reconciliation/cleanup work (stuck-state sweeps, cache refreshes,
/// external-system polling). It is deliberately NOT used by the outbox processor, whose
/// signal-driven smart wait does not fit a fixed interval.
/// </para>
/// <para>
/// <b>One sweep per interval across replicas (opt-in).</b> A subclass that returns a
/// <see cref="CycleLock"/> runs a cycle only while it holds that lock on <see cref="CycleLockKey"/>:
/// the lock is taken at the start of a cycle with a time-to-live of one <see cref="Interval"/>, so
/// every other replica that wakes inside that window skips; once it lapses the turn may pass to
/// another replica, and a replica that dies hands it over within one interval. A lock that cannot be reached runs the
/// cycle anyway (fail open): use it only for idempotent work, where a duplicate sweep costs time,
/// never correctness.
/// </para>
/// <para>
/// <b>Held back on demand (opt-in).</b> A subclass that returns the host's hold from
/// <see cref="WorkHold"/> starts no cycle while <see cref="BackgroundWorkKinds.Sweeps"/> is held, and goes
/// on within five seconds of the end of the hold. Return it from every sweep that changes data.
/// </para>
/// </summary>
/// <param name="timeProvider">Clock used for the startup delay and interval waits.</param>
/// <param name="logger">Logger receiving cycle failures and lifecycle messages.</param>
public abstract partial class PeriodicBackgroundService(
    TimeProvider timeProvider,
    ILogger logger) : BackgroundService
{
    /// <summary>Gets the wait between cycles.</summary>
    protected abstract TimeSpan Interval { get; }

    /// <summary>
    /// Gets the delay before the first cycle, so the application finishes initializing
    /// before background work starts. Override to shorten in tests.
    /// </summary>
    protected virtual TimeSpan StartupDelay => TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets a value indicating whether the service should run at all. Evaluated once at
    /// startup; when <see langword="false"/> the service logs and exits (e.g. a feature
    /// toggle is off or a required credential is not configured).
    /// </summary>
    protected virtual bool IsEnabled => true;

    /// <summary>
    /// Gets the lock that makes the sweep run on one replica per interval, or <see langword="null"/>
    /// (the default) to run it on every replica. See the class remarks.
    /// </summary>
    protected virtual IDistributedLock? CycleLock => null;

    /// <summary>
    /// Gets the key the <see cref="CycleLock"/> is taken on. The default names the service type and
    /// the host's entry assembly, so replicas of one service share it while two services that share
    /// a lock store and its key namespace (each sweeping its own database) never take each other's turn.
    /// </summary>
    protected virtual string CycleLockKey =>
        string.Concat("periodic-sweep:", HostName, ":", GetType().FullName);

    /// <summary>
    /// Gets the hold that keeps the sweep from running while <see cref="BackgroundWorkKinds.Sweeps"/> is
    /// held, or <see langword="null"/> (the default) when the sweep is never held. See the class remarks.
    /// </summary>
    protected virtual IBackgroundWorkHold? WorkHold => null;

    /// <summary>Gets a value indicating whether a hold on sweeps reaches this service.</summary>
    internal bool HasWorkHold => WorkHold is not null;

    /// <summary>
    /// Gets a value indicating whether the service runs during a hold on purpose, because it changes no data. The
    /// notice about services a hold does not reach leaves it out.
    /// </summary>
    internal virtual bool RunsDuringHold => false;

    private static string HostName =>
        Assembly.GetEntryAssembly()?.GetName().Name ?? AppDomain.CurrentDomain.FriendlyName;

    /// <summary>
    /// Logs a cycle that threw. The default writes one generic Error naming the service; override it
    /// to keep a service's own message (and its event id, which dashboards and tests key on).
    /// </summary>
    /// <param name="exception">The exception the cycle threw.</param>
    protected virtual void LogCycleFailure(Exception exception) =>
        LogCycleError(logger, GetType().Name, exception);

    /// <summary>Runs one sweep cycle. Exceptions are logged and do not stop the loop.</summary>
    /// <param name="stoppingToken">Canceled when the host shuts down.</param>
    protected abstract Task ExecuteCycleAsync(CancellationToken stoppingToken);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled)
        {
            LogDisabled(logger, GetType().Name);
            return;
        }

        try
        {
            await Task.Delay(StartupDelay, timeProvider, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        var turn = new CycleTurn(this);
        try
        {
            await RunLoopAsync(turn, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            // Hand the turn over at once on shutdown rather than leaving it to the lock's expiry.
            await turn.ReleaseAsync().ConfigureAwait(false);
        }
    }

    private async Task RunLoopAsync(CycleTurn turn, CancellationToken stoppingToken)
    {
        var gate = new BackgroundWorkGate(() => WorkHold, BackgroundWorkKinds.Sweeps, GetType().Name, timeProvider, logger);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await gate.WaitForTurnAsync(mayRunWhileHeld: null, stoppingToken).ConfigureAwait(false);
                if (await turn.TryTakeAsync(stoppingToken).ConfigureAwait(false))
                {
                    await ExecuteCycleAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown mid-cycle.
                break;
            }
#pragma warning disable CA1031 // One failed cycle must not stop the background service for the life of the process
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCycleFailure(ex);
            }

            turn.EndCycle();

            try
            {
                await Task.Delay(Interval, timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>
    /// This replica's hold on the <see cref="CycleLock"/>: released and re-taken at the start of each
    /// cycle with a time-to-live of one <see cref="Interval"/>, so every other replica that wakes
    /// inside that window skips; once it lapses the turn may pass to another replica, and a replica
    /// that dies hands it over within one interval.
    /// <para>
    /// The turn is meant to lapse: its time-to-live ends while the service waits for its next cycle.
    /// Only a cycle that itself ran past the interval was not exclusive for all of it, so only then
    /// does the release let the lock report an expired turn.
    /// </para>
    /// </summary>
    private sealed class CycleTurn(PeriodicBackgroundService service)
    {
        private IAsyncDisposable? _held;
        private long _takenAt;
        private bool _overran;

        /// <summary>Returns whether this replica should run the cycle now.</summary>
        public async Task<bool> TryTakeAsync(CancellationToken stoppingToken)
        {
            if (service.CycleLock is not { } cycleLock)
            {
                return true;
            }

            await ReleaseAsync().ConfigureAwait(false);
            _overran = false;
            try
            {
                _held = await cycleLock
                    .TryAcquireAsync(service.CycleLockKey, service.Interval, TimeSpan.Zero, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // An unreachable lock store must not stop an idempotent sweep: fail open
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCycleLockUnavailable(service.Logger, service.GetType().Name, ex);
                return true;
            }

            if (_held is null)
            {
                LogCycleSkipped(service.Logger, service.GetType().Name);
                return false;
            }

            _takenAt = service.Clock.GetTimestamp();
            return true;
        }

        /// <summary>Notes, when a cycle is over, whether it outlasted the turn it ran under.</summary>
        public void EndCycle() =>
            _overran = _held is not null && service.Clock.GetElapsedTime(_takenAt) > service.Interval;

        /// <summary>Releases the held turn, if any. Never throws: the lock's expiry is the fallback.</summary>
        public async Task ReleaseAsync()
        {
            if (Interlocked.Exchange(ref _held, null) is not { } held)
            {
                return;
            }

            try
            {
                if (held is ILapsingLockHandle lapsing && !_overran)
                {
                    await lapsing.ReleaseAfterExpectedExpiryAsync().ConfigureAwait(false);
                }
                else
                {
                    await held.DisposeAsync().ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // A failed release expires on its own after one interval
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCycleLockUnavailable(service.Logger, service.GetType().Name, ex);
            }
        }
    }

    private ILogger Logger => logger;

    private TimeProvider Clock => timeProvider;

    [LoggerMessage(Level = LogLevel.Debug, Message = "{ServiceName} skipped this cycle: another replica holds this interval's turn")]
    private static partial void LogCycleSkipped(ILogger logger, string serviceName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{ServiceName} could not reach its cycle lock; running the cycle without it")]
    private static partial void LogCycleLockUnavailable(ILogger logger, string serviceName, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "{ServiceName} is disabled; the periodic sweep will not run")]
    private static partial void LogDisabled(ILogger logger, string serviceName);

    [LoggerMessage(Level = LogLevel.Error, Message = "{ServiceName} cycle failed; it will retry on the next interval")]
    private static partial void LogCycleError(ILogger logger, string serviceName, Exception ex);
}
