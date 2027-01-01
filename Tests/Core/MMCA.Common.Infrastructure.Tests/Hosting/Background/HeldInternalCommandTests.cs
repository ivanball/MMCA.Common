using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;
using static MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands.InternalCommandTestHarness;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// The internal-command queue under a hold, in the shared loop and in a dedicated lane: it opens no
/// database, an allowed command runs meanwhile and no other, and the same running processor
/// goes on once the hold ends.
/// </summary>
public sealed class HeldInternalCommandTests : IDisposable
{
    private static readonly string RecordingType = InternalCommandNameResolver.GetStorageName(typeof(RecordingCommand));
    private static readonly string LaneType = InternalCommandLaneTestHarness.ProbeCommandType;

    private readonly FakeTimeProvider _clock = new(Epoch);
    private readonly SqliteConnection _connection;
    private readonly InternalCommandTestContext _context;
    private readonly Mock<IDbContextFactory> _contexts = new();
    private readonly ExecutionLog _executions = new();
    private readonly LaneProbeLog _probes;
    private readonly List<IDisposable> _disposables = [];

    public HeldInternalCommandTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = InternalCommandTestContext.Create(_connection);
        _contexts.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(_context);
        _probes = new LaneProbeLog(_clock);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task SharedLoop_WhileHeld_NoRowIsTouched_AndAfterwardsItRunsWithoutARestart()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.InternalCommands);
        var seeded = SeedRow(new RecordingCommand("held"));
        var processor = CreateSharedLoop(hold);

        await HeldLoop.StartAndAskAsync(processor, _clock, hold);

        _contexts.Invocations.Should().BeEmpty("a held queue reads and writes nothing");
        await AssertUntouchedAsync(seeded);
        _executions.Executions.Should().BeEmpty();

        hold.Held = BackgroundWorkKinds.All & ~BackgroundWorkKinds.InternalCommands;
        await HeldLoop.UntilAskedAsync(_clock, hold, 2);
        await processor.StopAsync(Ct);

        _executions.Executions.Should().ContainSingle("the running processor goes on when its kind is released").Which.Value.Should().Be("held");
        (await ReadAsync(seeded.Id)).ProcessedOn.Should().NotBeNull();
    }

    [Fact]
    public async Task SharedLoop_WhileHeld_RunsTheAllowedCommand_AndTouchesNoOther()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.InternalCommands).Allow(RecordingType);
        var allowed = SeedRow(new RecordingCommand("allowed"));
        var other = SeedRow(new LaneProbeCommand("receiver", "other"));
        var processor = CreateSharedLoop(hold);

        await HeldLoop.StartAndAskAsync(processor, _clock, hold);

        _probes.Invocations.Should().BeEmpty("only an allowed command runs while the kind is held");
        _executions.Executions.Should().ContainSingle().Which.Value.Should().Be("allowed");

        hold.Held = BackgroundWorkKinds.None;
        await HeldLoop.UntilAskedAsync(_clock, hold, 2);
        await processor.StopAsync(Ct);

        _probes.ValuesFor("receiver").Should().Equal("other");
        (await ReadAsync(allowed.Id)).ProcessedOn.Should().NotBeNull();
        var ran = await ReadAsync(other.Id);
        ran.ProcessedOn.Should().NotBeNull();
        ran.Attempts.Should().Be(1, "the hold used none of its attempts");
    }

    [Fact]
    public async Task RestrictedCycle_ReadsAndWritesOnlyTheAllowedRows()
    {
        var allowed = SeedRow(new RecordingCommand("allowed"));
        var other = SeedRow(new LaneProbeCommand("receiver", "other"));
        var processor = CreateSharedLoop(hold: null);

        await processor.ProcessDueCommandsAsync(Ct, [RecordingType]);

        (await ReadAsync(allowed.Id)).ProcessedOn.Should().NotBeNull();
        await AssertUntouchedAsync(other);
    }

    [Fact]
    public async Task SigningOfRowsFromBeforeOriginSigning_WaitsForTheEndOfTheHold()
    {
        var settings = new OriginSigningSettings
        {
            Mode = OriginSigningMode.Enforce,
            CurrentKeyId = "k1",
            Keys = { ["k1"] = Convert.ToBase64String(new byte[32]) },
            EnforceAfterUtc = Epoch.AddDays(1),
        };
        var seeded = Seed(_context, new RecordingCommand("later"), EpochUtc.AddDays(2));
        _context.ChangeTracker.Clear();
        await _context.Set<InternalCommandMessage>().ExecuteUpdateAsync(row => row.SetProperty(c => c.UserRoles, "Admin"), Ct);
        var later = await ReadAsync(seeded.Id);
        var processor = CreateSharedLoop(hold: null, services =>
        {
            services.AddSingleton(Options.Create(settings));
            services.AddSingleton(new OriginSigner(Options.Create(settings), _clock));
        });

        await processor.ProcessDueCommandsAsync(Ct, [LaneType]);
        await AssertUntouchedAsync(later);

        await processor.ProcessDueCommandsAsync(Ct);
        (await ReadAsync(later.Id)).UserPermissions.Should().NotBe(later.UserPermissions, "the first full cycle signs it");
    }

    [Fact]
    public async Task SharedLoop_WithOnlyTheLanesCommandAllowed_StaysHeld()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.InternalCommands).Allow(LaneType);
        SeedRow(new RecordingCommand("held"));
        var processor = CreateSharedLoop(hold, services => services.AddSingleton(new InternalCommandLaneOwnership("probe", LaneType)));

        await HeldLoop.StartAndAskAsync(processor, _clock, hold);
        await processor.StopAsync(Ct);

        _contexts.Invocations.Should().BeEmpty("the lane drains that command, so the shared loop has nothing allowed to do");
    }

    [Fact]
    public async Task Lane_WhileHeld_NoRowIsTouched_AndAfterwardsItRunsWithoutARestart()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.InternalCommands).Allow(RecordingType);
        var seeded = SeedRow(new LaneProbeCommand("receiver", "held"));
        var lane = CreateLane(hold);

        await HeldLoop.StartAndAskAsync(lane, _clock, hold);

        _contexts.Invocations.Should().BeEmpty("the allowed command is not the lane's");
        await AssertUntouchedAsync(seeded);
        _probes.Invocations.Should().BeEmpty();

        hold.Held = BackgroundWorkKinds.None;
        await HeldLoop.UntilAskedAsync(_clock, hold, 2);
        await lane.StopAsync(Ct);

        _probes.ValuesFor("receiver").Should().Equal("held");
    }

    [Fact]
    public async Task Lane_WhoseCommandIsAllowed_RunsWhileHeld()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.All).Allow(LaneType);
        SeedRow(new LaneProbeCommand("receiver", "allowed"));
        var lane = CreateLane(hold);

        await HeldLoop.StartAndAskAsync(lane, _clock, hold);
        await lane.StopAsync(Ct);

        _probes.ValuesFor("receiver").Should().Equal("allowed");
    }

    [Fact]
    public async Task AHoldThatCannotBeRead_AllowsNoCommand()
    {
        var hold = new HoldSwitch { Failure = new InvalidOperationException("the mark could not be read") }.Allow(RecordingType);
        SeedRow(new RecordingCommand("held"));
        var processor = CreateSharedLoop(hold);

        await HeldLoop.StartAndAskAsync(processor, _clock, hold);
        await processor.StopAsync(Ct);

        _contexts.Invocations.Should().BeEmpty();
        _executions.Executions.Should().BeEmpty();
    }

    private InternalCommandMessage SeedRow(IInternalCommand command)
    {
        var row = Seed(_context, command, EpochUtc);
        _context.ChangeTracker.Clear();
        return row;
    }

    private Task<InternalCommandMessage> ReadAsync(Guid id) =>
        _context.Set<InternalCommandMessage>().AsNoTracking().SingleAsync(c => c.Id == id, Ct);

    private async Task AssertUntouchedAsync(InternalCommandMessage seeded) =>
        (await ReadAsync(seeded.Id)).Should().BeEquivalentTo(seeded, "a held row keeps its claim, attempts and due moment");

    /// <summary>A signal that never fires: the loop waits its smart wait on the fake clock.</summary>
    private IInternalCommandSignal ClockSignal()
    {
        var signal = new Mock<IInternalCommandSignal>();
        signal.Setup(s => s.WaitAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns<TimeSpan, CancellationToken>((wait, token) => Task.Delay(wait, _clock, token));
        return signal.Object;
    }

    private static void AddHold(IServiceCollection services, IBackgroundWorkHold? hold)
    {
        if (hold is not null)
        {
            services.AddSingleton(hold);
        }
    }

    private static FrameworkTableTargets Targets() =>
        new(new EmptyEntityDataSourceRegistry(), new DefaultDataSourceResolver());

    private InternalCommandProcessor CreateSharedLoop(IBackgroundWorkHold? hold, Action<IServiceCollection>? configure = null)
    {
        var (unused, scopeServices) = CreateProcessor(_context, InternalCommandTestHarness.Settings(), _clock, services =>
        {
            AddRecordingCommandPipeline(services, _executions);
            services.AddSingleton(_probes);
            services.AddScoped(_ => _contexts.Object);
            AddHold(services, hold);
            services.AddScoped<ICommandHandler<LaneProbeCommand, Result>, LaneProbeHandler>();
            configure?.Invoke(services);
        });
        var processor = new InternalCommandProcessor(
            scopeServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<InternalCommandProcessor>.Instance,
            Options.Create(InternalCommandTestHarness.Settings()),
            ClockSignal(),
            Targets(),
            _clock);
        _disposables.AddRange([processor, unused, scopeServices]);
        return processor;
    }

    private InternalCommandLaneProcessor CreateLane(IBackgroundWorkHold hold)
    {
        var parts = InternalCommandLaneTestHarness.CreateLaneProcessor(_context, InternalCommandTestHarness.Settings(), _clock, _probes, configure: services =>
        {
            services.AddScoped(_ => _contexts.Object);
            AddHold(services, hold);
        });
        var lane = new InternalCommandLaneProcessor(
            parts.Rows,
            parts.ScopeServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<InternalCommandLaneProcessor>.Instance,
            ClockSignal(),
            Targets(),
            _clock,
            InternalCommandLaneTestHarness.ProbeLane());
        _disposables.AddRange([lane, parts]);
        return lane;
    }
}
