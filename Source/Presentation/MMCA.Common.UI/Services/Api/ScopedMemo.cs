using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.UI.Services.Api;

/// <summary>
/// A per-scope, single-flight memo for one lookup read: the primitive a Scoped UI lookup service
/// (an id-to-name dictionary every grid needs) composes so a user walking several pages pays one
/// round trip per time-to-live instead of one per page.
/// </summary>
/// <remarks>
/// <para>
/// The cached unit is the TASK, not the result, so concurrent callers within one scope share a
/// single in-flight fetch instead of starting one each. Only a successful <see cref="Result{T}"/>
/// is kept for the time-to-live: a faulted task, a canceled one and a failed result all expire at
/// once, so a transient outage heals on the next read rather than being remembered.
/// </para>
/// <para>
/// The fetch is started WITHOUT a caller token and each caller awaits it under its own, so a page
/// disposing mid-load abandons only its own await, never the fetch the other pages share.
/// <see cref="Invalidate"/> drops the entry (call it from the scope's own write services); a fetch
/// already in flight then completes unobserved and does not stamp the entry that replaced it.
/// </para>
/// <para>
/// No lock guards the state. Hold one instance per Scoped service: Blazor's renderer dispatches
/// every component callback for one scope (a server circuit, or the WASM app) on a single logical
/// thread, so the read-modify-write never interleaves with itself. A Singleton holder would share
/// one user's lookup with every other user and needs its own synchronization.
/// </para>
/// </remarks>
/// <typeparam name="T">The memoized value.</typeparam>
public sealed class ScopedMemo<T>
{
    private readonly Func<Task<Result<T>>> _fetch;
    private readonly TimeSpan _timeToLive;
    private readonly TimeProvider _timeProvider;

    /// <summary>The shared fetch: in flight, or completed and possibly still fresh.</summary>
    private Task<Result<T>>? _cached;

    /// <summary>
    /// When <see cref="_cached"/> stops being reusable. Left at <see cref="DateTimeOffset.MinValue"/>
    /// until a fetch actually succeeds, which is what makes a non-answer expire immediately.
    /// </summary>
    private DateTimeOffset _cachedUntil = DateTimeOffset.MinValue;

    /// <summary>
    /// Bumped by <see cref="Invalidate"/>. A fetch started before the bump must not stamp
    /// <see cref="_cachedUntil"/> for whichever fetch replaced it.
    /// </summary>
    private int _generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScopedMemo{T}"/> class.
    /// </summary>
    /// <param name="fetch">
    /// Reads the value. Called with no caller token, since the fetch is shared; return a failure
    /// rather than throwing for a server answer.
    /// </param>
    /// <param name="timeToLive">How long a successful read is reused, measured from when it completed.</param>
    /// <param name="timeProvider">The clock the time-to-live is measured against.</param>
    public ScopedMemo(Func<Task<Result<T>>> fetch, TimeSpan timeToLive, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeToLive, TimeSpan.Zero);

        _fetch = fetch;
        _timeToLive = timeToLive;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Returns the memoized value: the in-flight fetch when one is running, the last successful
    /// result while it is within the time-to-live, otherwise a new fetch.
    /// </summary>
    /// <param name="cancellationToken">Cancels this caller's await only, never the shared fetch.</param>
    /// <returns>The value, or the failure the fetch returned.</returns>
    public Task<Result<T>> GetAsync(CancellationToken cancellationToken = default)
    {
        var entry = _cached;

        if (entry is null || entry.IsCompleted && _timeProvider.GetUtcNow() >= _cachedUntil)
        {
            _cachedUntil = DateTimeOffset.MinValue;
            entry = FetchAsync();
            _cached = entry;
        }

        return cancellationToken.CanBeCanceled ? entry.WaitAsync(cancellationToken) : entry;
    }

    /// <summary>
    /// Drops the memoized value so the next <see cref="GetAsync"/> reads again. A fetch in flight
    /// completes unobserved.
    /// </summary>
    public void Invalidate()
    {
        _generation++;
        _cached = null;
        _cachedUntil = DateTimeOffset.MinValue;
    }

    private async Task<Result<T>> FetchAsync()
    {
        var generation = _generation;
        var result = await _fetch();

        // Stamped only on success, and only after the payload is in hand, so the time-to-live
        // measures the age of the data rather than the age of the attempt.
        if (result.IsSuccess && generation == _generation)
        {
            _cachedUntil = _timeProvider.GetUtcNow().Add(_timeToLive);
        }

        return result;
    }
}
