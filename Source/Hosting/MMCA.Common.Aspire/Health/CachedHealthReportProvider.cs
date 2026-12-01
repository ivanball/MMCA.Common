using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace MMCA.Common.Aspire.Health;

/// <summary>
/// Runs a health-check set at most once per cache window, with single flight: concurrent callers
/// that arrive on a cold or expired entry wait for the one probe round in progress instead of each
/// starting their own.
/// </summary>
/// <remarks>
/// <para>
/// SEC-Common-71, SEC-ADC-17. Registered as a singleton, one entry per endpoint (the full report and
/// the readiness subset run different predicates and must not share a result).
/// </para>
/// <para>
/// A cached report is served even while it is being refreshed, so a slow dependency cannot turn a
/// probe flood into a queue of waiting requests. The very first call after startup has nothing to
/// serve and does wait, which is correct: an answer before the first probe would be a guess.
/// </para>
/// <para>
/// The shared round belongs to the provider, not to the caller that started it. It runs on a token
/// cancelled only when the provider is disposed (host shutdown) and is bounded by each check's own
/// timeout; a caller's token only stops that caller waiting. A caller that disconnects mid-round, or
/// a platform probe that gives up before a slow but healthy dependency answers, therefore cannot
/// cancel the round for everyone else or keep the cache from filling.
/// </para>
/// </remarks>
/// <param name="healthCheckService">The health-check service that executes the probes.</param>
/// <param name="options">The cache window.</param>
/// <param name="timeProvider">Clock, injected so the window is testable without waiting.</param>
public sealed class CachedHealthReportProvider(
    HealthCheckService healthCheckService,
    IOptions<HealthReportCacheOptions> options,
    TimeProvider timeProvider) : IDisposable
{
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    private sealed class Entry
    {
        public HealthReport? Report { get; set; }

        public DateTimeOffset ExpiresAt { get; set; }

        public Task<HealthReport>? Round { get; set; }
    }

    /// <summary>
    /// The report for <paramref name="endpointKey"/>: the cached one while it is fresh, otherwise a
    /// newly computed one. Only one round per key runs at a time.
    /// </summary>
    /// <param name="endpointKey">Identifies the check set, so two endpoints never share a result.</param>
    /// <param name="predicate">Which registered checks take part, exactly as <c>HealthCheckOptions</c> would select them.</param>
    /// <param name="cancellationToken">
    /// Stops this caller waiting. It never cancels a cached round, which other callers share; with
    /// caching disabled it cancels this caller's own probe run.
    /// </param>
    /// <returns>The health report to render.</returns>
    public async Task<HealthReport> GetReportAsync(
        string endpointKey,
        Func<HealthCheckRegistration, bool>? predicate,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointKey);

        var window = TimeSpan.FromSeconds(options.Value.CacheSeconds);
        if (window <= TimeSpan.Zero)
        {
            return await healthCheckService.CheckHealthAsync(predicate, cancellationToken).ConfigureAwait(false);
        }

        Task<HealthReport> round;
        lock (_gate)
        {
            var entry = GetEntry(endpointKey);
            if (entry.Report is not null && timeProvider.GetUtcNow() < entry.ExpiresAt)
            {
                return entry.Report;
            }

            if (entry.Round is { IsCompleted: false } running)
            {
                // Single flight. While a round is in progress, serve the stale report rather than
                // queueing, so a slow dependency never converts a probe flood into a request
                // backlog. Nothing cached yet: there is no answer to serve, so wait for the round.
                if (entry.Report is { } stale)
                {
                    return stale;
                }

                round = running;
            }
            else
            {
                round = StartRound(entry, predicate, window);
            }
        }

        return await round.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Called under _gate. Task.Run keeps the checks themselves off the lock; the publish inside the
    // round takes the lock again, so it cannot interleave with the assignment below.
    private Task<HealthReport> StartRound(Entry entry, Func<HealthCheckRegistration, bool>? predicate, TimeSpan window)
    {
        var shutdown = _shutdown.Token;
        var round = Task.Run(() => RunRoundAsync(entry, predicate, window, shutdown), CancellationToken.None);
        entry.Round = round;
        return round;
    }

    private async Task<HealthReport> RunRoundAsync(
        Entry entry,
        Func<HealthCheckRegistration, bool>? predicate,
        TimeSpan window,
        CancellationToken shutdown)
    {
        var report = await healthCheckService.CheckHealthAsync(predicate, shutdown).ConfigureAwait(false);

        lock (_gate)
        {
            entry.Report = report;
            entry.ExpiresAt = timeProvider.GetUtcNow().Add(window);
        }

        return report;
    }

    private Entry GetEntry(string endpointKey)
    {
        if (!_entries.TryGetValue(endpointKey, out var entry))
        {
            entry = new Entry();
            _entries[endpointKey] = entry;
        }

        return entry;
    }

    /// <summary>Cancels any round still in progress (host shutdown) and releases the provider's resources.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _entries.Clear();
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
