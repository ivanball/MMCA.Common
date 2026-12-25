using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.ProcessManagers;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Application.Tests.ProcessManagers;

/// <summary>
/// Tests for <see cref="ProcessTimeoutScheduler"/> (design item 36, rules 3 to 5): arming a timeout is
/// one internal command scheduled through the runAt overload at now plus the delay, the internal
/// command scheduler's result is returned unchanged, and a delay that is not in the future fails
/// validation and schedules nothing.
/// </summary>
public sealed class ProcessTimeoutSchedulerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 9, 30, 0, TimeSpan.Zero);

    private readonly Mock<IInternalCommandScheduler> _internalCommandScheduler = new();
    private readonly FakeTimeProvider _timeProvider = new(Now);

    [Fact]
    public async Task UsesRunAtOverloadAtNowPlusAfter()
    {
        var command = new ExpireWidgetTimeout(7);
        var scheduled = Result.Success(Guid.NewGuid());
        using var cts = new CancellationTokenSource();
        _internalCommandScheduler
            .Setup(s => s.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(scheduled);

        var result = await CreateScheduler().ArmAsync(command, TimeSpan.FromMinutes(15), cts.Token);

        result.Should().BeSameAs(scheduled, "the internal command scheduler's result is returned unchanged");
        _internalCommandScheduler.Verify(
            s => s.ScheduleAsync(
                It.Is<IInternalCommand>(c => ReferenceEquals(c, command)),
                (DateTimeOffset?)Now.AddMinutes(15),
                cts.Token),
            Times.Once);
        _internalCommandScheduler.Verify(
            s => s.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the runAt overload fixes the due instant from the injected clock; the delay overload would read the scheduler's own clock");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-TimeSpan.TicksPerSecond)]
    public async Task ZeroAfter_FailsAndSchedulesNothing(long afterTicks)
    {
        var result = await CreateScheduler().ArmAsync(
            new ExpireWidgetTimeout(7),
            TimeSpan.FromTicks(afterTicks),
            TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("ProcessManagers.TimeoutNotInFuture");
        error.Type.Should().Be(ErrorType.Validation);
        _internalCommandScheduler.Verify(
            s => s.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _internalCommandScheduler.Verify(
            s => s.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SchedulerFailure_IsReturned()
    {
        var failure = Result.Failure<Guid>(Error.Validation("InternalCommands.Unavailable", "The queue is unavailable."));
        _internalCommandScheduler
            .Setup(s => s.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failure);

        var result = await CreateScheduler().ArmAsync(
            new ExpireWidgetTimeout(7),
            TimeSpan.FromMinutes(15),
            TestContext.Current.CancellationToken);

        result.Should().BeSameAs(failure, "a scheduling failure is the caller's to handle, not the primitive's to rewrite");
    }

    // -- Owner given: the row belongs with the process aggregate's data source --
    [Fact]
    public async Task ArmFor_SchedulesForTheOwnerAtNowPlusAfter()
    {
        var command = new ExpireWidgetTimeout(7);
        var scheduled = Result.Success(Guid.NewGuid());
        using var cts = new CancellationTokenSource();
        _internalCommandScheduler
            .Setup(s => s.ScheduleForAsync<Widget>(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(scheduled);
        IProcessTimeoutScheduler sut = CreateScheduler();

        var result = await sut.ArmForAsync<Widget, int>(command, TimeSpan.FromMinutes(15), cts.Token);

        _internalCommandScheduler.Verify(
            s => s.ScheduleForAsync<Widget>(
                It.Is<IInternalCommand>(c => ReferenceEquals(c, command)),
                (DateTimeOffset?)Now.AddMinutes(15),
                cts.Token),
            Times.Once,
            "the owner names the database the timeout commits in, and the due instant comes from the injected clock");
        _internalCommandScheduler.Verify(
            s => s.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the owner-less overload writes to the configured source");
        result.Should().BeSameAs(scheduled, "the internal command scheduler's result is returned unchanged");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-TimeSpan.TicksPerSecond)]
    public async Task ArmFor_ZeroAfter_FailsAndSchedulesNothing(long afterTicks)
    {
        IProcessTimeoutScheduler sut = CreateScheduler();

        var result = await sut.ArmForAsync<Widget, int>(
            new ExpireWidgetTimeout(7),
            TimeSpan.FromTicks(afterTicks),
            TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be("ProcessManagers.TimeoutNotInFuture");
        _internalCommandScheduler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ArmFor_OnASchedulerWithOnlyArm_ReachesArm()
    {
        var recording = new OwnerlessTimeoutScheduler();
        IProcessTimeoutScheduler sut = recording;
        var command = new ExpireWidgetTimeout(7);

        var result = await sut.ArmForAsync<Widget, int>(command, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        result.Value.Should().Be(OwnerlessTimeoutScheduler.Id);
        recording.Armed.Should().ContainSingle().Which.Should().Be((command, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void ExplicitProcessId_IsNotPartOfTheStoredPayload()
    {
        // The internal command scheduler serializes the command by its runtime type (rule 3), and an
        // explicit interface implementation is not a public property, so the row carries only the
        // command's own public properties.
        var json = JsonSerializer.Serialize(new ExpireWidgetTimeout(7));

        json.Should().Be("{\"WidgetId\":7}");
    }

    private ProcessTimeoutScheduler CreateScheduler() => new(_internalCommandScheduler.Object, _timeProvider);

    /// <summary>The process aggregate the timeouts belong with.</summary>
    public sealed class Widget;

    /// <summary>A hand-written double implementing only the owner-less member, as a consumer's does.</summary>
    private sealed class OwnerlessTimeoutScheduler : IProcessTimeoutScheduler
    {
        public static readonly Guid Id = Guid.NewGuid();

        public List<(object Timeout, TimeSpan After)> Armed { get; } = [];

        public Task<Result<Guid>> ArmAsync<TProcessId>(
            IProcessTimeoutCommand<TProcessId> timeout,
            TimeSpan after,
            CancellationToken cancellationToken = default)
            where TProcessId : notnull
        {
            Armed.Add((timeout, after));
            return Task.FromResult(Result.Success(Id));
        }

        public Task<Result<Guid>> ArmForAsync<TOwner, TProcessId>(
            IProcessTimeoutCommand<TProcessId> timeout,
            TimeSpan after,
            CancellationToken cancellationToken)
            where TOwner : class
            where TProcessId : notnull =>
            ArmAsync(timeout, after, cancellationToken);
    }

    /// <summary>A consumer-owned timeout command: stable name, ProcessId as an explicit implementation.</summary>
    [InternalCommandName("Tests.ExpireWidget")]
    private sealed record ExpireWidgetTimeout(int WidgetId) : IProcessTimeoutCommand<int>
    {
        int IProcessTimeoutCommand<int>.ProcessId => WidgetId;
    }
}
