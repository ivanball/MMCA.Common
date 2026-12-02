using System.Reflection;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.Scheduling;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Outbox.Administration;

/// <summary>
/// Coverage for <see cref="OutboxCleanupService"/>: the RetentionDays-disabled path,
/// immediate-shutdown behavior, the private relational-source selection helper (via
/// reflection, mirroring the existing non-public-member test pattern in this project),
/// and the purge sweep itself, driven deterministically through the service's
/// <see cref="TimeProvider"/> extension point with a <see cref="FakeTimeProvider"/> over an in-memory
/// SQLite <see cref="ApplicationDbContext"/> (the BrokerEventBusTests harness pattern).
/// </summary>
public sealed class OutboxCleanupServiceTests
{
    // LoggerMessage event names (the source generator names the EventId after the logging method).
    // The sweep tests use them both to assert specific log entries and as completion signals.
    private const string PurgedEvent = "LogPurged";
    private const string DeadLetterPurgedEvent = "LogDeadLetterPurged";
    private const string InboxPurgedEvent = "LogInboxPurged";
    private const string SourceErrorEvent = "LogSourcePurgeError";

    // FakeTimeProvider epoch, passed explicitly so seeded timestamps are self-explanatory.
    private static readonly DateTimeOffset SweepStart = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // ── Mocks ──
    private sealed record Mocks(
        Mock<IServiceScopeFactory> ScopeFactory,
        Mock<ILogger<OutboxCleanupService>> Logger,
        Mock<IEntityDataSourceRegistry> Registry,
        Mock<IDataSourceResolver> Resolver);

    // ── Factory ──
    private static (OutboxCleanupService Sut, Mocks Mocks) CreateSut(
        OutboxSettings outboxSettings,
        MessageBusSettings? messageBusSettings = null,
        InboxSettings? inboxSettings = null)
    {
        var scopeFactory = new Mock<IServiceScopeFactory>();

        var logger = new Mock<ILogger<OutboxCleanupService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);

