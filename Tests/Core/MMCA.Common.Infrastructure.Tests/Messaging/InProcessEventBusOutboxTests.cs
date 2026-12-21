using System.Reflection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Messaging;

/// <summary>
/// Tests for the outbox-supported path in <see cref="InProcessEventBus"/>,
/// complementing InProcessEventBusTests which covers the non-outbox path.
/// </summary>
public sealed class InProcessEventBusOutboxTests : IDisposable
{
    private readonly Mock<IDbContextFactory> _mockDbContextFactory = new();
    private readonly Mock<IDomainEventDispatcher> _mockDispatcher = new();
    private readonly Mock<IDataSourceResolver> _mockResolver = new();
    private readonly OutboxSettings _outboxSettings = new() { DataSource = DataSource.SQLServer };
    private readonly RecordingLogger<InProcessEventBus> _logger = new();
    private readonly TestOutboxContext _testContext;
    private readonly InProcessEventBus _sut;

    /// <summary>Every keyed event the dispatcher was handed, in order, failed ones included.</summary>
    private readonly List<string> _dispatched = [];

    public InProcessEventBusOutboxTests()
    {
        _testContext = TestOutboxContext.Create();
        _mockDbContextFactory
            .Setup(x => x.GetDbContext(It.IsAny<DataSourceKey>()))
            .Returns(_testContext);
        _mockResolver
            .Setup(x => x.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));

