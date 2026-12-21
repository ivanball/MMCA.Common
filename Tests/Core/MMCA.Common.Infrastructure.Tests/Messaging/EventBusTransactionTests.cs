using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;
using static MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.DbContextFactoryTransactionTests;

namespace MMCA.Common.Infrastructure.Tests.Messaging;

/// <summary>
/// M1 (EVT-2 + EVT-104): an integration event published through <see cref="IEventBus"/> inside an
/// open unit-of-work transaction (an <c>ITransactional</c> command) reaches its in-process handlers
/// only after the commit, and never when the unit rolls back, on BOTH branches of
/// <see cref="InProcessEventBus"/> (outbox-backed and direct dispatch), exactly as the save
/// interceptor defers a transactional save's events. <see cref="BrokerEventBus"/> likewise owes its
/// processor wake to the commit. Driven through the real <see cref="DbContextFactory"/> over a real
/// SQLite transaction, so the deferral is flushed and dropped by the same factory code production
/// runs.
/// </summary>
public sealed class EventBusTransactionTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly Mock<IDomainEventDispatcher> _dispatcher = new();
    private readonly TransactionTestDbContext _dbContext;
    private readonly DbContextFactory _factory;

    /// <summary>Whether a transaction was open on the context when the dispatcher ran, per call.</summary>
    private readonly List<bool> _transactionOpenAtDispatch = [];

    public EventBusTransactionTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _dbContext = TransactionTestDbContext.Create(_connection, Mock.Of<IDomainEventDispatcher>());

        var physicalFactory = new Mock<IPhysicalDbContextFactory>();
        physicalFactory.Setup(f => f.Create(It.IsAny<DataSourceKey>())).Returns(_dbContext);

        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);

        _factory = new DbContextFactory(
            physicalFactory.Object,
            registry.Object,
            new DefaultDataSourceResolver(),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<ITenantContext>(),
            Options.Create(new TenancySettings()));

        _dispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _transactionOpenAtDispatch.Add(_dbContext.Database.CurrentTransaction is not null))
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _dbContext.Dispose();
        _connection.Dispose();
    }

    public sealed record TransactionalEvent : BaseIntegrationEvent;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InProcessBus_PublishInsideACommittingTransaction_DispatchesOnlyAfterTheCommit(bool outboxEnabled)
    {
        var bus = CreateInProcessBus(outboxEnabled);
        var dispatchedDuringTheUnit = true;

        var result = await _factory.ExecuteInTransactionAsync<Result>(async ct =>
        {
            _factory.GetDbContext(DataSourceKey.Default(DataSource.SQLServer));
            await bus.PublishAsync(new TransactionalEvent(), ct);
            dispatchedDuringTheUnit = _transactionOpenAtDispatch.Count > 0;
            return Result.Success();
        });

        result.IsSuccess.Should().BeTrue();
        dispatchedDuringTheUnit.Should().BeFalse("a handler must not act on state that could still roll back");
        _transactionOpenAtDispatch.Should().ContainSingle("the event is dispatched once")
            .Which.Should().BeFalse("the dispatch runs after the commit");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InProcessBus_PublishInsideATransactionThatRollsBack_RunsNoHandler(bool outboxEnabled)
    {
        var bus = CreateInProcessBus(outboxEnabled);

        var result = await _factory.ExecuteInTransactionAsync<Result>(async ct =>
        {
            _factory.GetDbContext(DataSourceKey.Default(DataSource.SQLServer));
            await bus.PublishAsync(new TransactionalEvent(), ct);
            return Result.Failure(Error.Validation("Invariant.Failed", "a later invariant failed"));
        });

        result.IsFailure.Should().BeTrue();
        _transactionOpenAtDispatch.Should().BeEmpty("the cause never committed, so no handler may see its event");
        (await _dbContext.Set<OutboxMessage>().AsNoTracking().CountAsync())
            .Should().Be(0, "the outbox row (when one is written) rolls back with the unit");
    }

    [Fact]
    public async Task InProcessBus_OutboxBacked_PublishInsideATransaction_SettlesTheRowAfterTheCommit()
    {
        var bus = CreateInProcessBus(outboxEnabled: true);

        await _factory.ExecuteInTransactionAsync<Result>(async ct =>
        {
            _factory.GetDbContext(DataSourceKey.Default(DataSource.SQLServer));
            await bus.PublishAsync(new TransactionalEvent(), ct);
            return Result.Success();
        });

        var row = await _dbContext.Set<OutboxMessage>().AsNoTracking().SingleAsync();
        row.ProcessedOn.Should().NotBeNull("the deferred dispatch delivered the event, so its committed row is settled");
    }

    [Fact]
    public async Task InProcessBus_PublishOutsideATransaction_StillDispatchesImmediately()
    {
        var bus = CreateInProcessBus(outboxEnabled: false);

        await bus.PublishAsync(new TransactionalEvent(), CancellationToken.None);

        _transactionOpenAtDispatch.Should().ContainSingle().Which.Should().BeFalse();
    }

    [Fact]
    public async Task BrokerBus_PublishInsideACommittingTransaction_WakesTheProcessorOnlyAfterTheCommit()
    {
        var signal = new Mock<IOutboxSignal>();
        var transactionOpenAtSignal = new List<bool>();
        signal.Setup(s => s.Signal()).Callback(() => transactionOpenAtSignal.Add(_dbContext.Database.CurrentTransaction is not null));
        var bus = CreateBrokerBus(signal.Object);
        var signalledDuringTheUnit = true;

        await _factory.ExecuteInTransactionAsync<Result>(async ct =>
        {
            _factory.GetDbContext(DataSourceKey.Default(DataSource.SQLServer));
            await bus.PublishAsync(new TransactionalEvent(), ct);
            signalledDuringTheUnit = transactionOpenAtSignal.Count > 0;
            return Result.Success();
        });

        signalledDuringTheUnit.Should().BeFalse("before the commit the processor cannot see the row it is woken for");
        transactionOpenAtSignal.Should().ContainSingle().Which.Should().BeFalse();
        (await _dbContext.Set<OutboxMessage>().AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task BrokerBus_PublishInsideATransactionThatRollsBack_DoesNotWakeTheProcessor()
    {
        var signal = new Mock<IOutboxSignal>();
        var bus = CreateBrokerBus(signal.Object);

        await _factory.ExecuteInTransactionAsync<Result>(async ct =>
        {
            _factory.GetDbContext(DataSourceKey.Default(DataSource.SQLServer));
            await bus.PublishAsync(new TransactionalEvent(), ct);
            return Result.Failure(Error.Validation("Invariant.Failed", "a later invariant failed"));
        });

        signal.Verify(s => s.Signal(), Times.Never, "the row rolled back, so there is nothing to publish");
    }

    private InProcessEventBus CreateInProcessBus(bool outboxEnabled) => new(
        _factory,
        _dispatcher.Object,
        new FrameworkTableTargets(new EmptyEntityDataSourceRegistry(), new DefaultDataSourceResolver()),
        Options.Create(new OutboxSettings()),
        TimeProvider.System,
        NullLogger<InProcessEventBus>.Instance,
        Options.Create(new MessageBusSettings { EnableOutbox = outboxEnabled }));

    private BrokerEventBus CreateBrokerBus(IOutboxSignal signal) => new(
        _factory,
        signal,
        new FrameworkTableTargets(new EmptyEntityDataSourceRegistry(), new DefaultDataSourceResolver()),
        Options.Create(new OutboxSettings()));
}