        var resolver = new Mock<IDataSourceResolver>();
        resolver
            .Setup(r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));

        var sut = new OutboxCleanupService(
            scopeFactory.Object,
            logger.Object,
            Options.Create(outboxSettings),
            new InboxPosture(messageBusSettings ?? new MessageBusSettings(), inboxSettings ?? new InboxSettings()),
            new FrameworkTableTargets(registry.Object, resolver.Object), timeProvider: TimeProvider.System);

        return (sut, new Mocks(scopeFactory, logger, registry, resolver));
    }

    // ── Disabled path: RetentionDays 0 logs and exits without touching the store ──
    [Fact]
    public async Task ExecuteAsync_RetentionDaysZero_LogsDisabledAndNeverTouchesTheStore()
    {
        var (sut, mocks) = CreateSut(new OutboxSettings { RetentionDays = 0 });
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue(
            "the disabled path should return immediately without faulting");
        mocks.ScopeFactory.Verify(f => f.CreateScope(), Times.Never);
        mocks.Registry.Verify(r => r.GetPhysicalSourcesInUse(), Times.Never);
        // The LoggerMessage source generator names the EventId after the logging method, and its
        // LoggerMessageState does not expose the formatted message via ToString(), so the event
        // id is the stable way to assert THIS specific log entry was written.
        mocks.Logger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.Is<EventId>(e => e.Name == "LogCleanupDisabled"),
                It.IsAny<It.IsAnyType>(),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    // ── Disabled path: a negative retention behaves like 0 (guard is <= 0) ──
    [Fact]
    public async Task ExecuteAsync_NegativeRetentionDays_ExitsWithoutPurging()
    {
        var (sut, mocks) = CreateSut(new OutboxSettings { RetentionDays = -1 });
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue();
        mocks.ScopeFactory.Verify(f => f.CreateScope(), Times.Never);
    }

    // ── Shutdown: StopAsync during the initial interval wait completes promptly, no sweep ──
    [Fact]
    public async Task StopAsync_DuringInitialIntervalWait_ShutsDownPromptlyWithoutSweeping()
    {
        var (sut, mocks) = CreateSut(new OutboxSettings { RetentionDays = 7, CleanupIntervalHours = 1 });
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        service.ExecuteTask!.IsCompleted.Should().BeFalse(
            "the service should be waiting out the first cleanup interval, not running or finished");

        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // .NET 10's BackgroundService dispatches ExecuteAsync via Task.Run(..., stoppingToken), so a
        // stop that wins the race against the thread pool cancels ExecuteTask outright before
        // ExecuteAsync ever runs (task ends Canceled, not RanToCompletion). Both outcomes are a
        // graceful prompt shutdown; the contract to pin is completed-without-fault and no sweep.
        service.ExecuteTask.IsCompleted.Should().BeTrue("StopAsync must not return before the execute task settles");
        service.ExecuteTask.IsFaulted.Should().BeFalse(
            "cancellation during the interval wait must exit the loop gracefully, not fault");
        mocks.ScopeFactory.Verify(
            f => f.CreateScope(),
            Times.Never,
            "no purge sweep should run when the service is stopped before the first interval elapses");
    }

    // ── Shutdown: cancelling the start token during the interval wait also exits gracefully ──
    [Fact]
    public async Task ExecuteAsync_StartTokenCancelledDuringIntervalWait_ExitsGracefully()
    {
        var (sut, mocks) = CreateSut(new OutboxSettings { RetentionDays = 7, CleanupIntervalHours = 1 });
        using var service = sut;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await service.StartAsync(cts.Token);
        try
        {
            await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (OperationCanceledException)
        {
            // .NET 10's BackgroundService dispatches ExecuteAsync via Task.Run(..., stoppingToken):
            // when the 100ms token fires before the pool runs the work item, ExecuteTask ends
            // Canceled without ExecuteAsync ever starting. That is still a graceful non-faulted exit.
        }

        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask!.IsCompleted.Should().BeTrue();
        service.ExecuteTask.IsFaulted.Should().BeFalse(
            "cancelling the start token during the interval wait must exit gracefully, not fault");
        mocks.ScopeFactory.Verify(f => f.CreateScope(), Times.Never);
    }

    // ── Source selection: Cosmos sources are excluded, the publish target is appended ──
    [Fact]
    public void GetRelationalSources_ExcludesCosmosSourcesAndAppendsPublishTarget()
    {
        var (sut, mocks) = CreateSut(new OutboxSettings
        {
            DataSource = DataSource.SQLServer,
            DatabaseName = "Outbox",
        });
        using var service = sut;
        var conference = new DataSourceKey(DataSource.SQLServer, "Conference");
        var engagement = new DataSourceKey(DataSource.CosmosDB, "Engagement");
        var publishTarget = new DataSourceKey(DataSource.SQLServer, "Outbox");
        mocks.Registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([conference, engagement]);
        mocks.Resolver
            .Setup(r => r.ResolveLogical(DataSource.SQLServer, "Outbox"))
            .Returns(publishTarget);

        List<DataSourceKey> sources = InvokeGetRelationalSources(service);

        sources.Should().Equal(conference, publishTarget);
    }

    // ── Source selection: a Cosmos publish target is never appended (and never resolved) ──
    [Fact]
    public void GetRelationalSources_CosmosPublishTarget_DoesNotAppendTarget()
    {
        var (sut, mocks) = CreateSut(new OutboxSettings { DataSource = DataSource.CosmosDB });
        using var service = sut;
        var conference = new DataSourceKey(DataSource.SQLServer, "Conference");
        mocks.Registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([conference]);

        List<DataSourceKey> sources = InvokeGetRelationalSources(service);

        sources.Should().Equal(conference);
        mocks.Resolver.Verify(
            r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()),
            Times.Never);
    }

    // ── Source selection: a registry source equal to the publish target is deduplicated ──
    [Fact]
    public void GetRelationalSources_PublishTargetAlreadyInRegistry_IsDeduplicated()
    {
        var (sut, mocks) = CreateSut(new OutboxSettings { DataSource = DataSource.SQLServer });
        using var service = sut;
        var defaultSqlServer = DataSourceKey.Default(DataSource.SQLServer);
        mocks.Registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([defaultSqlServer]);

        List<DataSourceKey> sources = InvokeGetRelationalSources(service);

        sources.Should().Equal(defaultSqlServer);
    }

    // ── Purge sweep: processed rows older than the retention cutoff are deleted ──
    [Fact]
    public async Task PurgeSweep_DeletesProcessedRowsOlderThanRetention_KeepsRecentAndPending()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var oldProcessed = ProcessedOutboxMessage(SweepStart.UtcDateTime.AddDays(-8));
        var recentProcessed = ProcessedOutboxMessage(SweepStart.UtcDateTime.AddDays(-1));
        var pending = PendingOutboxMessage(SweepStart.UtcDateTime.AddDays(-30));
        context.AddRange(oldProcessed, recentProcessed, pending);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, _, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings { RetentionDays = 7, CleanupIntervalHours = 1, DataSource = DataSource.Sqlite },
            observedLogEvent: PurgedEvent);
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        List<Guid> remaining = await context.Set<OutboxMessage>().AsNoTracking()
            .Select(m => m.Id)
            .ToListAsync(CancellationToken.None);
        remaining.Should().BeEquivalentTo(
            [recentProcessed.Id, pending.Id],
            "only PROCESSED rows older than the retention cutoff are purged; newer processed rows and pending rows survive");
    }

    // ── Purge sweep: a dead-lettered row is deleted past its retention window, and the deletion is
    // logged at Warning because it destroys the only record that the event was raised ──
    [Fact]
    public async Task PurgeSweep_DeletesDeadLetteredRowsOlderThanRetention_KeepsRecentAndStillRetrying()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        // Two stamped dead letters, one past the window; a row still retrying is never the sweep's.
        var oldDeadLettered = DeadLetteredOutboxMessage(SweepStart.UtcDateTime.AddDays(-8), retryCount: 3);
        var recentDeadLettered = DeadLetteredOutboxMessage(SweepStart.UtcDateTime.AddDays(-1), retryCount: 3);
        var oldStillRetrying = PendingWithRetries(SweepStart.UtcDateTime.AddDays(-30), retryCount: 1);
        context.AddRange(oldDeadLettered, recentDeadLettered, oldStillRetrying);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, logger, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings
            {
                RetentionDays = 7,
                CleanupIntervalHours = 1,
                MaxRetries = 3,
                DataSource = DataSource.Sqlite,
            },
            observedLogEvent: DeadLetterPurgedEvent);
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        List<Guid> remaining = await context.Set<OutboxMessage>().AsNoTracking()
            .Select(m => m.Id)
            .ToListAsync(CancellationToken.None);
        remaining.Should().BeEquivalentTo(
            [recentDeadLettered.Id, oldStillRetrying.Id],
            "only dead-lettered rows older than retention are purged; recent dead rows and still-retrying rows survive");
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.Is<EventId>(e => e.Name == DeadLetterPurgedEvent),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce,
            "deleting an undelivered event is the one cleanup action nothing can undo, so it is never silent");
    }

    // -- L234, reworked for G4-3: the dead-letter window runs from the dead-letter stamp, so a row
    // replayed and dead-lettered again, or a long-delayed one, is not purged on the next sweep; and a
    // row with no stamp is not a dead letter at all, whatever its retry count --
    [Fact]
    public async Task PurgeSweep_KeysTheDeadLetterWindowOnTheDeadLetterStamp()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var recentlyDeadLettered = DeadLetteredOutboxMessage(
            SweepStart.UtcDateTime.AddDays(-8), retryCount: 3, deadLetteredOn: SweepStart.UtcDateTime.AddHours(-1));
        var longAgoDeadLettered = DeadLetteredOutboxMessage(
            SweepStart.UtcDateTime.AddDays(-8), retryCount: 3, deadLetteredOn: SweepStart.UtcDateTime.AddDays(-8));
        var unstamped = PendingWithRetries(SweepStart.UtcDateTime.AddDays(-8), retryCount: 3);
        context.AddRange(recentlyDeadLettered, longAgoDeadLettered, unstamped);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, _, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings
            {
                RetentionDays = 7,
                CleanupIntervalHours = 1,
                MaxRetries = 3,
                DataSource = DataSource.Sqlite,
            },
            observedLogEvent: DeadLetterPurgedEvent);
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        List<Guid> remaining = await context.Set<OutboxMessage>().AsNoTracking()
            .Select(m => m.Id)
            .ToListAsync(CancellationToken.None);
        remaining.Should().BeEquivalentTo(
            [recentlyDeadLettered.Id, unstamped.Id],
            "a row dead-lettered an hour ago keeps its window however old its OccurredOn, an old dead letter is purged, and an unstamped row is still pending");
    }

    // ── Purge sweep: one unreachable source must not stop the others from being purged ──
    [Fact]
    public async Task PurgeSweep_WhenOneSourceThrows_StillPurgesTheOtherSources()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var oldProcessed = ProcessedOutboxMessage(SweepStart.UtcDateTime.AddDays(-8));
        context.Add(oldProcessed);
        await context.SaveChangesAsync(CancellationToken.None);

        var broken = new DataSourceKey(DataSource.Sqlite, "Broken");
        var (sut, sweepObserved, logger, scopeServices) = CreateSweepSut(
            timeProvider,
            key => key == broken ? throw new InvalidOperationException("unreachable database") : context,
            [broken, DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings { RetentionDays = 7, CleanupIntervalHours = 1, DataSource = DataSource.Sqlite },
            observedLogEvent: PurgedEvent);
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        (await context.Set<OutboxMessage>().AsNoTracking().CountAsync(CancellationToken.None)).Should().Be(
            0, "the healthy source is purged even though an earlier source failed");
        logger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.Is<EventId>(e => e.Name == SourceErrorEvent),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce,
            "the unreachable source is reported per-source instead of aborting the sweep");
    }

    // -- Purge sweep: inbox purge is gated on the resolved inbox posture (off for the in-process default) --
    [Fact]
    public async Task PurgeSweep_InboxDisabled_LeavesOldInboxRowsUntouched()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var oldProcessed = ProcessedOutboxMessage(SweepStart.UtcDateTime.AddDays(-8));
        var oldInbox = InboxMessageProcessedOn(SweepStart.UtcDateTime.AddDays(-8));
        context.AddRange(oldProcessed, oldInbox);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, logger, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings { RetentionDays = 7, CleanupIntervalHours = 1, DataSource = DataSource.Sqlite },
            observedLogEvent: PurgedEvent);
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        (await context.Set<OutboxMessage>().AsNoTracking().CountAsync(CancellationToken.None)).Should().Be(0);
        (await context.Set<InboxMessage>().AsNoTracking().CountAsync(CancellationToken.None)).Should().Be(
            1, "inbox purging must not run while the host has no inbox");
        logger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.Is<EventId>(e => e.Name == InboxPurgedEvent),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    // ── Purge sweep: with the inbox enabled, old inbox rows are purged and recent ones survive ──
    [Fact]
    public async Task PurgeSweep_InboxEnabled_PurgesOldInboxRowsAndKeepsRecent()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var oldInbox = InboxMessageProcessedOn(SweepStart.UtcDateTime.AddDays(-8));
        var recentInbox = InboxMessageProcessedOn(SweepStart.UtcDateTime.AddDays(-1));
        context.AddRange(oldInbox, recentInbox);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, _, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings { RetentionDays = 7, CleanupIntervalHours = 1, DataSource = DataSource.Sqlite },
            observedLogEvent: InboxPurgedEvent,
            new MessageBusSettings { Provider = MessageBusProviders.RabbitMq },
            new InboxSettings { RetentionDays = 7 });
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        List<Guid> remaining = await context.Set<InboxMessage>().AsNoTracking()
            .Select(m => m.Id)
            .ToListAsync(CancellationToken.None);
        remaining.Should().BeEquivalentTo(
            [recentInbox.Id],
            "inbox rows processed before the retention cutoff are purged; newer rows survive");
    }

    // -- M7 (EVT-5): the inbox keeps its own window (Inbox:RetentionDays, default 30), so the dedup
    // horizon is no longer the outbox's 7 days --
    [Fact]
    public async Task PurgeSweep_InboxWindowIsIndependentOfTheOutboxWindow()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var processedPastOutboxWindow = ProcessedOutboxMessage(SweepStart.UtcDateTime.AddDays(-8));
        var inboxInsideInboxWindow = InboxMessageProcessedOn(SweepStart.UtcDateTime.AddDays(-8));
        var inboxPastInboxWindow = InboxMessageProcessedOn(SweepStart.UtcDateTime.AddDays(-31));
        context.AddRange(processedPastOutboxWindow, inboxInsideInboxWindow, inboxPastInboxWindow);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, _, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings { RetentionDays = 7, CleanupIntervalHours = 1, DataSource = DataSource.Sqlite },
            observedLogEvent: InboxPurgedEvent,
            new MessageBusSettings { Provider = MessageBusProviders.RabbitMq });
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        (await context.Set<OutboxMessage>().AsNoTracking().CountAsync(CancellationToken.None))
            .Should().Be(0, "the processed row is past the 7-day outbox window");
        (await context.Set<InboxMessage>().AsNoTracking().Select(m => m.Id).ToListAsync(CancellationToken.None))
            .Should().BeEquivalentTo(
                [inboxInsideInboxWindow.Id],
                "the inbox keeps its rows for its own 30-day default, not for the outbox's 7 days");
    }

    // -- M7 (EVT-109): RetentionDays = 0 keeps processed rows forever but no longer switches the
    // dead-letter sweep off with it --
    [Fact]
    public async Task PurgeSweep_RetentionDaysZero_StillSweepsDeadLettersOnTheirOwnWindow()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var oldProcessed = ProcessedOutboxMessage(SweepStart.UtcDateTime.AddDays(-100));
        var oldDeadLetter = DeadLetteredOutboxMessage(SweepStart.UtcDateTime.AddDays(-31), retryCount: 3);
        var recentDeadLetter = DeadLetteredOutboxMessage(SweepStart.UtcDateTime.AddDays(-1), retryCount: 3);
        context.AddRange(oldProcessed, oldDeadLetter, recentDeadLetter);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, _, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings { RetentionDays = 0, DeadLetterRetentionDays = 30, CleanupIntervalHours = 1, DataSource = DataSource.Sqlite },
            observedLogEvent: DeadLetterPurgedEvent);
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        (await context.Set<OutboxMessage>().AsNoTracking().Select(m => m.Id).ToListAsync(CancellationToken.None))
            .Should().BeEquivalentTo(
                [oldProcessed.Id, recentDeadLetter.Id],
                "processed rows are kept forever at RetentionDays 0, while dead letters still expire after 30 days");
    }

    // -- M7 (EVT-109): with both outbox windows off the inbox window alone keeps the service running --
    [Fact]
    public async Task PurgeSweep_BothOutboxWindowsZero_StillPurgesTheInbox()
    {
        var timeProvider = new FakeTimeProvider(SweepStart);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(CancellationToken.None);
        await using var context = CleanupTestContext.Create(connection);

        var oldProcessed = ProcessedOutboxMessage(SweepStart.UtcDateTime.AddDays(-100));
        var oldDeadLetter = DeadLetteredOutboxMessage(SweepStart.UtcDateTime.AddDays(-100), retryCount: 3);
        var oldInbox = InboxMessageProcessedOn(SweepStart.UtcDateTime.AddDays(-31));
        context.AddRange(oldProcessed, oldDeadLetter, oldInbox);
        await context.SaveChangesAsync(CancellationToken.None);

        var (sut, sweepObserved, _, scopeServices) = CreateSweepSut(
            timeProvider,
            _ => context,
            [DataSourceKey.Default(DataSource.Sqlite)],
            new OutboxSettings { RetentionDays = 0, CleanupIntervalHours = 1, DataSource = DataSource.Sqlite },
            observedLogEvent: InboxPurgedEvent,
            new MessageBusSettings { Provider = MessageBusProviders.RabbitMq });
        await using var scope = scopeServices;
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await FakeClockLoop.AdvanceUntilAsync(timeProvider, TimeSpan.FromHours(1), sweepObserved);
        await service.StopAsync(CancellationToken.None);

        (await context.Set<OutboxMessage>().AsNoTracking().CountAsync(CancellationToken.None))
            .Should().Be(2, "both outbox windows are off, so neither outbox row is touched");
        (await context.Set<InboxMessage>().AsNoTracking().CountAsync(CancellationToken.None))
            .Should().Be(0, "the inbox window runs on its own");
    }

    // -- M7 (EVT-105): an explicit EnableInbox=true on the in-process provider resolves to no inbox,
    // so it cannot keep the cleanup service alive on its own --
    [Fact]
    public async Task ExecuteAsync_InProcessWithEnableInboxTrueAndOutboxWindowsZero_IsDisabled()
    {
        var (sut, mocks) = CreateSut(
            new OutboxSettings { RetentionDays = 0 },
            new MessageBusSettings { Provider = MessageBusProviders.InProcess, EnableInbox = true });
        using var service = sut;

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        mocks.ScopeFactory.Verify(f => f.CreateScope(), Times.Never);
        mocks.Logger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.Is<EventId>(e => e.Name == "LogCleanupDisabled"),
                It.IsAny<It.IsAnyType>(),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    // ── Helpers ──

    /// <summary>
    /// Reads the sources behind the internal <c>GetRelationalTargets</c> so the pure
    /// source-selection logic can be verified without driving the hour-scale purge loop. With no
    /// tenancy configured every target is a shared-database target, so the sources are the whole set.
    /// </summary>
    private static List<DataSourceKey> InvokeGetRelationalSources(OutboxCleanupService sut) =>
        [.. sut.GetRelationalTargets().Select(target => target.Source)];

    // ── Sweep-test harness ──

    /// <summary>
    /// Builds an <see cref="OutboxCleanupService"/> wired for a real sweep: a real
    /// <see cref="IServiceScopeFactory"/> resolving a mocked <see cref="IDbContextFactory"/>
    /// (routing each <see cref="DataSourceKey"/> through <paramref name="contextForSource"/>),
    /// the <see cref="FakeTimeProvider"/> extension point, and a logger whose <paramref name="observedLogEvent"/>
    /// completes the returned task so tests can await the sweep deterministically.
    /// </summary>
    private static (OutboxCleanupService Sut,
        Task SweepObserved,
        Mock<ILogger<OutboxCleanupService>> Logger,
        ServiceProvider ScopeServices) CreateSweepSut(
            FakeTimeProvider timeProvider,
            Func<DataSourceKey, ApplicationDbContext> contextForSource,
            IReadOnlyCollection<DataSourceKey> registrySources,
            OutboxSettings settings,
            string observedLogEvent,
            MessageBusSettings? messageBusSettings = null,
            InboxSettings? inboxSettings = null)
    {
        var dbContextFactory = new Mock<IDbContextFactory>();
        dbContextFactory
            .Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>()))
            .Returns((DataSourceKey key) => contextForSource(key));

        var services = new ServiceCollection();
        services.AddScoped(_ => dbContextFactory.Object);
        var scopeServices = services.BuildServiceProvider();

        var sweepObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new Mock<ILogger<OutboxCleanupService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        logger
            .Setup(l => l.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(invocation =>
            {
                if (string.Equals(((EventId)invocation.Arguments[1]!).Name, observedLogEvent, StringComparison.Ordinal))
                {
                    sweepObserved.TrySetResult();
                }
            }));

        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns(registrySources);

        var resolver = new Mock<IDataSourceResolver>();
        resolver
            .Setup(r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));

        var sut = new OutboxCleanupService(
            scopeServices.GetRequiredService<IServiceScopeFactory>(),
            logger.Object,
            Options.Create(settings),
            new InboxPosture(messageBusSettings ?? new MessageBusSettings(), inboxSettings ?? new InboxSettings()),
            new FrameworkTableTargets(registry.Object, resolver.Object),
            timeProvider);

        return (sut, sweepObserved.Task, logger, scopeServices);
    }

    private static OutboxMessage ProcessedOutboxMessage(DateTime processedOn) => new()
    {
        EventType = "Test.Event",
        Payload = "{}",
        OccurredOn = processedOn.AddMinutes(-1),
        ProcessedOn = processedOn,
    };

    private static OutboxMessage PendingOutboxMessage(DateTime occurredOn) => new()
    {
        EventType = "Test.Event",
        Payload = "{}",
        OccurredOn = occurredOn,
    };

    /// <summary>
    /// A dead letter as the processor leaves one (G4-3): explicitly stamped, by default at the
    /// instant the event occurred.
    /// </summary>
    private static OutboxMessage DeadLetteredOutboxMessage(DateTime occurredOn, int retryCount, DateTime? deadLetteredOn = null) => new()
    {
        EventType = "Test.Event",
        Payload = "{}",
        OccurredOn = occurredOn,
        RetryCount = retryCount,
        LastError = "boom",
        DeadLetteredOn = deadLetteredOn ?? occurredOn,
        DeadLetterReason = "retries_exhausted",
    };

    private static OutboxMessage PendingWithRetries(DateTime occurredOn, int retryCount) => new()
    {
        EventType = "Test.Event",
        Payload = "{}",
        OccurredOn = occurredOn,
        RetryCount = retryCount,
    };

    private static InboxMessage InboxMessageProcessedOn(DateTime processedOn) => new()
    {
        MessageId = Guid.NewGuid(),
        EventType = "Test.Event",
        Consumer = "Tests.Handler",
        ProcessedOn = processedOn,
    };

    /// <summary>
    /// A test <see cref="ApplicationDbContext"/> mapping both <see cref="OutboxMessage"/> and
    /// <see cref="InboxMessage"/> (the two tables the cleanup service sweeps), SQLite-portable,
    /// following the BrokerEventBusTests harness pattern.
    /// </summary>
    private sealed class CleanupTestContext : ApplicationDbContext
    {
        private CleanupTestContext(DbContextOptions<CleanupTestContext> options, IServiceProvider serviceProvider)
            : base(options, serviceProvider, new NullAssemblyProvider(), TestPhysicalDataSources.Sqlite())
        {
        }

        public static CleanupTestContext Create(SqliteConnection connection)
        {
            IServiceProvider sp = BuildContextServices();

            var options = new DbContextOptionsBuilder<CleanupTestContext>()
                .UseSqlite(connection)
                .Options;

            var context = new CleanupTestContext(options, sp);
            context.Database.EnsureCreated();
            return context;
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OutboxMessage>(entity =>
            {
                entity.ToTable("OutboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.Property(e => e.Payload).IsRequired();
                entity.Property(e => e.LastError).HasMaxLength(4000);
            });
            modelBuilder.Entity<InboxMessage>(entity =>
            {
                entity.ToTable("InboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.HasIndex(e => e.MessageId).IsUnique();
            });
        }

        private static ServiceProvider BuildContextServices()
        {
            var services = new ServiceCollection();
            services.AddSingleton(new AuditSaveChangesInterceptor(TimeProvider.System));
            services.AddSingleton(_ =>
            {
                var dispatcher = new Mock<IDomainEventDispatcher>();
                var logger = new Mock<ILogger<DomainEventSaveChangesInterceptor>>();
                var outboxSignal = new Mock<IOutboxSignal>();
                return new DomainEventSaveChangesInterceptor(dispatcher.Object, logger.Object, outboxSignal.Object, timeProvider: TimeProvider.System);
            });
            services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
            return services.BuildServiceProvider();
        }
    }

    private sealed class NullAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [];
    }
}
