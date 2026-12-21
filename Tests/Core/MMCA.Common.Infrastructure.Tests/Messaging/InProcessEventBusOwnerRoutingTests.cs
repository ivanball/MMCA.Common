using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Messaging;

/// <summary>
/// Owner-routed publish on <see cref="InProcessEventBus"/> (gaps wave 2026-12-21, item 1): an event
/// that names the entity it belongs with has its outbox row written through the context of that
/// entity's source, not the configured one, and everything after the target is chosen (the lease,
/// the deferral until the owner's transaction commits, the origin capture, the settle) is unchanged.
/// The bus is built through <see cref="ActivatorUtilities"/> over a provider that also registers the
/// <see cref="IEntityDataSourceRegistry"/> double and <see cref="FrameworkTableTargets"/>, which the bus routes through.
/// </summary>
public sealed class InProcessEventBusOwnerRoutingTests : IDisposable
{
    private readonly OwnerRoutingRelationalContext _configured = OwnerRoutingRelationalContext.Create();
    private readonly OwnerRoutingRelationalContext _owner = OwnerRoutingRelationalContext.Create();
    private readonly OwnerRoutingNonRelationalContext _nonRelational = OwnerRoutingNonRelationalContext.Create();
    private readonly Mock<IDomainEventDispatcher> _dispatcher = new();
    private readonly Mock<IDbContextFactory> _factory;
    private readonly List<ServiceProvider> _providers = [];

    public InProcessEventBusOwnerRoutingTests() =>
        _factory = OwnerRouting.Factory(_configured, _owner, _nonRelational);

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();

