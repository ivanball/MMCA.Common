using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Tests.Messaging;

/// <summary>
/// The default implementations of the owner-routed members (gaps wave 2026-12-21, items 1 and 17,
/// ruling 1): a hand-written double that implements only the owner-less methods keeps compiling, and
/// an owner-routed call on it reaches the owner-less method with the same arguments. Green pins.
/// </summary>
public sealed class OwnerRoutedDefaultMemberTests
{
    [Fact]
    public async Task PublishForAsync_OneEvent_OnABusWithOnlyTheOwnerlessMethods_ReachesPublishAsync()
    {
        var recording = new OwnerlessEventBus();
        IEventBus bus = recording;
        var published = new OwnerRoutedEvent();
        using var cts = new CancellationTokenSource();

        await bus.PublishForAsync<RoutedOwner>(published, cts.Token);

        recording.Single.Should().Equal(published);
        recording.Tokens.Should().Equal(cts.Token);
    }

    [Fact]
    public async Task PublishForAsync_SeveralEvents_OnABusWithOnlyTheOwnerlessMethods_ReachesPublishAsync()
    {
        var recording = new OwnerlessEventBus();
        IEventBus bus = recording;
        IIntegrationEvent[] published = [new OwnerRoutedEvent(), new OwnerRoutedEvent()];

        await bus.PublishForAsync<RoutedOwner>(published, TestContext.Current.CancellationToken);

        recording.Batches.Should().ContainSingle().Which.Should().Equal(published);
    }

    [Fact]
    public async Task ScheduleForAsync_AtAnInstant_OnASchedulerWithOnlyTheOwnerlessMethods_ReachesScheduleAsync()
    {
        var recording = new OwnerlessScheduler();
        IInternalCommandScheduler scheduler = recording;
        var command = new DefaultMemberCommand("work");
        var runAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var scheduled = await scheduler.ScheduleForAsync<RoutedOwner>(command, runAt, TestContext.Current.CancellationToken);

        scheduled.Value.Should().Be(OwnerlessScheduler.Id);
        recording.AtInstant.Should().Equal((command, (DateTimeOffset?)runAt));
    }

    [Fact]
    public async Task ScheduleForAsync_AfterADelay_OnASchedulerWithOnlyTheOwnerlessMethods_ReachesScheduleAsync()
    {
        var recording = new OwnerlessScheduler();
        IInternalCommandScheduler scheduler = recording;
        var command = new DefaultMemberCommand("later");

        var scheduled = await scheduler.ScheduleForAsync<RoutedOwner>(command, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        scheduled.Value.Should().Be(OwnerlessScheduler.Id);
        recording.AfterDelay.Should().Equal((command, TimeSpan.FromMinutes(5)));
    }

    /// <summary>A command for the scheduler double.</summary>
    /// <param name="Value">Free-form payload.</param>
    private sealed record DefaultMemberCommand(string Value) : IInternalCommand;

    /// <summary>A hand-written bus implementing only the owner-less members, as a consumer's double does.</summary>
    private sealed class OwnerlessEventBus : IEventBus
    {
        public List<IIntegrationEvent> Single { get; } = [];

        public List<IIntegrationEvent[]> Batches { get; } = [];

        public List<CancellationToken> Tokens { get; } = [];

        public Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            Single.Add(integrationEvent);
            Tokens.Add(cancellationToken);
            return Task.CompletedTask;
        }

        public Task PublishAsync(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken = default)
        {
            Batches.Add([.. integrationEvents]);
            Tokens.Add(cancellationToken);
            return Task.CompletedTask;
        }
    }

    /// <summary>A hand-written scheduler implementing only the owner-less members.</summary>
    private sealed class OwnerlessScheduler : IInternalCommandScheduler
    {
        public static readonly Guid Id = Guid.NewGuid();

        public List<(IInternalCommand Command, DateTimeOffset? RunAt)> AtInstant { get; } = [];

        public List<(IInternalCommand Command, TimeSpan Delay)> AfterDelay { get; } = [];

        public Task<Result<Guid>> ScheduleAsync(IInternalCommand command, DateTimeOffset? runAt = null, CancellationToken cancellationToken = default)
        {
            AtInstant.Add((command, runAt));
            return Task.FromResult(Result.Success(Id));
        }

        public Task<Result<Guid>> ScheduleAsync(IInternalCommand command, TimeSpan delay, CancellationToken cancellationToken = default)
        {
            AfterDelay.Add((command, delay));
            return Task.FromResult(Result.Success(Id));
        }
    }
}
