using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.ProcessManagers;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands;

/// <summary>
/// Owner-routed scheduling on <see cref="InternalCommandScheduler"/> (gaps wave 2026-12-21, item
/// 17): a command that names the entity it belongs with has its row written through the context of
/// that entity's source, enrolled in the owner's open transaction or saved and signalled outside one,
/// exactly as the owner-less call does on the configured source. An owner the registry does not know
/// is a failure <see cref="MMCA.Common.Shared.Abstractions.Result"/>, not a throw. Built through
/// <see cref="ActivatorUtilities"/> over a provider that also registers the
/// <see cref="IEntityDataSourceRegistry"/> double.
/// </summary>
public sealed class InternalCommandSchedulerOwnerRoutingTests : IDisposable
{
    private readonly OwnerRoutingRelationalContext _configured = OwnerRoutingRelationalContext.Create();
    private readonly OwnerRoutingRelationalContext _owner = OwnerRoutingRelationalContext.Create();
    private readonly OwnerRoutingNonRelationalContext _nonRelational = OwnerRoutingNonRelationalContext.Create();
    private readonly FakeTimeProvider _clock = new(InternalCommandTestHarness.Epoch);
    private readonly Mock<IInternalCommandSignal> _signal = new();
    private readonly List<ServiceProvider> _providers = [];

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();