        _configured.Dispose();
        _owner.Dispose();
        _nonRelational.Dispose();
    }

    // -- Item 1: owner given, the row goes to the owner's source --
    [Fact]
    public async Task PublishForAsync_OneEvent_WritesTheOutboxRowToTheOwnersSource()
    {
        IEventBus bus = CreateBus();
        var published = new OwnerRoutedEvent();

        await bus.PublishForAsync<RoutedOwner>(published, TestContext.Current.CancellationToken);

        var ownerRows = await OwnerRouting.OutboxRowsAsync(_owner);
        ownerRows.Should().ContainSingle("the event belongs with RoutedOwner, so its row is written to RoutedOwner's source")
            .Which.Payload.Should().Contain(published.MessageId.ToString());
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty("the configured source is not the owner's");
    }

    // -- Item 1 and 7: the collection overload --
    [Fact]
    public async Task PublishForAsync_SeveralEvents_WritesEveryRowToTheOwnersSource()
    {
        IEventBus bus = CreateBus();

        await bus.PublishForAsync<RoutedOwner>(
            [new OwnerRoutedEvent(), new OwnerRoutedEvent()],
            TestContext.Current.CancellationToken);

        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().HaveCount(2, "both events belong with RoutedOwner");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty();
    }

    // -- Item 2: no owner, the configured source, exactly as today (green pin) --
    [Fact]
    public async Task PublishAsync_WithNoOwner_StillWritesToTheConfiguredSource()
    {
        var bus = CreateBus();

        await bus.PublishAsync(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().ContainSingle("a call that names no owner keeps the configured source");
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty();
    }

    // -- Item 3: an owner the registry does not know is a programming error: the bus throws --
    [Fact]
    public async Task PublishForAsync_OwnerTheRegistryDoesNotKnow_ThrowsNamingTheOwnerAndWritesNothing()
    {
        IEventBus bus = CreateBus();

        var act = () => bus.PublishForAsync<UnregisteredOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(UnregisteredOwner)}*");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty("an unknown owner must not fall back to the configured source");
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty();
        _dispatcher.Verify(
            d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()),
            Times.Never);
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
    }

    // -- Item 4: a non-relational owner source behaves as a non-relational configured source does
    // today: the events are dispatched in process, with no row --
    [Fact]
    public async Task PublishForAsync_OwnerOnANonRelationalSource_DispatchesInProcessAndWritesNoRow()
    {
        IEventBus bus = CreateBus();
        var published = new OwnerRoutedEvent();

        await bus.PublishForAsync<NonRelationalOwner>(published, TestContext.Current.CancellationToken);

        _dispatcher.Verify(
            d => d.DispatchAsync(It.Is<IEnumerable<IDomainEvent>>(events => events.Contains(published)), It.IsAny<CancellationToken>()),
            Times.Once);
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty(
            "the owner's source has no outbox, so the bus takes the direct-dispatch branch instead of writing to another source");
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty();
    }

    // -- Item 5 (twin of EventBusTransactionTests' deferral and InProcessEventBusOutboxTests' lease):
    // the open transaction that counts is the OWNER's; the row is leased, written inside it, and
    // rolls back with it --
    [Fact]
    public async Task PublishForAsync_InsideTheOwnersOpenTransaction_DefersTheDispatchAndRollsBackWithIt()
    {
        IEventBus bus = CreateBus();

        await using (var transaction = await _owner.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await bus.PublishForAsync<RoutedOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

            _dispatcher.Verify(
                d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()),
                Times.Never,
                "the owner's transaction is still open, so no handler may run before it commits");
            (await OwnerRouting.OutboxRowsAsync(_owner)).Should().ContainSingle("the row is written inside the owner's transaction")
                .Which.LockedUntil.Should().NotBeNull("the row stays leased until the deferred dispatch settles it");

            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        _owner.ChangeTracker.Clear();
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty("the row rolls back with the owner's change");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty();
    }

    // -- Item 5 (origin capture): the row carries the scope's origin --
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

    // -- Item 5 (settle): outside a transaction a delivered event's row is settled where it was written --
    [Fact]
    public async Task PublishForAsync_OutsideATransaction_DispatchesAndSettlesTheOwnersRow()
    {
        IEventBus bus = CreateBus();
        var published = new OwnerRoutedEvent();

        await bus.PublishForAsync<RoutedOwner>(published, TestContext.Current.CancellationToken);

        _dispatcher.Verify(
            d => d.DispatchAsync(It.Is<IEnumerable<IDomainEvent>>(events => events.Contains(published)), It.IsAny<CancellationToken>()),
            Times.Once);
        var row = (await OwnerRouting.OutboxRowsAsync(_owner)).Should().ContainSingle().Which;
        row.ProcessedOn.Should().NotBeNull("the event was delivered, so its row in the owner's source is marked processed");
    }

    // -- Item 6: outbox OFF (the in-process default): dispatched in process, no row anywhere (green pin) --
    [Fact]
    public async Task PublishForAsync_WithTheOutboxOff_DispatchesInProcessAndWritesNoRow()
    {
        IEventBus bus = CreateBus(new MessageBusSettings { EnableOutbox = false });
        var first = new OwnerRoutedEvent();
        var second = new OwnerRoutedEvent();
        var third = new OwnerRoutedEvent();

        await bus.PublishForAsync<RoutedOwner>(first, TestContext.Current.CancellationToken);
        await bus.PublishForAsync<RoutedOwner>([second, third], TestContext.Current.CancellationToken);

        foreach (var published in new[] { first, second, third })
        {
            _dispatcher.Verify(
                d => d.DispatchAsync(It.Is<IEnumerable<IDomainEvent>>(events => events.Contains(published)), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty("with the outbox off there is no row to route");
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty();
    }

    // -- Item 8: the class overrides both default members --
    [Fact]
    public void InProcessEventBus_DeclaresBothPublishForAsyncOverloads()
    {
        var owners = OwnerRouting.SlotOwners(typeof(InProcessEventBus), typeof(IEventBus), nameof(IEventBus.PublishForAsync));

        owners.Should().HaveCount(2, "IEventBus declares two PublishForAsync overloads");
        owners.Should().AllSatisfy(owner => owner.Should().Be<InProcessEventBus>(
            "a default member that is not overridden ignores the owner and writes to the configured source"));
    }

    // -- Pins written after the code (follow-up round) --

    // 5a: with the outbox off an unknown owner is still a programming error.
    [Fact]
    public async Task PublishForAsync_WithTheOutboxOff_OwnerTheRegistryDoesNotKnow_ThrowsAndDispatchesNothing()
    {
        var bus = CreateBus(new MessageBusSettings { EnableOutbox = false });

        var act = () => bus.PublishForAsync<UnregisteredOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(UnregisteredOwner)}*");
        _dispatcher.Verify(
            d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        (await OwnerRouting.OutboxRowsAsync(_configured)).Should().BeEmpty();
        (await OwnerRouting.OutboxRowsAsync(_owner)).Should().BeEmpty();
    }

    // 5b: with the outbox off, the open-transaction check reads the OWNER's context: the owner has an
    // open transaction and the configured source has none, so the dispatch waits for the owner's
    // commit. The flush below is what DbContextFactory runs on each context after a commit.
    [Fact]
    public async Task PublishForAsync_WithTheOutboxOff_InsideTheOwnersOpenTransaction_DispatchesOnlyAfterTheOwnersCommit()
    {
        var bus = CreateBus(new MessageBusSettings { EnableOutbox = false });
        var published = new OwnerRoutedEvent();
        var ct = TestContext.Current.CancellationToken;

        await using (var transaction = await _owner.Database.BeginTransactionAsync(ct))
        {
            await bus.PublishForAsync<RoutedOwner>(published, ct);

            _dispatcher.Verify(
                d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()),
                Times.Never,
                "the owner's transaction is open, so the dispatch waits for its commit even though the configured source has none");

            await transaction.CommitAsync(ct);
        }

        await DomainEventSaveChangesInterceptor.FlushDeferredAsync(_configured, ct);
        _dispatcher.Verify(
            d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "nothing was deferred on the configured source");

        await DomainEventSaveChangesInterceptor.FlushDeferredAsync(_owner, ct);
        _dispatcher.Verify(
            d => d.DispatchAsync(It.Is<IEnumerable<IDomainEvent>>(events => events.Contains(published)), It.IsAny<CancellationToken>()),
            Times.Once,
            "the dispatch was deferred on the owner's context and runs after its commit");
    }

    // 5b: and is dropped when the owner's unit rolls back (driven through the real DbContextFactory,
    // whose rollback drops the deferred work).
    [Fact]
    public async Task PublishForAsync_WithTheOutboxOff_InsideTheOwnersUnitThatRollsBack_DispatchesNothing()
    {
        var physical = new Mock<IPhysicalDbContextFactory>();
        physical.Setup(f => f.Create(OwnerRouting.ConfiguredKey)).Returns(_configured);
        physical.Setup(f => f.Create(OwnerRouting.OwnerKey)).Returns(_owner);
        await using var factory = new DbContextFactory(
            physical.Object,
            OwnerRouting.Registry(),
            new DefaultDataSourceResolver(),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<ITenantContext>(),
            Options.Create(new TenancySettings()));
        factory.GetDbContext(OwnerRouting.OwnerKey);
        var bus = CreateBus(new MessageBusSettings { EnableOutbox = false }, factory);

        var result = await factory.ExecuteInTransactionAsync<Result>(
            async ct =>
            {
                await bus.PublishForAsync<RoutedOwner>(new OwnerRoutedEvent(), ct);
                return Result.Failure(Error.Validation("Invariant.Failed", "a later invariant failed"));
            },
            TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        _dispatcher.Verify(
            d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the owner's unit rolled back, so the deferred dispatch is dropped");
    }

    // 5d: the message names the bus, and the registry's exception is kept as the inner exception.
    [Fact]
    public async Task PublishForAsync_OwnerTheRegistryDoesNotKnow_NamesTheBusAndKeepsTheRegistrysException()
    {
        var bus = CreateBus();

        var act = () => bus.PublishForAsync<UnregisteredOwner>(new OwnerRoutedEvent(), TestContext.Current.CancellationToken);

        var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain(nameof(InProcessEventBus)).And.Contain(typeof(UnregisteredOwner).FullName!);
        thrown.InnerException.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().StartWith($"DataSource not defined for {typeof(UnregisteredOwner).FullName}");
    }

    private InProcessEventBus CreateBus(MessageBusSettings? messageBus = null, IDbContextFactory? factory = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(factory ?? _factory.Object)
            .AddSingleton(_dispatcher.Object)
            .AddSingleton<IDataSourceResolver>(new DefaultDataSourceResolver())
            .AddSingleton(Options.Create(new OutboxSettings { DataSource = DataSource.Sqlite, DatabaseName = "Configured" }))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ILogger<InProcessEventBus>>(NullLogger<InProcessEventBus>.Instance)
            .AddSingleton<IEntityDataSourceRegistry>(OwnerRouting.Registry())
            .AddSingleton<FrameworkTableTargets>();

        if (messageBus is not null)
            services.AddSingleton(Options.Create(messageBus));

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return ActivatorUtilities.CreateInstance<InProcessEventBus>(provider);
    }
}
