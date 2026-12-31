using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Concurrency;
using MMCA.Common.Infrastructure.Hosting.Background;

namespace MMCA.Common.Infrastructure.Tests.Scheduling;

/// <summary>
/// Coverage for <see cref="PeriodicBackgroundService"/>: the enablement gate, the startup
/// delay, interval-driven cycles, and the failing-cycle-never-kills-the-loop contract, all
/// driven deterministically through the <see cref="FakeTimeProvider"/> clock using the same
/// advance-until idiom as <c>OutboxCleanupServiceTests</c> (Advance only completes a Delay
/// whose timer already exists, so a single Advance can race the loop's registration).
/// </summary>
public sealed class PeriodicBackgroundServiceTests
{
    private static readonly TimeSpan SweepStartup = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task ExecuteAsync_RunsCyclesOnTheIntervalClock_AndOnlyWhenTimeAdvances()
    {
        var time = new FakeTimeProvider();
        using var sut = new CountingSweep(time);

        await sut.StartAsync(CancellationToken.None);

        (await AdvanceUntilCyclesAsync(time, sut, expected: 1)).Should().BeGreaterThanOrEqualTo(1,
            because: "advancing past the startup delay must run the first cycle");

        // With the clock frozen, no further cycles may sneak in: the loop is clock-driven.
        var frozen = sut.Cycles;
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, CancellationToken.None);
        sut.Cycles.Should().Be(frozen, because: "cycles only run when the interval elapses");

        (await AdvanceUntilCyclesAsync(time, sut, expected: frozen + 1)).Should().BeGreaterThanOrEqualTo(frozen + 1,
            because: "each elapsed interval produces a further cycle");

