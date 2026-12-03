using System.Reflection;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Inbox;

/// <summary>
/// Proves the consumer-side idempotency inbox (ADR-021) deduplicates against a real database with
/// the production unique constraint on (MessageId, Consumer): a handler is recorded once per message,
/// handlers are recorded independently of each other, a legacy message-wide row still answers for
/// every handler, and a concurrent duplicate delivery is absorbed by the unique index instead of
/// thrown. Also covers <see cref="EfInboxRecorder"/>, the staging half a scoped handler uses.
/// </summary>
public sealed class EfInboxStoreTests : IDisposable
{
    private const string ConsumerA = "Tests.HandlerA";
    private const string ConsumerB = "Tests.HandlerB";

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _contextServices;
    private readonly InboxTestDbContext _contextA;
    private readonly InboxTestDbContext _contextB;

    public EfInboxStoreTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        // The base ApplicationDbContext resolves its interceptors from a service provider during
        // OnConfiguring: mirror the OutboxProcessorTests fixture so the test context can be built.
        var contextServices = new ServiceCollection();
        contextServices.AddSingleton(TimeProvider.System);
        var dispatcher = Mock.Of<IDomainEventDispatcher>();
        contextServices.AddSingleton(dispatcher);
        contextServices.AddSingleton(new AuditSaveChangesInterceptor(TimeProvider.System));
        var outboxSignal = Mock.Of<MMCA.Common.Infrastructure.Persistence.Outbox.Processing.IOutboxSignal>();
        contextServices.AddSingleton(new DomainEventSaveChangesInterceptor(
            dispatcher, NullLogger<DomainEventSaveChangesInterceptor>.Instance, outboxSignal, timeProvider: TimeProvider.System));
        contextServices.AddSingleton(Mock.Of<IEntityConfigurationAssemblyProvider>(
            p => p.GetConfigurationAssemblies() == Array.Empty<Assembly>()));
        contextServices.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
        _contextServices = contextServices.BuildServiceProvider();

