using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Messaging;

/// <summary>
/// Owner-routed publish on <see cref="BrokerEventBus"/> (gaps wave 2026-12-21, item 1): the pending
/// outbox row is written through the context of the owner's source, the processor wake is still owed
/// to the commit of the transaction that row is written in, and an owner the bus cannot write for
/// fails loudly. Built through <see cref="ActivatorUtilities"/> over a provider that also registers
/// the <see cref="IEntityDataSourceRegistry"/> double.
/// </summary>
public sealed class BrokerEventBusOwnerRoutingTests : IDisposable
{
    private readonly OwnerRoutingRelationalContext _configured = OwnerRoutingRelationalContext.Create();
    private readonly OwnerRoutingRelationalContext _owner = OwnerRoutingRelationalContext.Create();
    private readonly OwnerRoutingNonRelationalContext _nonRelational = OwnerRoutingNonRelationalContext.Create();
    private readonly Mock<IOutboxSignal> _signal = new();
    private readonly Mock<IDbContextFactory> _factory;
    private readonly List<ServiceProvider> _providers = [];

    public BrokerEventBusOwnerRoutingTests() =>
        _factory = OwnerRouting.Factory(_configured, _owner, _nonRelational);

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();

        _configured.Dispose();
        _owner.Dispose();
        _nonRelational.Dispose();
    }

    // -- Item 1: owner given, the pending row goes to the owner's source --
    [Fact]
    public async Task PublishForAsync_OneEvent_WritesThePendingRowToTheOwnersSourceAndSignals()
    {
        IEventBus bus = CreateBus();
        var published = new OwnerRoutedEvent();

        await bus.PublishForAsync<RoutedOwner>(published, TestContext.Current.CancellationToken);

        var row = (await OwnerRouting.OutboxRowsAsync(_owner)).Should().ContainSingle(
            "the event belongs with RoutedOwner, so its row is written to RoutedOwner's source").Which;
        row.ProcessedOn.Should().BeNull("broker mode leaves delivery to the outbox processor");
        row.Payload.Should().Contain(published.MessageId.ToString());
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty("the configured source is not the owner's");
        _signal.Verify(s => s.Signal(), Times.Once);
    }

    // -- Item 1 and 7: the collection overload --
    [Fact]
    public async Task PublishForAsync_SeveralEvents_WritesEveryRowToTheOwnersSourceAndSignalsOnce()
    {
        IEventBus bus = CreateBus();

        await bus.PublishForAsync<RoutedOwner>(
            [new OwnerRoutedEvent(), new OwnerRoutedEvent(), new OwnerRoutedEvent()],
            TestContext.Current.CancellationToken);

        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().HaveCount(3);
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty();
        _signal.Verify(s => s.Signal(), Times.Once, "one wake per batch, as on the owner-less path");
    }

    // -- Item 2: no owner, the configured source (green pin) --
    [Fact]
    public async Task PublishAsync_WithNoOwner_StillWritesToTheConfiguredSource()
    {
        var bus = CreateBus();

        await bus.PublishAsync(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().ContainSingle();
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty();
    }

    // -- Item 3: an owner the registry does not know: the bus throws, naming it --
    [Fact]
    public async Task PublishForAsync_OwnerTheRegistryDoesNotKnow_ThrowsNamingTheOwnerAndDoesNotSignal()
    {
        IEventBus bus = CreateBus();

        var act = () => bus.PublishForAsync<UnregisteredOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(UnregisteredOwner)}*");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty("an unknown owner must not fall back to the configured source");
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty();
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    [Fact]
    public async Task PublishForAsync_SeveralEvents_OwnerTheRegistryDoesNotKnow_ThrowsAndWritesNothing()
    {
        IEventBus bus = CreateBus();

        var act = () => bus.PublishForAsync<UnregisteredOwner>(
            [new OwnerRoutedEvent(), new OwnerRoutedEvent()],
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(UnregisteredOwner)}*");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty();
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    // -- Item 4: a non-relational owner source fails as a non-relational configured source does today --
    [Fact]
    public async Task PublishForAsync_OwnerOnANonRelationalSource_ThrowsAsTodayAndDoesNotSignal()
    {
        IEventBus bus = CreateBus();

        var act = () => bus.PublishForAsync<NonRelationalOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not support OutboxMessage*");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty(
            "the owner's source cannot hold the row, and writing it to another source would split the commit");
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    // -- Item 5 (twin of EventBusTransactionTests' owed wake): the wake waits for the OWNER's
    // transaction, and the row rolls back with it --
    [Fact]
    public async Task PublishForAsync_InsideTheOwnersOpenTransaction_OwesTheWakeAndRollsBackWithIt()
    {
        IEventBus bus = CreateBus();

        await using (var transaction = await _owner.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await bus.PublishForAsync<RoutedOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

            _signal.Verify(
                s => s.Signal(),
                Times.Never,
                "the row is not visible to the processor until the owner's transaction commits");
            (await OwnerRouting.OutboxRowsAsync(_owner)).Should().ContainSingle("the row is written inside the owner's transaction");

            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        _owner.ChangeTracker.Clear();
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty("the row rolls back with the owner's change");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty();
    }

    // -- Item 5 (origin capture) --
    [Fact]
    public async Task PublishForAsync_StampsTheScopesOriginOnTheOwnersRow()
    {
        var origin = new OutboxOrigin(42, "Manager", UserPermissions: null, "tenant-7", "correlation-1");
        _configured.OutboxOriginAccessor = () => origin;
        _owner.OutboxOriginAccessor = () => origin;
        IEventBus bus = CreateBus();

        await bus.PublishForAsync<RoutedOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        var row = (await OwnerRouting.OutboxRowsAsync(_owner)).Should().ContainSingle().Which;
        row.UserId.Should().Be(42);
        row.UserRoles.Should().Be("Manager");
        row.TenantId.Should().Be("tenant-7");
        row.CorrelationId.Should().Be("correlation-1");
    }

    // -- Item 8: the class overrides both default members --
    [Fact]
    public void BrokerEventBus_DeclaresBothPublishForAsyncOverloads()
    {
        var owners = OwnerRouting.SlotOwners(typeof(BrokerEventBus), typeof(IEventBus), nameof(IEventBus.PublishForAsync));

        owners.Should().HaveCount(2, "IEventBus declares two PublishForAsync overloads");
        owners.Should().AllSatisfy(owner => owner.Should().Be<BrokerEventBus>(
            "a default member that is not overridden ignores the owner and writes to the configured source"));
    }

    // -- Pin written after the code (follow-up round) --

    // 5d: the message names the bus, and the registry's exception is kept as the inner exception.
    [Fact]
    public async Task PublishForAsync_OwnerTheRegistryDoesNotKnow_NamesTheBusAndKeepsTheRegistrysException()
    {
        var bus = CreateBus();

        var act = () => bus.PublishForAsync<UnregisteredOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain(nameof(BrokerEventBus)).And.Contain(typeof(UnregisteredOwner).FullName!);
        thrown.InnerException.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().StartWith($"DataSource not defined for {typeof(UnregisteredOwner).FullName}");
    }

    private BrokerEventBus CreateBus()
    {
        var provider = new ServiceCollection()
            .AddSingleton(_factory.Object)
            .AddSingleton(_signal.Object)
            .AddSingleton<IDataSourceResolver>(new DefaultDataSourceResolver())
            .AddSingleton(Options.Create(new OutboxSettings { DataSource = DataSource.Sqlite, DatabaseName = "Configured" }))
            .AddSingleton<IEntityDataSourceRegistry>(OwnerRouting.Registry())
            .AddSingleton<FrameworkTableTargets>()
            .BuildServiceProvider();

        _providers.Add(provider);
        return ActivatorUtilities.CreateInstance<BrokerEventBus>(provider);
    }
}
