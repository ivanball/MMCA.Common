using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Tests.TestDoubles;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// The one wait every background loop passes: it asks again every five seconds, holds when the answer
/// cannot be read, and writes one line per change rather than one per question.
/// </summary>
public sealed class BackgroundWorkGateTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly RecordingLogger<BackgroundWorkGateTests> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private BackgroundWorkGate Gate(HoldSwitch? hold, BackgroundWorkKinds kind = BackgroundWorkKinds.Outbox) =>
        new(() => hold, kind, "Worker", _clock, _logger);

    [Fact]
    public async Task WithoutAHold_TheWorkerNeverWaits()
    {
        var turn = await Gate(hold: null).WaitForTurnAsync(mayRunWhileHeld: null, Ct);

        turn.OnlyCommands.Should().BeNull();
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task WhileTheKindIsHeld_TheWorkerWaits_AndAsksAgainEveryFiveSeconds()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Outbox);

        var waiting = Gate(hold).WaitForTurnAsync(mayRunWhileHeld: null, Ct);

        waiting.IsCompleted.Should().BeFalse("the kind is held");
        hold.Reads.Should().Be(1);
        _clock.Advance(BackgroundWorkGate.AskAgainAfter - TimeSpan.FromMilliseconds(1));
        hold.Reads.Should().Be(1, "it asks every five seconds, not more often");
        hold.Held = BackgroundWorkKinds.None;
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);
        hold.Reads.Should().Be(2);
    }

    [Fact]
    public async Task AnotherKindBeingHeld_DoesNotHoldTheWorker()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.All & ~BackgroundWorkKinds.Outbox);

        await Gate(hold).WaitForTurnAsync(mayRunWhileHeld: null, Ct).WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);

        hold.Reads.Should().Be(1);
    }

    [Fact]
    public async Task AHoldThatThrows_Holds_AndGoesOnOnceItAnswers()
    {
        var hold = new HoldSwitch { Failure = new InvalidOperationException("the mark could not be read") };

        var waiting = Gate(hold).WaitForTurnAsync(mayRunWhileHeld: null, Ct);

        waiting.IsCompleted.Should().BeFalse("an answer that cannot be read must not release the work");
        hold.Failure = null;
        _clock.Advance(BackgroundWorkGate.AskAgainAfter);
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);
    }

    [Fact]
    public async Task EachChange_IsLoggedOnce_NotEachQuestion()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Outbox);
        var waiting = Gate(hold).WaitForTurnAsync(mayRunWhileHeld: null, Ct);
        await HeldLoop.UntilAskedAsync(_clock, hold, 3);
        var failure = new InvalidOperationException("the mark could not be read");
        hold.Failure = failure;
        await HeldLoop.UntilAskedAsync(_clock, hold, 3);
        hold.Failure = null;
        hold.Held = BackgroundWorkKinds.None;
        await HeldLoop.UntilAskedAsync(_clock, hold, 1);
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);

        _logger.Entries.Select(e => (e.Level, e.EventName)).Should().Equal(
            (LogLevel.Information, "LogHeld"),
            (LogLevel.Error, "LogUnreadable"),
            (LogLevel.Information, "LogGoesOn"));
        _logger.Entries[1].Exception.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task TheHostStopping_EndsTheWait()
    {
        using var stopping = new CancellationTokenSource();
        var waiting = Gate(new HoldSwitch(BackgroundWorkKinds.All)).WaitUntilLiftedAsync(stopping.Token);

        await stopping.CancelAsync();

        (await waiting).Should().BeFalse("the worker must not start while the host stops");
    }
}
