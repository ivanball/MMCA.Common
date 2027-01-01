using System.Collections.Immutable;
using MMCA.Common.Infrastructure.Persistence.Polling;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <summary>
/// <see cref="SemaphoreSlim"/>-based implementation of <see cref="IInternalCommandSignal"/>, the wake-up
/// <see cref="InternalCommandProcessor"/> waits on between cycles. The semaphore, capped at one permit so a burst
/// of signals costs one extra cycle rather than one per signal, is the shared <see cref="WakeUpSignal"/>.
/// <para>
/// Each dedicated lane (<see cref="InternalCommandLaneProcessor"/>) waits on a wake of its own, created
/// when the lane is constructed, so one <see cref="Signal"/> wakes the shared loop and every lane without
/// any of them stealing another's permit, and a signal sent before a lane's first wait is kept for it.
/// Without a lane there is no such wake.
/// </para>
/// </summary>
public sealed class InternalCommandSignal : IInternalCommandSignal, IDisposable
{
    private readonly WakeUpSignal _signal = new();
    private readonly Lock _laneWakesLock = new();

    /// <summary>The lanes' wakes by lane name; replaced, never changed, so <see cref="Signal"/> reads it without the lock.</summary>
    private ImmutableDictionary<string, WakeUpSignal> _laneWakes = ImmutableDictionary.Create<string, WakeUpSignal>(StringComparer.Ordinal);

    /// <summary>Gets a value indicating whether any lane has created its wake (test hook).</summary>
    internal bool HasLaneWake => !Volatile.Read(ref _laneWakes).IsEmpty;

    /// <inheritdoc />
    public void Signal()
    {
        _signal.Signal();
        foreach (var wake in Volatile.Read(ref _laneWakes).Values)
        {
            wake.Signal();
        }
    }

    /// <inheritdoc />
    public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _signal.WaitAsync(timeout, cancellationToken);

    /// <summary>
    /// Creates the lane's own wake if it does not exist yet. A lane calls this when it is constructed, so
    /// a <see cref="Signal"/> sent between its start and its first wait is not lost.
    /// </summary>
    /// <param name="laneName">The lane's name.</param>
    internal void EnsureLaneWake(string laneName) => _ = GetOrCreateLaneWake(laneName);

    /// <summary>
    /// Waits on the lane's own wake for a signal or the timeout, whichever comes first; the wake is
    /// created if the lane has not created it yet.
    /// </summary>
    /// <param name="laneName">The lane's name.</param>
    /// <param name="timeout">The longest time to wait.</param>
    /// <param name="cancellationToken">Cancels the wait; the cancellation propagates.</param>
    /// <returns>A task that completes on a wake-up or the timeout.</returns>
    internal Task WaitForLaneAsync(string laneName, TimeSpan timeout, CancellationToken cancellationToken) =>
        GetOrCreateLaneWake(laneName).WaitAsync(timeout, cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        _signal.Dispose();
        foreach (var wake in Volatile.Read(ref _laneWakes).Values)
        {
            wake.Dispose();
        }
    }

    private WakeUpSignal GetOrCreateLaneWake(string laneName)
    {
        lock (_laneWakesLock)
        {
            if (_laneWakes.TryGetValue(laneName, out var existing))
            {
                return existing;
            }

            var created = new WakeUpSignal();
            Volatile.Write(ref _laneWakes, _laneWakes.Add(laneName, created));
            return created;
        }
    }
}