        _configured.Dispose();
        _owner.Dispose();
        _nonRelational.Dispose();
    }

    // -- Item 1 and 7: owner given (runAt overload), the row goes to the owner's source --
    [Fact]
    public async Task ScheduleForAsync_AtAnInstant_WritesTheRowToTheOwnersSourceAndSignals()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();
        var runAt = InternalCommandTestHarness.Epoch.AddMinutes(30);

        var scheduled = await scheduler.ScheduleForAsync<RoutedOwner>(new RecordingCommand("work"), runAt, TestContext.Current.CancellationToken);

        scheduled.IsSuccess.Should().BeTrue();
        var row = (await OwnerRouting.CommandRowsAsync(_owner)).Should().ContainSingle(
            "the command belongs with RoutedOwner, so its row is written to RoutedOwner's source").Which;
        row.Id.Should().Be(scheduled.Value);
        row.ScheduledOn.Should().Be(runAt.UtcDateTime);
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty("the configured source is not the owner's");
        _signal.Verify(s => s.Signal(), Times.Once);
    }

    // -- Item 1 and 7: the delay overload --
    [Fact]
    public async Task ScheduleForAsync_AfterADelay_WritesTheRowToTheOwnersSource()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();

        var scheduled = await scheduler.ScheduleForAsync<RoutedOwner>(new RecordingCommand("later"), TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        scheduled.IsSuccess.Should().BeTrue();
        var row = (await OwnerRouting.CommandRowsAsync(_owner)).Should().ContainSingle().Which;
        row.ScheduledOn.Should().Be(InternalCommandTestHarness.EpochUtc.AddMinutes(5));
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty();
    }

    // -- A process timeout armed for its process aggregate lands beside the aggregate --
    [Fact]
    public async Task ArmForAsync_WritesTheTimeoutRowToTheOwnersSource()
    {
        IProcessTimeoutScheduler timeouts = new ProcessTimeoutScheduler(CreateScheduler(), _clock);

        var armed = await timeouts.ArmForAsync<RoutedOwner, int>(new OwnerTimeout(7), TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        armed.IsSuccess.Should().BeTrue();
        var row = (await OwnerRouting.CommandRowsAsync(_owner)).Should().ContainSingle(
            "the timeout belongs with RoutedOwner, so it commits in RoutedOwner's database").Which;
        row.Id.Should().Be(armed.Value);
        row.ScheduledOn.Should().Be(InternalCommandTestHarness.EpochUtc.AddMinutes(5));
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty("a row in the configured source is a second commit");
    }

    // -- Item 2: no owner, the configured source (green pin) --
    [Fact]
    public async Task ScheduleAsync_WithNoOwner_StillWritesToTheConfiguredSource()
    {
        var scheduler = CreateScheduler();

        var scheduled = await scheduler.ScheduleAsync(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);

        scheduled.IsSuccess.Should().BeTrue();
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().ContainSingle();
        (await OwnerRouting.CommandRowsAsync(_owner)).Should().BeEmpty();
    }

    // -- Item 3: an owner the registry does not know is a failure Result, in the scheduler's error
    // style, naming the owner; nothing is written and nothing is signalled --
    [Fact]
    public async Task ScheduleForAsync_AtAnInstant_OwnerTheRegistryDoesNotKnow_ReturnsAFailureAndWritesNothing()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();

        var scheduled = await scheduler.ScheduleForAsync<UnregisteredOwner>(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);

        ShouldBeUnknownOwnerFailure(scheduled);
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty("an unknown owner must not fall back to the configured source");
        (await OwnerRouting.CommandRowsAsync(_owner)).Should().BeEmpty();
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    [Fact]
    public async Task ScheduleForAsync_AfterADelay_OwnerTheRegistryDoesNotKnow_ReturnsAFailureAndWritesNothing()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();

        var scheduled = await scheduler.ScheduleForAsync<UnregisteredOwner>(new RecordingCommand("later"), TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        ShouldBeUnknownOwnerFailure(scheduled);
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty();
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    // -- Item 4, the reference: what the owner-less call does today when its configured source is
    // non-relational (the table is not mapped there, so EF refuses the row) (green pin) --
    [Fact]
    public async Task ScheduleAsync_ConfiguredSourceIsNonRelational_ThrowsInvalidOperationException()
    {
        var scheduler = CreateScheduler(configured: _nonRelational);

        var act = () => scheduler.ScheduleAsync(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    // -- Item 4: a non-relational owner source does what the reference above does --
    [Fact]
    public async Task ScheduleForAsync_OwnerOnANonRelationalSource_ThrowsAsTodayAndWritesNothing()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();

        var act = () => scheduler.ScheduleForAsync<NonRelationalOwner>(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty(
            "the owner's source cannot hold the row, and writing it to another source would split the commit");
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    // -- Item 5 (twin of ScheduleAsync_InsideATransactionThatRollsBack_PersistsNothing and
    // ScheduleAsync_InsideATransaction_DoesNotSignalTheProcessor): enrolled in the OWNER's transaction --
    [Fact]
    public async Task ScheduleForAsync_InsideTheOwnersTransactionThatRollsBack_EnrolsWithoutSignalAndPersistsNothing()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();

        await using (var transaction = await _owner.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            var scheduled = await scheduler.ScheduleForAsync<RoutedOwner>(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);
            scheduled.IsSuccess.Should().BeTrue();
            _signal.Verify(
                s => s.Signal(),
                Times.Never,
                "inside the owner's transaction the row is only enrolled; a wake now would poll an uncommitted transaction");

            await _owner.SaveChangesAsync(TestContext.Current.CancellationToken);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        _owner.ChangeTracker.Clear();
        (await OwnerRouting.CommandRowsAsync(_owner)).Should().BeEmpty("a rolled-back owner transaction schedules nothing");
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty("nothing was saved to the configured source on the side");
    }

    // -- Item 5 (twin of ScheduleAsync_InsideATransactionThatCommits_PersistsTheRow) --
    [Fact]
    public async Task ScheduleForAsync_InsideTheOwnersTransactionThatCommits_PersistsTheRowInTheOwnersSource()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();

        await using (var transaction = await _owner.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await scheduler.ScheduleForAsync<RoutedOwner>(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);
            await _owner.SaveChangesAsync(TestContext.Current.CancellationToken);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        _owner.ChangeTracker.Clear();
        var row = (await OwnerRouting.CommandRowsAsync(_owner)).Should().ContainSingle().Which;
        row.ScheduledOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        row.ProcessedOn.Should().BeNull();
        (await OwnerRouting.CommandRowsAsync(_configured)).Should().BeEmpty();
    }

    // -- Item 5 (twin of ScheduleAsync_CapturesTheSchedulingPrincipal) --
    [Fact]
    public async Task ScheduleForAsync_CapturesTheSchedulingPrincipalOnTheOwnersRow()
    {
        IInternalCommandScheduler scheduler = CreateScheduler(currentUser: new StubCurrentUserService(42, ["Admin", "Manager"]));

        await scheduler.ScheduleForAsync<RoutedOwner>(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);

        var row = (await OwnerRouting.CommandRowsAsync(_owner)).Should().ContainSingle().Which;
        row.UserId.Should().Be(42);
        row.UserRoles.Should().Be("Admin,Manager");
    }

    // -- Item 8: the class overrides both default members --
    [Fact]
    public void InternalCommandScheduler_DeclaresBothScheduleForAsyncOverloads()
    {
        var owners = OwnerRouting.SlotOwners(
            typeof(InternalCommandScheduler),
            typeof(IInternalCommandScheduler),
            nameof(IInternalCommandScheduler.ScheduleForAsync));

        owners.Should().HaveCount(2, "IInternalCommandScheduler declares two ScheduleForAsync overloads");
        owners.Should().AllSatisfy(owner => owner.Should().Be<InternalCommandScheduler>(
            "a default member that is not overridden ignores the owner and writes to the configured source"));
    }

    // -- Pin written after the code (follow-up round) --

    // 5c: the exact code, an unexpected error (a programming error in the caller).
    [Fact]
    public async Task ScheduleForAsync_OwnerTheRegistryDoesNotKnow_FailsWithTheUnknownOwnerCode()
    {
        IInternalCommandScheduler scheduler = CreateScheduler();

        var scheduled = await scheduler.ScheduleForAsync<UnregisteredOwner>(new RecordingCommand("work"), runAt: null, TestContext.Current.CancellationToken);

        var error = scheduled.Errors.Should().ContainSingle().Which;
        error.Code.Should().Be("InternalCommands.UnknownOwner");
        error.Type.Should().Be(MMCA.Common.Shared.Abstractions.ErrorType.Unexpected);
    }

    /// <summary>
    /// A failure in the scheduler's own error style (an <c>InternalCommands.</c> code, as
    /// <c>InternalCommands.NullCommand</c> and <c>InternalCommands.NotSerializable</c>) whose message
    /// names the owner type, so the programming error is findable from the log line.
    /// </summary>
    private static void ShouldBeUnknownOwnerFailure(MMCA.Common.Shared.Abstractions.Result<Guid> scheduled)
    {
        scheduled.IsFailure.Should().BeTrue("an owner with no data source is a programming error the caller must see");
        var error = scheduled.Errors.Should().ContainSingle().Which;
        error.Code.Should().StartWith("InternalCommands.", "the scheduler's failures share one code prefix");
        error.Message.Should().Contain(nameof(UnregisteredOwner), "the message names the owner the registry does not know");
    }

    /// <summary>A timeout of one <see cref="RoutedOwner"/> process.</summary>
    /// <param name="ProcessId">The process id.</param>
    private sealed record OwnerTimeout(int ProcessId) : IProcessTimeoutCommand<int>;

    private InternalCommandScheduler CreateScheduler(
        ApplicationDbContext? configured = null,
        ICurrentUserService? currentUser = null)
    {
        var factory = OwnerRouting.Factory(configured ?? _configured, _owner, _nonRelational);

        var provider = new ServiceCollection()
            .AddSingleton<IDbContextFactory>(factory.Object)
            .AddSingleton<IDataSourceResolver>(new DefaultDataSourceResolver())
            .AddSingleton(Options.Create(new InternalCommandsSettings { DataSource = DataSource.Sqlite, DatabaseName = "Configured" }))
            .AddSingleton(new InternalCommandOriginCapture(
                currentUser ?? new AnonymousCurrentUserService(),
                new TenantContext(),
                new CorrelationContext()))
            .AddSingleton(_signal.Object)
            .AddSingleton<ILogger<InternalCommandScheduler>>(NullLogger<InternalCommandScheduler>.Instance)
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton<IEntityDataSourceRegistry>(OwnerRouting.Registry())
            .AddSingleton<FrameworkTableTargets>()
            .BuildServiceProvider();

        _providers.Add(provider);
        return ActivatorUtilities.CreateInstance<InternalCommandScheduler>(provider);
    }
}
