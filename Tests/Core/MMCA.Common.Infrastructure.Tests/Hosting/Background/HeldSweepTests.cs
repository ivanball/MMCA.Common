using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Tests.Scheduling;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// A periodic sweep under a hold: no cycle runs and no turn is taken from another replica, and the same
/// running service sweeps once the hold ends. A service without a <c>WorkHold</c> is not held.
/// </summary>
public sealed class HeldSweepTests
{
    private readonly FakeTimeProvider _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WhileHeld_NoCycleRunsAndNoLockIsTaken_AndAfterwardsItSweepsWithoutARestart()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Sweeps);
        var cycleLock = new Mock<IDistributedLock>();
        cycleLock.Setup(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IAsyncDisposable>());
        using var sweep = new Sweep(_clock, NullLogger.Instance, hold, cycleLock.Object);

        await HeldLoop.StartAndAskAsync(sweep, _clock, hold);

        sweep.Cycles.Should().Be(0, "a held sweep changes nothing");
        cycleLock.Invocations.Should().BeEmpty("a held replica must not keep the turn from another one");

        hold.Held = BackgroundWorkKinds.All & ~BackgroundWorkKinds.Sweeps;
        await HeldLoop.UntilAskedAsync(_clock, hold, 2);
        await sweep.StopAsync(Ct);

        sweep.Cycles.Should().BePositive();
        cycleLock.Invocations.Should().NotBeEmpty();
    }

    [Fact]
    public async Task AServiceWithoutAWorkHold_IsNotHeld()
    {
        using var sweep = new Sweep(_clock, NullLogger.Instance, workHold: null, cycleLock: null);

        await sweep.StartAsync(Ct);
        await FakeClockLoop.AdvanceUntilAsync(_clock, TimeSpan.FromSeconds(5), sweep.FirstCycle);
        await sweep.StopAsync(Ct);

        sweep.Cycles.Should().BePositive();
        sweep.HasWorkHold.Should().BeFalse();
    }

    private sealed class Sweep(TimeProvider clock, ILogger logger, IBackgroundWorkHold? workHold, IDistributedLock? cycleLock)
        : PeriodicBackgroundService(clock, logger)
    {
        private readonly TaskCompletionSource _firstCycle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cycles;

        public int Cycles => Volatile.Read(ref _cycles);

        public Task FirstCycle => _firstCycle.Task;

        protected override TimeSpan Interval => TimeSpan.FromSeconds(10);

        protected override IDistributedLock? CycleLock => cycleLock;

        protected override IBackgroundWorkHold? WorkHold => workHold;

        protected override Task ExecuteCycleAsync(CancellationToken stoppingToken)
        {
            Interlocked.Increment(ref _cycles);
            _firstCycle.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
