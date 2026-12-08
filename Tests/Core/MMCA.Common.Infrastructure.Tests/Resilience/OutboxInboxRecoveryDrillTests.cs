using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Design;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Resilience;

/// <summary>
/// The recovery drill driven through framework code (rubric #29, ADR-009): where
/// <see cref="DatabaseRestoreDrillTests"/> proves the backup primitive, this one proves what the
/// framework owns after a restore. A real <see cref="SqliteDbContext"/> database holding outbox and
/// inbox rows is backed up, lost and restored; then the framework's <see cref="OutboxProcessor"/>
/// drains the restored outbox and must publish exactly the rows that were never dispatched (a
/// dispatched row is never re-sent), and the framework's <see cref="EfInboxStore"/> must still answer
/// for every message consumed before the disaster, so a broker replay of one is refused.
/// </summary>
public sealed class OutboxInboxRecoveryDrillTests
{
    private const string Consumer = "Drill.OrderPlacedHandler";

    [Fact]
    public async Task AfterRestore_TheOutboxRedeliversOnlyUndispatchedRows_AndTheInboxRefusesReplays()
    {
        var primaryPath = Path.Combine(Path.GetTempPath(), $"mmca-dr-outbox-primary-{Guid.NewGuid():N}.db");
        var backupPath = Path.Combine(Path.GetTempPath(), $"mmca-dr-outbox-backup-{Guid.NewGuid():N}.db");
        var cancellationToken = TestContext.Current.CancellationToken;

        try
        {
            // 1. The live database: three events already dispatched (and consumed, so the inbox
            //    holds them) and two still waiting in the outbox when the backup is taken.
            Guid[] dispatched = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
            Guid[] undispatched = [Guid.NewGuid(), Guid.NewGuid()];
            await using (var live = CreateContext(primaryPath))
            {
                await live.Database.EnsureCreatedAsync(cancellationToken);
                live.Set<OutboxMessage>().AddRange(
                    dispatched.Select(id => Row(id, processed: true))
                        .Concat(undispatched.Select(id => Row(id, processed: false))));
                await live.SaveChangesAsync(cancellationToken);

                var inbox = CreateInbox(live);
                foreach (var id in dispatched)
                {
                    await inbox.RecordAsync(id, nameof(DrillIntegrationEvent), Consumer, cancellationToken);
                }
            }

            // 2. Backup, catastrophe (the live file is gone), restore.
            CopyDatabase(primaryPath, backupPath);
            SqliteConnection.ClearAllPools();
            File.Delete(primaryPath);
            CopyDatabase(backupPath, primaryPath);

            // 3. The framework drains the restored outbox.
            await using var restored = CreateContext(primaryPath);
            var published = new List<Guid>();
            var bus = new Mock<IMessageBus>();
            bus.Setup(b => b.PublishAsync(It.IsAny<IIntegrationEvent>(), It.IsAny<CancellationToken>()))
                .Callback<IIntegrationEvent, CancellationToken>((message, _) => published.Add(message.MessageId))
                .Returns(Task.CompletedTask);

            using (var processor = CreateProcessor(restored, bus.Object))
            {
                await processor.ProcessPendingMessagesAsync(cancellationToken);
            }

            published.Should().BeEquivalentTo(
                undispatched,
                "a restored outbox redelivers what was never dispatched, and nothing it had already dispatched");

            restored.ChangeTracker.Clear();
            var rows = await restored.Set<OutboxMessage>().AsNoTracking().ToListAsync(cancellationToken);
            rows.Should().HaveCount(dispatched.Length + undispatched.Length);
            rows.Should().OnlyContain(row => row.ProcessedOn != null, "every restored row ends delivered, once");

            // 4. The broker replays every pre-disaster message (at-least-once delivery across an
            //    outage). The restored inbox still knows each was consumed, so each replay is refused.
            var restoredInbox = CreateInbox(restored);
            foreach (var id in dispatched)
            {
                (await restoredInbox.GetProcessedConsumersAsync(id, cancellationToken))
                    .Should().Contain(Consumer, "the inbox row survived the restore, so the replay is a duplicate");

                // Recording the replay again is absorbed by the (MessageId, Consumer) unique key.
                await restoredInbox.RecordAsync(id, nameof(DrillIntegrationEvent), Consumer, cancellationToken);
            }

            foreach (var id in undispatched)
            {
                (await restoredInbox.GetProcessedConsumersAsync(id, cancellationToken))
                    .Should().BeEmpty("a message first delivered after the restore is not a replay");
            }

            restored.ChangeTracker.Clear();
            (await restored.Set<InboxMessage>().AsNoTracking().CountAsync(cancellationToken))
                .Should().Be(dispatched.Length, "a refused replay records nothing new");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(primaryPath);
            TryDelete(backupPath);
        }
    }

    private static SqliteDbContext CreateContext(string path) =>
        DesignTimeDbContextHelper.CreateSqlite(
            [],
            options => options.ConnectionStrings = new ConnectionStringSettings
            {
                SqliteConnectionString = $"Data Source={path}",
            });

    private static OutboxMessage Row(Guid id, bool processed)
    {
        var occurredOn = DateTime.UtcNow.AddMinutes(-10);
        return new OutboxMessage
        {
            Id = id,
            EventType = typeof(DrillIntegrationEvent).AssemblyQualifiedName!,
            Payload = $$"""{"DateOccurred":"{{occurredOn:O}}","MessageId":"{{id}}"}""",
            OccurredOn = occurredOn,
            ProcessedOn = processed ? occurredOn.AddSeconds(1) : null,
        };
    }

    private static OutboxProcessor CreateProcessor(ApplicationDbContext context, IMessageBus bus)
    {
        var services = new ServiceCollection();
        services.AddSingleton(FactoryFor(context));
        services.AddSingleton(Mock.Of<IDomainEventDispatcher>());
        services.AddSingleton(bus);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);

        return new OutboxProcessor(
            scopeFactory,
            NullLogger<OutboxProcessor>.Instance,
            Options.Create(new OutboxSettings { DataSource = DataSource.Sqlite }),
            Mock.Of<IOutboxSignal>(),
            new FrameworkTableTargets(registry.Object, Resolver()),
            TimeProvider.System);
    }

    private static EfInboxStore CreateInbox(ApplicationDbContext context) =>
        new(
            FactoryFor(context),
            Resolver(),
            Options.Create(new OutboxSettings { DataSource = DataSource.Sqlite }),
            new DeferredPermissionGate.FixedCurrentUserService(new System.Security.Claims.ClaimsPrincipal()),
            NullLogger<EfInboxStore>.Instance,
            TimeProvider.System);

    private static IDbContextFactory FactoryFor(ApplicationDbContext context)
    {
        var factory = new Mock<IDbContextFactory>();
        factory.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(context);
        return factory.Object;
    }

    private static IDataSourceResolver Resolver()
    {
        var resolver = new Mock<IDataSourceResolver>();
        resolver
            .Setup(r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));
        return resolver.Object;
    }

    // The SQLite online-backup API, the primitive DatabaseRestoreDrillTests uses for both directions.
    private static void CopyDatabase(string sourcePath, string destinationPath)
    {
        using var source = new SqliteConnection($"Data Source={sourcePath}");
        using var destination = new SqliteConnection($"Data Source={destinationPath}");
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort temp-file cleanup.
        }
    }

    /// <summary>The integration event the drill's outbox rows carry.</summary>
    public sealed class DrillIntegrationEvent : IIntegrationEvent
    {
        public DateTime DateOccurred { get; init; }

        public Guid MessageId { get; init; } = Guid.NewGuid();
    }
}