        _sut = CreateBus();
    }

    public void Dispose() => _testContext.Dispose();

    // ── Outbox-supported path: persists to outbox, dispatches, marks processed ──
    [Fact]
    public async Task PublishAsync_WithOutboxSupport_PersistsToOutboxAndDispatches()
    {
        var integrationEvent = new TestIntegrationEvent { DateOccurred = DateTime.UtcNow };

        _mockDispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.PublishAsync(integrationEvent, CancellationToken.None);

        // Verify dispatcher was called
        _mockDispatcher.Verify(
            x => x.DispatchAsync(
                It.Is<IEnumerable<IDomainEvent>>(events => events.Contains(integrationEvent)),
                CancellationToken.None),
            Times.Once);

        // Verify outbox message was persisted and marked as processed
        List<OutboxMessage> messages = await _testContext.Set<OutboxMessage>().ToListAsync();
        messages.Should().ContainSingle();
        messages[0].ProcessedOn.Should().NotBeNull("event was dispatched successfully so outbox entry should be marked processed");
        messages[0].EventType.Should().Contain(nameof(TestIntegrationEvent));
    }

    // ── Outbox-supported path: batch dispatches all events ──
    [Fact]
    public async Task PublishBatch_WithOutboxSupport_PersistsEachToOutbox()
    {
        var event1 = new TestIntegrationEvent { DateOccurred = DateTime.UtcNow };
        var event2 = new TestIntegrationEvent { DateOccurred = DateTime.UtcNow };

        _mockDispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.PublishAsync([event1, event2], CancellationToken.None);

        List<OutboxMessage> messages = await _testContext.Set<OutboxMessage>().ToListAsync();
        messages.Should().HaveCount(2);
        messages.Should().AllSatisfy(m => m.ProcessedOn.Should().NotBeNull());
    }

    // ── Outbox disabled: the direct-dispatch branch, no rows, no save ──
    // This is the small-application floor: an in-process host pays for no outbox table, no
    // processor and no cleanup service, and the event still reaches its handlers synchronously.
    [Fact]
    public async Task PublishAsync_WithOutboxDisabled_DispatchesDirectlyAndWritesNoRows()
    {
        var sut = CreateBus(new MessageBusSettings { EnableOutbox = false });
        var integrationEvent = new TestIntegrationEvent { DateOccurred = DateTime.UtcNow };

        await sut.PublishAsync(integrationEvent, CancellationToken.None);

        _mockDispatcher.Verify(
            x => x.DispatchAsync(
                It.Is<IEnumerable<IDomainEvent>>(events => events.Contains(integrationEvent)),
                CancellationToken.None),
            Times.Once);
        List<OutboxMessage> messages = await _testContext.Set<OutboxMessage>().ToListAsync();
        messages.Should().BeEmpty("with the outbox off there is no processor to drain a row, so writing one only costs a round trip");
    }

    // ── Unset options keep the outbox path ──
    // The constructor parameter is optional so an existing host (and every direct construction in a
    // test) keeps the previous behaviour: the opt-out is only ever taken because configuration said so.
    [Fact]
    public async Task PublishAsync_WithNoMessageBusOptions_KeepsWritingOutboxRows()
    {
        var integrationEvent = new TestIntegrationEvent { DateOccurred = DateTime.UtcNow };

        await _sut.PublishAsync(integrationEvent, CancellationToken.None);

        List<OutboxMessage> messages = await _testContext.Set<OutboxMessage>().ToListAsync();
        messages.Should().ContainSingle();
    }

    // -- Per-event dispatch (the G4-2 shape, shared with the save interceptor) --
    // One call per event: a failing event no longer leaves the events before it unprocessed (so the
    // outbox processor ran their handlers a second time) nor stops the unrelated events after it.
    [Fact]
    public async Task PublishBatch_MiddleEventFails_DifferentKeys_TheOthersAreFinalizedAndOnlyTheFailedOneIsRetried()
    {
        DispatchRecordingAndFailing();

        var act = () => _sut.PublishAsync(
            [new KeyedIntegrationEvent("E1", "order-1"), new KeyedIntegrationEvent("E2", "order-2", Fails: true), new KeyedIntegrationEvent("E3", "order-3")],
            CancellationToken.None);

        await act.Should().NotThrowAsync(
            "the rows are committed, so the failed event is still delivered: the outbox processor retries it");
        var rows = await RowsByDataAsync();
        rows["E1"].ProcessedOn.Should().NotBeNull(
            "E1 succeeded; leaving it unprocessed made the outbox processor run its handlers a second time");
        rows["E3"].ProcessedOn.Should().NotBeNull("E3 does not share a key with the failed event, so nothing holds it back");
        rows["E2"].ProcessedOn.Should().BeNull("the failed event is the one the outbox processor retries");
        rows["E2"].LockedUntil.Should().BeNull("its lease is released so the processor can retry it promptly");
        _dispatched.Should().Equal(["E1", "E2", "E3"], "every event is attempted once, in publish order");
    }

    [Fact]
    public async Task PublishBatch_EventFails_ALaterEventWithTheSameKeyWaits_ButOtherKeysAndUnkeyedEventsProceed()
    {
        DispatchRecordingAndFailing();

        await _sut.PublishAsync(
            [
                new KeyedIntegrationEvent("E1", "order-1"),
                new KeyedIntegrationEvent("E2", "order-1", Fails: true),
                new KeyedIntegrationEvent("E3", "order-1"),
                new KeyedIntegrationEvent("E4", "order-2"),
                new KeyedIntegrationEvent("E5", Key: null),
            ],
            CancellationToken.None);

        var rows = await RowsByDataAsync();
        rows["E1"].ProcessedOn.Should().NotBeNull("it ran before the failure in its key and succeeded");
        rows["E2"].ProcessedOn.Should().BeNull();
        rows["E3"].ProcessedOn.Should().BeNull(
            "running E3 ahead of the retried E2 would deliver key order-1 out of order");
        rows["E3"].LockedUntil.Should().BeNull("the held-back event is released to the processor with its predecessor");
        rows["E4"].ProcessedOn.Should().NotBeNull("the stop is per key, not for the whole batch");
        rows["E5"].ProcessedOn.Should().NotBeNull("an unkeyed event has no order to protect");
        _dispatched.Should().Equal(["E1", "E2", "E4", "E5"], "E3 is never dispatched in-process");
    }

    [Fact]
    public async Task PublishBatch_RowsAreLeasedWhileTheirEventDispatches()
    {
        DateTime? leasedUntil = null;
        _mockDispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                leasedUntil = _testContext.Set<OutboxMessage>().AsNoTracking().Single().LockedUntil;
                return Task.CompletedTask;
            });

        await _sut.PublishAsync([new KeyedIntegrationEvent("E1", "order-1")], CancellationToken.None);

        leasedUntil.Should().NotBeNull(
            "an unleased row is visible to every replica's processor while the in-process dispatch runs, so it could be delivered twice");
    }

    [Fact]
    public async Task PublishBatch_CancelledMidBatch_HandsEveryRowBackWithoutThrowing()
    {
        using var cts = new CancellationTokenSource();
        _mockDispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<IDomainEvent>, CancellationToken>(async (events, token) =>
            {
                foreach (var domainEvent in events.Cast<KeyedIntegrationEvent>())
                {
                    _dispatched.Add(domainEvent.Data);
                    if (domainEvent.Fails)
                    {
                        await cts.CancelAsync();
                        token.ThrowIfCancellationRequested();
                    }
                }
            });

        var act = () => _sut.PublishAsync(
            [new KeyedIntegrationEvent("E1", "order-1"), new KeyedIntegrationEvent("E2", "order-2", Fails: true), new KeyedIntegrationEvent("E3", "order-3")],
            cts.Token);

        await act.Should().NotThrowAsync("the rows committed before the cancellation, so the publish itself is durable");
        var rows = await RowsByDataAsync();
        rows.Values.Should().AllSatisfy(r =>
        {
            r.ProcessedOn.Should().BeNull("no outcome was recorded, so every row goes back to the processor");
            r.LockedUntil.Should().BeNull("the lease is released even though the caller's token is cancelled");
        });
        _dispatched.Should().Equal(["E1", "E2"], "a cancellation stops the batch; it is not a per-event failure");
    }

    [Fact]
    public async Task PublishBatch_WithOutboxDisabled_AFailingEventIsLoggedAndTheNextStillDispatches()
    {
        DispatchRecordingAndFailing();
        var sut = CreateBus(new MessageBusSettings { EnableOutbox = false });

        var act = () => sut.PublishAsync(
            [new KeyedIntegrationEvent("E1", "order-1"), new KeyedIntegrationEvent("E2", "order-2", Fails: true), new KeyedIntegrationEvent("E3", "order-3")],
            CancellationToken.None);

        await act.Should().NotThrowAsync("with no row behind the batch nothing retries, so one failure must not take the rest down");
        _dispatched.Should().Equal(["E1", "E2", "E3"], "E3 is still dispatched after E2 fails");
        var error = _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which;
        error.Message.Should().Contain(nameof(KeyedIntegrationEvent));
        error.Exception.Should().BeOfType<InvalidOperationException>();
        (await _testContext.Set<OutboxMessage>().ToListAsync()).Should().BeEmpty();
    }

    private InProcessEventBus CreateBus(MessageBusSettings? messageBusSettings = null) =>
        new(
            _mockDbContextFactory.Object,
            _mockDispatcher.Object,
            new FrameworkTableTargets(new EmptyEntityDataSourceRegistry(), _mockResolver.Object),
            Options.Create(_outboxSettings),
            TimeProvider.System,
            _logger,
            messageBusSettings is null ? null : Options.Create(messageBusSettings));

    /// <summary>Records each keyed event handed to the dispatcher and fails the ones flagged to fail.</summary>
    private void DispatchRecordingAndFailing() =>
        _mockDispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<IDomainEvent>, CancellationToken>((events, _) =>
            {
                foreach (var domainEvent in events.Cast<KeyedIntegrationEvent>())
                {
                    _dispatched.Add(domainEvent.Data);
                    if (domainEvent.Fails)
                        return Task.FromException(new InvalidOperationException($"handler failed for {domainEvent.Data}"));
                }

                return Task.CompletedTask;
            });

    private async Task<Dictionary<string, OutboxMessage>> RowsByDataAsync()
    {
        var rows = await _testContext.Set<OutboxMessage>().AsNoTracking().ToListAsync();
        return rows.ToDictionary(r => ((KeyedIntegrationEvent)r.DeserializeEvent()!).Data, StringComparer.Ordinal);
    }

    public sealed class TestIntegrationEvent : IIntegrationEvent
    {
        public DateTime DateOccurred { get; init; }

        public Guid MessageId { get; init; } = Guid.NewGuid();
    }

    /// <summary>An integration event, optionally keyed, optionally failing its dispatch.</summary>
    /// <param name="Data">The event's label.</param>
    /// <param name="Key">The ordering key, or null for an unordered event.</param>
    /// <param name="Fails">Whether the dispatcher throws for this event.</param>
    public sealed record KeyedIntegrationEvent(string Data, string? Key, bool Fails = false) : IIntegrationEvent, IHasOrderingKey
    {
        public DateTime DateOccurred { get; init; } = DateTime.UtcNow;

        public Guid MessageId { get; init; } = Guid.NewGuid();

        public string? OrderingKey => Key;
    }

    /// <summary>
    /// A test <see cref="ApplicationDbContext"/> subclass with outbox support enabled,
    /// used to test the outbox-persisting path of <see cref="InProcessEventBus"/>.
    /// </summary>
    private sealed class TestOutboxContext : ApplicationDbContext
    {
        private TestOutboxContext(DbContextOptions<TestOutboxContext> options, IServiceProvider serviceProvider)
            : base(options, serviceProvider, new NullAssemblyProvider(), TestPhysicalDataSources.Sqlite())
        {
        }

        public static TestOutboxContext Create()
        {
            var services = new ServiceCollection();
            services.AddSingleton<AuditSaveChangesInterceptor>(_ =>
                new AuditSaveChangesInterceptor(TimeProvider.System));
            services.AddSingleton<DomainEventSaveChangesInterceptor>(_ =>
            {
                var dispatcher = new Mock<IDomainEventDispatcher>();
                var logger = new Mock<Microsoft.Extensions.Logging.ILogger<DomainEventSaveChangesInterceptor>>();
                var outboxSignal = new Mock<MMCA.Common.Infrastructure.Persistence.Outbox.Processing.IOutboxSignal>();
                return new DomainEventSaveChangesInterceptor(dispatcher.Object, logger.Object, outboxSignal.Object, timeProvider: TimeProvider.System);
            });
            services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
            IServiceProvider sp = services.BuildServiceProvider();

            var options = new DbContextOptionsBuilder<TestOutboxContext>()
                .UseSqlite("DataSource=:memory:")
                .Options;

            var context = new TestOutboxContext(options, sp);
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<OutboxMessage>(entity =>
            {
                entity.ToTable("OutboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.Property(e => e.Payload).IsRequired();
                entity.Property(e => e.LastError).HasMaxLength(4000);
            });
    }

    private sealed class NullAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [];
    }
}
