using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth.Permissions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Persistence.Auth;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// The notice that keeps a hold from being forgotten: a Warning at start and every hour, the sweeps the
/// hold does not reach, and one line at the end.
/// </summary>
public sealed class BackgroundWorkHoldNoticeServiceTests : IAsyncDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly RecordingLogger<BackgroundWorkHoldNoticeService> _logger = new();
    private readonly ServiceProvider _services;

    public BackgroundWorkHoldNoticeServiceTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostedService>(new UnheldSweep(_clock));
        services.AddSingleton<IHostedService>(new HeldSweep(_clock));
        _services = services.BuildServiceProvider();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task AtStart_WarnsNamingTheHeldKinds()
    {
        using var notice = await StartAsync(new HoldSwitch(BackgroundWorkKinds.Outbox | BackgroundWorkKinds.Receivers));
        await notice.StopAsync(Ct);

        var entry = _logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Message.Should().Contain("Outbox, Receivers");
    }

    [Fact]
    public async Task WhileHeld_RepeatsTheWarningEveryHour_NotEveryRound()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Outbox);
        using var notice = await StartAsync(hold);

        await AdvanceAsync(hold, BackgroundWorkHoldNoticeService.RemindAfter - TimeSpan.FromSeconds(5));
        _logger.Entries.Should().ContainSingle("the hour has not passed yet");
        await AdvanceAsync(hold, TimeSpan.FromSeconds(5));
        _logger.Entries.Should().HaveCount(2);
        await AdvanceAsync(hold, BackgroundWorkHoldNoticeService.RemindAfter);
        await notice.StopAsync(Ct);

        _logger.Entries.Should().HaveCount(3).And.OnlyContain(e => e.Level == LogLevel.Warning && e.EventName == "LogHeld");
    }

    [Fact]
    public async Task WhenTheHoldEnds_WritesOneLine()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Outbox);
        using var notice = await StartAsync(hold);

        hold.Held = BackgroundWorkKinds.None;
        await AdvanceAsync(hold, TimeSpan.FromSeconds(5));
        await AdvanceAsync(hold, BackgroundWorkHoldNoticeService.AskAgainWhileNothingIsHeld);
        await notice.StopAsync(Ct);

        _logger.Entries.Select(e => (e.Level, e.EventName)).Should().Equal(
            (LogLevel.Warning, "LogHeld"),
            (LogLevel.Information, "LogHoldEnded"));
    }

    [Fact]
    public async Task WhenAKindIsReleasedBeforeTheOthers_NamesWhatIsStillHeld()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Outbox | BackgroundWorkKinds.Receivers);
        using var notice = await StartAsync(hold);

        hold.Held = BackgroundWorkKinds.Receivers;
        await AdvanceAsync(hold, TimeSpan.FromSeconds(5));
        await notice.StopAsync(Ct);

        _logger.Entries.Should().HaveCount(2);
        _logger.Entries[1].Message.Should().Contain("Receivers").And.NotContain("Outbox");
    }

    [Fact]
    public async Task WhileSweepsAreHeld_NamesEachPeriodicServiceWithoutAHold()
    {
        using var notice = await StartAsync(new HoldSwitch(BackgroundWorkKinds.Sweeps));
        await notice.StopAsync(Ct);

        var listed = _logger.Entries.Should().ContainSingle(e => e.EventName == "LogSweepsWithoutHold").Subject;
        listed.Level.Should().Be(LogLevel.Warning);
        listed.Message.Should().Contain(nameof(UnheldSweep)).And.NotContain(nameof(HeldSweep));
    }

    [Fact]
    public async Task WhileSweepsAreHeld_DoesNotNameAServiceThatChangesNoData()
    {
        using var refresh = new PermissionGrantRefreshService(
            Mock.Of<IPermissionGrantCache>(), Options.Create(new PermissionGrantSettings()), NullLogger<PermissionGrantRefreshService>.Instance, _clock);
        await using var services = new ServiceCollection().AddSingleton<IHostedService>(refresh).BuildServiceProvider();

        using var notice = await StartAsync(new HoldSwitch(BackgroundWorkKinds.Sweeps), services);
        await notice.StopAsync(Ct);

        _logger.Entries.Should().ContainSingle(e => e.EventName == "LogHeld");
        _logger.Entries.Should().NotContain(e => e.EventName == "LogSweepsWithoutHold", "the refresh runs on purpose, and nobody has to act on it");
    }

    [Fact]
    public async Task AHoldThatCannotBeRead_IsReportedOnceWithItsException()
    {
        var hold = new HoldSwitch { Failure = new InvalidOperationException("the mark could not be read") };
        using var notice = await StartAsync(hold);
        await AdvanceAsync(hold, TimeSpan.FromSeconds(5));
        await AdvanceAsync(hold, TimeSpan.FromSeconds(5));
        await notice.StopAsync(Ct);

        _logger.Entries.Should().ContainSingle(e => e.EventName == "LogHoldUnreadable")
            .Which.Exception.Should().BeSameAs(hold.Failure);
    }

    [Fact]
    public async Task WhileNothingIsHeld_WritesNothing()
    {
        var hold = new HoldSwitch();
        using var notice = await StartAsync(hold);
        await AdvanceAsync(hold, BackgroundWorkHoldNoticeService.AskAgainWhileNothingIsHeld);
        await notice.StopAsync(Ct);

        _logger.Entries.Should().BeEmpty();
    }

    private async Task<BackgroundWorkHoldNoticeService> StartAsync(HoldSwitch hold, IServiceProvider? services = null)
    {
        var asked = hold.WhenReadAsync(1);
        var notice = new BackgroundWorkHoldNoticeService(hold, services ?? _services, _logger, _clock);
        await notice.StartAsync(Ct);
        await SettleAsync(asked);
        return notice;
    }

    /// <summary>Moves the clock once and waits for the round it wakes.</summary>
    private Task AdvanceAsync(HoldSwitch hold, TimeSpan by)
    {
        var asked = hold.WhenReadAsync(1);
        _clock.Advance(by);
        return SettleAsync(asked);
    }

    /// <summary>Waits until the round that asked has written its lines and waits on the clock again.</summary>
    private static async Task SettleAsync(Task asked)
    {
        await asked.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
    }

    private sealed class UnheldSweep(TimeProvider clock) : PeriodicBackgroundService(clock, NullLogger.Instance)
    {
        protected override TimeSpan Interval => TimeSpan.FromHours(1);

        protected override Task ExecuteCycleAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    private sealed class HeldSweep(TimeProvider clock) : PeriodicBackgroundService(clock, NullLogger.Instance)
    {
        protected override TimeSpan Interval => TimeSpan.FromHours(1);

        protected override IBackgroundWorkHold? WorkHold { get; } = new HoldSwitch();

        protected override Task ExecuteCycleAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }
}