        await sut.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_CycleFailure_DoesNotStopTheLoop()
    {
        var time = new FakeTimeProvider();
        using var sut = new CountingSweep(time) { FailOnCycle = 1 };

        await sut.StartAsync(CancellationToken.None);

        (await AdvanceUntilCyclesAsync(time, sut, expected: 2)).Should().BeGreaterThanOrEqualTo(2,
            because: "the throwing first cycle is logged and the loop keeps sweeping");

        await sut.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_WhenDisabled_NeverRunsACycle()
    {
        var time = new FakeTimeProvider();
        using var sut = new CountingSweep(time) { Enabled = false };

        await sut.StartAsync(CancellationToken.None);
        sut.ExecuteTask.Should().NotBeNull();
        await sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        time.Advance(SweepStartup + SweepInterval + SweepInterval);
        sut.Cycles.Should().Be(0, because: "the enablement gate exits before the loop starts");

        await sut.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StopAsync_DuringStartupDelay_ExitsCleanly()
    {
        var time = new FakeTimeProvider();
        using var sut = new CountingSweep(time);

        await sut.StartAsync(CancellationToken.None);
        await sut.StopAsync(CancellationToken.None);

        sut.Cycles.Should().Be(0);
    }

    // ── MOD-205: the opt-in cycle lock runs a sweep on one replica per interval ──
    [Fact]
    public async Task ExecuteAsync_WhenAnotherReplicaHoldsTheTurn_SkipsTheCycle()
    {
        var time = new FakeTimeProvider();
        var cycleLock = new ScriptedLock { Grant = false };
        using var sut = new CountingSweep(time) { Lock = cycleLock };

        await sut.StartAsync(CancellationToken.None);
        await AdvanceUntilAsync(time, () => cycleLock.Attempts >= 3);
        await sut.StopAsync(CancellationToken.None);

        sut.Cycles.Should().Be(0, because: "a replica that cannot take the turn leaves the sweep to the holder");
        cycleLock.LastTtl.Should().Be(SweepInterval, because: "the turn lasts one interval, so a dead holder hands it over");
        cycleLock.LastWait.Should().Be(TimeSpan.Zero, because: "a replica never queues behind the holder");
    }

    [Fact]
    public async Task ExecuteAsync_HoldingTheTurn_KeepsItUntilItsNextCycleAndReleasesItOnStop()
    {
        var time = new FakeTimeProvider();
        var cycleLock = new ScriptedLock();
        using var sut = new CountingSweep(time) { Lock = cycleLock };

        await sut.StartAsync(CancellationToken.None);
        (await AdvanceUntilCyclesAsync(time, sut, expected: 2)).Should().BeGreaterThanOrEqualTo(2);
        cycleLock.Releases.Should().Be(
            cycleLock.Attempts - 1,
            because: "the turn is held between cycles and released only to be re-taken at the next one");

        await sut.StopAsync(CancellationToken.None);

        cycleLock.Releases.Should().Be(cycleLock.Attempts, because: "stopping hands the turn over at once");
    }

    // Store run 7 D19: the turn's time-to-live is the interval, so every release found it expired and warned.
    [Fact]
    public async Task ExecuteAsync_ATurnThatLapsesBetweenCycles_IsReleasedAsExpected()
    {
        var time = new FakeTimeProvider();
        var cycleLock = new ScriptedLock();
        using var sut = new CountingSweep(time) { Lock = cycleLock };

        await sut.StartAsync(CancellationToken.None);
        await AdvanceUntilCyclesAsync(time, sut, expected: 3);
        await sut.StopAsync(CancellationToken.None);

        cycleLock.Releases.Should().BeGreaterThanOrEqualTo(3);
        cycleLock.UnexpectedReleases.Should().Be(0, because: "no cycle outlasted its turn");
    }

    [Fact]
    public async Task ExecuteAsync_ACycleThatOutlastsItsTurn_IsStillReported()
    {
        var time = new FakeTimeProvider();
        var cycleLock = new ScriptedLock();
        using var sut = new CountingSweep(time) { Lock = cycleLock, CycleTakes = SweepInterval + TimeSpan.FromSeconds(1) };

        await sut.StartAsync(CancellationToken.None);
        await AdvanceUntilCyclesAsync(time, sut, expected: 2);
        await sut.StopAsync(CancellationToken.None);

        cycleLock.UnexpectedReleases.Should().BeGreaterThanOrEqualTo(1, because: "that cycle was not exclusive for all of it");
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheLockStoreIsUnreachable_RunsTheCycleAnyway()
    {
        var time = new FakeTimeProvider();
        var cycleLock = new ScriptedLock { Throw = true };
        using var sut = new CountingSweep(time) { Lock = cycleLock };

        await sut.StartAsync(CancellationToken.None);
        (await AdvanceUntilCyclesAsync(time, sut, expected: 1)).Should().BeGreaterThanOrEqualTo(
            1, because: "the sweeps are idempotent, so an unreachable lock fails open");
        await sut.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_TakesTheTurnOnAKeyNamingTheServiceTypeAndTheHost()
    {
        var time = new FakeTimeProvider();
        var cycleLock = new ScriptedLock();
        using var sut = new CountingSweep(time) { Lock = cycleLock };

        await sut.StartAsync(CancellationToken.None);
        await AdvanceUntilCyclesAsync(time, sut, expected: 1);
        await sut.StopAsync(CancellationToken.None);

        var host = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? AppDomain.CurrentDomain.FriendlyName;
        cycleLock.LastKey.Should().Be($"periodic-sweep:{host}:{typeof(CountingSweep).FullName}",
            because: "two services sharing one lock namespace must never take each other's turn");
    }

    [Fact]
    public async Task ExecuteAsync_WithNoCycleLock_RunsOnEveryReplica()
    {
        var time = new FakeTimeProvider();
        using var sut = new CountingSweep(time);

        await sut.StartAsync(CancellationToken.None);
        (await AdvanceUntilCyclesAsync(time, sut, expected: 1)).Should().BeGreaterThanOrEqualTo(1);
        await sut.StopAsync(CancellationToken.None);
    }

    private static async Task AdvanceUntilAsync(FakeTimeProvider time, Func<bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!done() && DateTime.UtcNow < deadline)
        {
            time.Advance(SweepInterval);
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, CancellationToken.None);
        }

        done().Should().BeTrue();
    }

    /// <summary>A lock whose answer the test sets, recording every acquisition and release.</summary>
    private sealed class ScriptedLock : IDistributedLock
    {
        private int _attempts;
        private int _releases;
        private int _unexpectedReleases;

        public bool Grant { get; init; } = true;

        public bool Throw { get; init; }

        public int Attempts => Volatile.Read(ref _attempts);

        public int Releases => Volatile.Read(ref _releases);

        /// <summary>The releases that let the lock report an expired turn.</summary>
        public int UnexpectedReleases => Volatile.Read(ref _unexpectedReleases);

        public string? LastKey { get; private set; }

        public TimeSpan LastTtl { get; private set; }

        public TimeSpan LastWait { get; private set; }

        private void RecordRelease(bool expected)
        {
            Interlocked.Increment(ref _releases);
            if (!expected)
            {
                Interlocked.Increment(ref _unexpectedReleases);
            }
        }

        public Task<IAsyncDisposable?> TryAcquireAsync(string key, TimeSpan ttl, TimeSpan wait, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            (LastKey, LastTtl, LastWait) = (key, ttl, wait);
            if (Throw)
            {
                return Task.FromException<IAsyncDisposable?>(new InvalidOperationException("lock store unreachable"));
            }

            return Task.FromResult<IAsyncDisposable?>(Grant ? new Handle(this) : null);
        }

        private sealed class Handle(ScriptedLock owner) : ILapsingLockHandle
        {
            public ValueTask DisposeAsync()
            {
                owner.RecordRelease(expected: false);
                return ValueTask.CompletedTask;
            }

            public ValueTask ReleaseAfterExpectedExpiryAsync()
            {
                owner.RecordRelease(expected: true);
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>
    /// Advances the fake clock one interval at a time, yielding a few real milliseconds after
    /// each step so the loop's continuations run, until the cycle count reaches
    /// <paramref name="expected"/> or a bounded deadline passes (mirrors
    /// <c>OutboxCleanupServiceTests.AdvanceUntilSweepAsync</c>).
    /// </summary>
    private static async Task<int> AdvanceUntilCyclesAsync(FakeTimeProvider time, CountingSweep sut, int expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (sut.Cycles < expected && DateTime.UtcNow < deadline)
        {
            time.Advance(SweepInterval);
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, CancellationToken.None);
        }

        return sut.Cycles;
    }

    /// <summary>Test double counting cycles, optionally failing one of them.</summary>
    private sealed class CountingSweep(FakeTimeProvider clock)
        : PeriodicBackgroundService(clock, NullLogger<CountingSweep>.Instance)
    {
        private int _cycles;

        public bool Enabled { get; init; } = true;

        public IDistributedLock? Lock { get; init; }

        /// <summary>1-based index of a cycle that should throw; 0 = never.</summary>
        public int FailOnCycle { get; init; }

        /// <summary>How far the clock moves while a cycle runs.</summary>
        public TimeSpan CycleTakes { get; init; }

        public int Cycles => Volatile.Read(ref _cycles);

        protected override TimeSpan Interval => SweepInterval;

        protected override TimeSpan StartupDelay => SweepStartup;

        protected override bool IsEnabled => Enabled;

        protected override IDistributedLock? CycleLock => Lock;

        protected override Task ExecuteCycleAsync(CancellationToken stoppingToken)
        {
            var cycle = Interlocked.Increment(ref _cycles);
            clock.Advance(CycleTakes);
            return cycle == FailOnCycle
                ? Task.FromException(new InvalidOperationException("simulated cycle failure"))
                : Task.CompletedTask;
        }
    }
}