        // Two contexts over the SAME in-memory database simulate two consumer scopes racing to record
        // the same redelivered message.
        _contextA = CreateContext();
        _contextB = CreateContext();
        _contextA.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _contextA.Dispose();
        _contextB.Dispose();
        _contextServices.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Record_ThenGetProcessedConsumers_NamesThatConsumerForThatMessageOnly()
    {
        var store = CreateStore(_contextA);
        var messageId = Guid.NewGuid();

        (await store.GetProcessedConsumersAsync(messageId, CancellationToken.None)).Should().BeEmpty(
            "the message has not been processed yet");

        await store.RecordAsync(messageId, "TestIntegrationEvent", ConsumerA, CancellationToken.None);

        var processed = await store.GetProcessedConsumersAsync(messageId, CancellationToken.None);
        processed.Should().Contain(ConsumerA, "the handler was just recorded as having processed the message");
        processed.Should().NotContain(ConsumerB, "the key is per handler: another handler of the same message has not run yet");
        processed.Should().HaveCount(1);
        (await store.GetProcessedConsumersAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeEmpty(
            "an unrelated message id was never processed");
    }

    [Fact]
    public async Task GetProcessedConsumers_ReadsEveryHandlerOfTheMessageInOneQuery()
    {
        var messageId = Guid.NewGuid();
        var seed = CreateStore(_contextB);
        await seed.RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        await seed.RecordAsync(messageId, "OrderPlaced", ConsumerB, CancellationToken.None);
        var commands = new CommandCounter();
        await using var counted = CreateContext(commands);

        var processed = await CreateStore(counted).GetProcessedConsumersAsync(messageId, CancellationToken.None);

        processed.Should().BeEquivalentTo(ConsumerA, ConsumerB);
        commands.Count.Should().Be(1, "one read per message answers for every handler (MOD-206)");
    }

    [Fact]
    public async Task Record_ForAHandlerThatStagedNothing_IsOneInsert()
    {
        // Only a handler that staged its own row can find it already committed; any other handler is
        // recorded without the read that used to precede every insert.
        var messageId = Guid.NewGuid();
        var commands = new CommandCounter();
        await using var counted = CreateContext(commands);

        using (InboxConsumeScope.Enter(messageId, ConsumerA))
        {
            await CreateStore(counted).RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        }

        commands.Count.Should().Be(1);
        (await _contextB.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(1);
    }

    [Fact]
    public async Task Record_ForAHandlerThatStagedItsRow_ReadsBeforeItWrites()
    {
        var messageId = Guid.NewGuid();
        var commands = new CommandCounter();
        await using var counted = CreateContext(commands);

        using (InboxConsumeScope.Enter(messageId, ConsumerA))
        {
            CreateRecorder(_contextB).Stage(messageId, "OrderPlaced", ConsumerA);
            _contextB.ChangeTracker.Clear();
            await CreateStore(counted).RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        }

        commands.Count.Should().Be(2, "a staged handler may have committed its row, so the store checks first");
        (await _contextB.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(1);
    }

    [Fact]
    public async Task Record_ForAnUnstagedHandlerWhoseRowAlreadyExists_IsAbsorbedByTheDuplicateFallback()
    {
        var messageId = Guid.NewGuid();
        await CreateStore(_contextB).RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);

        var record = async () => await CreateStore(_contextA).RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        await record.Should().NotThrowAsync("the unique index rejection is re-queried and treated as recorded");

        (await _contextA.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(1);
        _contextA.ChangeTracker.Entries<InboxMessage>().Should().BeEmpty("the rejected row is detached so the scope stays usable");
    }

    [Fact]
    public async Task TwoHandlersOfOneMessage_AreRecordedAsTwoRows()
    {
        // The old message-wide unique index rejected the second handler's row; the composite index
        // must admit it.
        var store = CreateStore(_contextA);
        var messageId = Guid.NewGuid();

        await store.RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        await store.RecordAsync(messageId, "OrderPlaced", ConsumerB, CancellationToken.None);

        (await _contextB.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(2);
    }

    [Fact]
    public async Task LegacyRowWithAnEmptyConsumer_CountsAsProcessedForEveryHandler()
    {
        // A row written before the key was per handler meant "every handler of this message ran".
        // After the upgrade it must keep meaning exactly that, or every message already in flight
        // at the deploy would run all its handlers again.
        var messageId = Guid.NewGuid();
        _contextB.Set<InboxMessage>().Add(new InboxMessage
        {
            MessageId = messageId,
            EventType = "OrderPlaced",
            Consumer = string.Empty,
        });
        await _contextB.SaveChangesAsync(CancellationToken.None);

        var store = CreateStore(_contextA);

        // The set carries the legacy marker; InboxHandlerLoop skips every handler on it
        // (IntegrationEventConsumerTests.Consume_WithALegacyMessageWideRow_SkipsEveryHandler).
        (await store.GetProcessedConsumersAsync(messageId, CancellationToken.None)).Should().ContainSingle()
            .Which.Should().Be(EfInboxStore.LegacyConsumer);
    }

    [Fact]
    public async Task Record_AfterTheHandlerAlreadyCommittedTheRow_WritesNothingFurther()
    {
        // The scoped-handler path: the handler staged its row and its own save committed it, then the
        // consumer records. That must be a quiet no-op, not a rejected duplicate insert.
        var messageId = Guid.NewGuid();
        using var consume = InboxConsumeScope.Enter(messageId, ConsumerA);
        CreateRecorder(_contextB).Stage(messageId, "OrderPlaced", ConsumerA);
        await _contextB.SaveChangesAsync(CancellationToken.None);
        var commands = new CommandCounter();
        await using var counted = CreateContext(commands);

        var record = async () => await CreateStore(counted).RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        await record.Should().NotThrowAsync();

        commands.Count.Should().Be(1, "the existence check finds the row, so no insert is attempted");

        (await _contextA.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(1);
        _contextA.ChangeTracker.Entries<InboxMessage>().Should().BeEmpty("nothing was staged for an already recorded handler");
    }

    [Fact]
    public async Task ConcurrentDuplicateDelivery_AbsorbedByUniqueIndex_NoThrow_OneRow()
    {
        // Two consumer scopes record the SAME handler for the SAME message: an at-least-once broker
        // redelivering before the first ack lands. Scope A's insert commits just before scope B's,
        // so B's own insert is the one the unique index rejects.
        var messageId = Guid.NewGuid();
        await using var raced = CreateContext(new RaceInterceptor(
            () => CreateStore(_contextA).RecordAsync(messageId, "UserRegistered", ConsumerA, CancellationToken.None)));
        var storeB = CreateStore(raced);

        var duplicate = async () => await storeB.RecordAsync(messageId, "UserRegistered", ConsumerA, CancellationToken.None);
        await duplicate.Should().NotThrowAsync("a concurrent duplicate delivery is idempotent, not an error");

        (await _contextA.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(
            1, "the unique index guarantees exactly one inbox row per message and handler");
    }

    [Fact]
    public async Task AfterAbsorbedDuplicate_TheSameScopeCanStillRecordAnotherHandler()
    {
        // The context is cached per data source for the whole scope, so the rejected row has to be
        // detached. Left Added, it poisoned the scope: the next handler's record re-attempted the
        // duplicate insert and threw.
        var messageId = Guid.NewGuid();
        var race = new RaceInterceptor(
            () => CreateStore(_contextA).RecordAsync(messageId, "UserRegistered", ConsumerA, CancellationToken.None));
        await using var raced = CreateContext(race);
        var storeB = CreateStore(raced);

        await storeB.RecordAsync(messageId, "UserRegistered", ConsumerA, CancellationToken.None);

        var next = async () => await storeB.RecordAsync(messageId, "UserRegistered", ConsumerB, CancellationToken.None);
        await next.Should().NotThrowAsync("the rejected duplicate must not poison the scope's context");

        (await CreateStore(_contextA).GetProcessedConsumersAsync(messageId, CancellationToken.None)).Should().Contain(
            ConsumerB, "the second handler must actually have been persisted");
        (await _contextA.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(2);
    }

    [Fact]
    public async Task NonDuplicateWriteFailure_IsRethrown_AndNothingIsRecorded()
    {
        // A write that fails for a reason OTHER than the unique index must surface: swallowing it
        // would ACK a message whose inbox row was never written, so the broker never redelivers and
        // the handler's record is lost.
        var messageId = Guid.NewGuid();
        await using var failing = CreateContext(new RaceInterceptor(
            () => throw new DbUpdateException("disk full")));
        var store = CreateStore(failing);

        var record = async () => await store.RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        await record.Should().ThrowAsync<DbUpdateException>();

        (await CreateStore(_contextA).GetProcessedConsumersAsync(messageId, CancellationToken.None)).Should().NotContain(
            ConsumerA, "the row was never written, so the handler must stay eligible for redelivery");
    }

    // L179: RecordAsync saves the consume scope's SHARED context, so anything left pending on it must
    // be stamped with the publisher's restored user, not as the system.
    [Fact]
    public async Task Record_StampsCoPendingEntitiesWithTheRestoredUser()
    {
        var store = CreateStore(_contextA, currentUser: new DeferredPermissionGate.FixedCurrentUserService(
            DeferredPermissionGate.ClaimOnlyPrincipal(42)));
        var messageId = Guid.NewGuid();

        _contextA.Add(new InboxAlongsideEntity { Id = 3, Name = "pending" });
        await store.RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);

        var saved = await _contextB.Set<InboxAlongsideEntity>().AsNoTracking().SingleAsync(CancellationToken.None);
        saved.CreatedBy.Should().Be(42, "the co-pending change was made on behalf of the restored user");
    }

    [Fact]
    public async Task Record_StampsProcessedOnFromTheInjectedClock()
    {
        var fixedNow = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var store = CreateStore(_contextA, new FakeTimeProvider(fixedNow));
        var messageId = Guid.NewGuid();

        await store.RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);

        var row = await _contextB.Set<InboxMessage>().AsNoTracking().SingleAsync(m => m.MessageId == messageId);
        row.ProcessedOn.Should().Be(fixedNow.UtcDateTime, "the processed-on stamp is the injected clock's instant");
        row.Consumer.Should().Be(ConsumerA);
    }

    // -- The staging half: EfInboxRecorder --
    [Fact]
    public async Task Recorder_InsideTheMatchingConsume_StagesTheRowUnsaved_AndTheOwnSaveCommitsIt()
    {
        var recorder = CreateRecorder(_contextA);
        var messageId = Guid.NewGuid();

        using (InboxConsumeScope.Enter(messageId, ConsumerA))
        {
            recorder.Stage(messageId, "OrderPlaced", ConsumerA);
        }

        (await _contextB.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(
            0, "Stage only adds the row to the scope's unit of work; writing it is the handler's save");

        await _contextA.SaveChangesAsync(CancellationToken.None);

        (await _contextB.Set<InboxMessage>().SingleAsync(m => m.MessageId == messageId)).Consumer.Should().Be(ConsumerA);
    }

    [Fact]
    public void Recorder_OutsideABrokerConsume_StagesNothing()
    {
        // The in-process dispatcher runs the same handler classes; a row staged there would record
        // a message no broker delivery ever checks.
        var recorder = CreateRecorder(_contextA);

        recorder.Stage(Guid.NewGuid(), "OrderPlaced", ConsumerA);

        _contextA.ChangeTracker.Entries<InboxMessage>().Should().BeEmpty();
    }

    [Fact]
    public void Recorder_ForAnotherMessageOrHandlerThanTheConsume_StagesNothing()
    {
        // A handler can raise events whose handlers run nested inside it: their rows must not be
        // recorded under the outer consume.
        var recorder = CreateRecorder(_contextA);
        var messageId = Guid.NewGuid();

        using (InboxConsumeScope.Enter(messageId, ConsumerA))
        {
            recorder.Stage(Guid.NewGuid(), "OrderPlaced", ConsumerA);
            recorder.Stage(messageId, "OrderPlaced", ConsumerB);
        }

        _contextA.ChangeTracker.Entries<InboxMessage>().Should().BeEmpty();
    }

    [Fact]
    public async Task Recorder_Revoke_DeletesOnlyThatHandlersRow_AndOnlyInsideTheMatchingConsume()
    {
        var messageId = Guid.NewGuid();
        var store = CreateStore(_contextB);
        await store.RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);
        await store.RecordAsync(messageId, "OrderPlaced", ConsumerB, CancellationToken.None);
        var recorder = CreateRecorder(_contextA);

        // Outside a broker consume nothing is touched.
        await recorder.RevokeAsync(messageId, ConsumerA, CancellationToken.None);
        (await _contextB.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(2);

        using (InboxConsumeScope.Enter(messageId, ConsumerA))
        {
            await recorder.RevokeAsync(messageId, ConsumerA, CancellationToken.None);
        }

        (await _contextB.Set<InboxMessage>().AsNoTracking().Where(m => m.MessageId == messageId).Select(m => m.Consumer).ToListAsync())
            .Should().Equal([ConsumerB], "only the failed handler's row goes; the other handler stays recorded");
    }

    [Fact]
    public async Task Record_WhenTheStagedRowWasClearedForARetry_StillWritesTheRow()
    {
        // DbContextFactory.ResetForRetry clears every cached context before re-running the unit, so
        // a staged row can vanish without reaching the database; the consumer's record covers it.
        var messageId = Guid.NewGuid();
        using (InboxConsumeScope.Enter(messageId, ConsumerA))
        {
            CreateRecorder(_contextB).Stage(messageId, "OrderPlaced", ConsumerA);
        }

        _contextB.ChangeTracker.Clear();
        await CreateStore(_contextA).RecordAsync(messageId, "OrderPlaced", ConsumerA, CancellationToken.None);

        (await _contextB.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId)).Should().Be(1);
    }

    private static EfInboxStore CreateStore(
        ApplicationDbContext context,
        TimeProvider? timeProvider = null,
        MMCA.Common.Application.Interfaces.Infrastructure.Auth.ICurrentUserService? currentUser = null) =>
        new(
            FactoryFor(context),
            Resolver(),
            Options.Create(new OutboxSettings()),
            currentUser ?? new DeferredPermissionGate.FixedCurrentUserService(new System.Security.Claims.ClaimsPrincipal()),
            NullLogger<EfInboxStore>.Instance,
            timeProvider ?? TimeProvider.System);

    private static EfInboxRecorder CreateRecorder(ApplicationDbContext context) =>
        new(FactoryFor(context), Resolver(), Options.Create(new OutboxSettings()), TimeProvider.System);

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
            .Returns(DataSourceKey.Default(DataSource.Sqlite));
        return resolver.Object;
    }

    private InboxTestDbContext CreateContext(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<InboxTestDbContext>().UseSqlite(_connection);
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);

        return new InboxTestDbContext(
            builder.Options,
            _contextServices,
            Mock.Of<IEntityConfigurationAssemblyProvider>(
                p => p.GetConfigurationAssemblies() == Array.Empty<Assembly>()));
    }

    /// <summary>Counts the database commands a context issues (reads and writes alike).</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => _count;

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Runs <paramref name="interloper"/> once, inside the next save, just before it reaches the
    /// database: the instant a concurrent delivery would win the race (or, when it throws, a write
    /// failure that has nothing to do with the unique index).
    /// </summary>
    private sealed class RaceInterceptor(Func<Task> interloper) : SaveChangesInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_fired)
            {
                _fired = true;
                await interloper();
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// A test <see cref="ApplicationDbContext"/> that maps only <see cref="InboxMessage"/> (with the
    /// production unique index on (MessageId, Consumer)) so the model is SQLite-portable.
    /// </summary>
    private sealed class InboxTestDbContext(
        DbContextOptions options,
        IServiceProvider serviceProvider,
        IEntityConfigurationAssemblyProvider assemblyProvider)
        : ApplicationDbContext(options, serviceProvider, assemblyProvider, TestPhysicalDataSources.Sqlite())
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<InboxMessage>(entity =>
            {
                entity.ToTable("InboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.Property(e => e.Consumer).IsRequired().HasMaxLength(256).HasDefaultValue(string.Empty);
                entity.HasIndex(e => new { e.MessageId, e.Consumer }).IsUnique();
            });
            modelBuilder.Entity<InboxAlongsideEntity>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedNever();
                entity.Property(e => e.RowVersion).IsConcurrencyToken();
            });
        }
    }

    /// <summary>An auditable entity a handler leaves pending on the consume scope's context.</summary>
    public sealed class InboxAlongsideEntity : MMCA.Common.Domain.Entities.AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;
    }
}
