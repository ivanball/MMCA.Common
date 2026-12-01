using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Services.Events;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using Moq;
using static MMCA.Common.Infrastructure.Tests.Persistence.Interceptors.DomainEventSaveChangesInterceptorOutboxRoutingTests;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Interceptors;

/// <summary>
/// Handler-presence tests for <see cref="DomainEventSaveChangesInterceptor"/> over the real
/// <see cref="DomainEventDispatcher"/>: a local event with no <see cref="IDomainEventHandler{T}"/>
/// registered for its exact type in this container gets no outbox row and no dispatch, a handled
/// local event keeps its row, and integration events keep their rows whatever is registered.
/// </summary>
public sealed class DomainEventSaveChangesInterceptorHandlerPresenceTests : IDisposable
{
    private readonly RecordingLocalHandler _handler = new();
    private readonly OutboxRoutingTestDbContext _dbContext;

    public DomainEventSaveChangesInterceptorHandlerPresenceTests()
    {
        // The handler container holds exactly one domain handler, for TestLocalEvent. Every other
        // event type below has none (a handler from another module would sit in this same container).
        var handlerServices = new ServiceCollection();
        handlerServices.AddSingleton<IDomainEventHandler<TestLocalEvent>>(_handler);
        var dispatcher = new DomainEventDispatcher(
            handlerServices.BuildServiceProvider(), NullLogger<DomainEventDispatcher>.Instance);

        var interceptor = new DomainEventSaveChangesInterceptor(
            dispatcher,
            NullLogger<DomainEventSaveChangesInterceptor>.Instance,
            Mock.Of<IOutboxSignal>(), timeProvider: TimeProvider.System);
        _dbContext = OutboxRoutingTestDbContext.Create(interceptor);
    }

    public void Dispose() => _dbContext.Dispose();

    private Task<List<OutboxMessage>> GetOutboxRowsAsync() =>
        _dbContext.Set<OutboxMessage>().AsNoTracking().ToListAsync();

    [Fact]
    public async Task SaveChangesAsync_UnhandledLocalEvent_WritesNoRowAndClearsTheEvent()
    {
        var entity = new TestAggregate { Id = 1, Name = "Test" };
        entity.AddDomainEvent(new UnhandledLocalEvent());
        _dbContext.TestAggregates.Add(entity);

        await _dbContext.SaveChangesAsync();

        (await GetOutboxRowsAsync()).Should().BeEmpty(
            "a local event nothing in this host handles would only be written, dispatched to nothing and marked processed");
        entity.DomainEvents.Should().BeEmpty("the captured event is still consumed");
    }

    [Fact]
    public async Task SaveChangesAsync_HandledLocalEvent_WritesAProcessedRowAndDispatches()
    {
        var entity = new TestAggregate { Id = 1, Name = "Test" };
        entity.AddDomainEvent(new TestLocalEvent("handled"));
        _dbContext.TestAggregates.Add(entity);

        await _dbContext.SaveChangesAsync();

        (await GetOutboxRowsAsync()).Should().ContainSingle().Which.ProcessedOn.Should().NotBeNull();
        _handler.Handled.Should().ContainSingle().Which.Data.Should().Be("handled");
    }

    [Fact]
    public async Task SaveChangesAsync_MixedLocalEvents_PersistsOnlyTheHandledOne()
    {
        var entity = new TestAggregate { Id = 1, Name = "Test" };
        entity.AddDomainEvent(new UnhandledLocalEvent());
        entity.AddDomainEvent(new TestLocalEvent("handled"));
        entity.AddDomainEvent(new UnhandledLocalEvent());
        _dbContext.TestAggregates.Add(entity);

        await _dbContext.SaveChangesAsync();

        var rows = await GetOutboxRowsAsync();
        rows.Should().ContainSingle().Which.EventType.Should().Contain(nameof(TestLocalEvent));
        rows[0].ProcessedOn.Should().NotBeNull("the handled event's row still pairs with its own dispatch");
        _handler.Handled.Should().ContainSingle();
        entity.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveChangesAsync_IntegrationEventWithNoHandlerHere_StillWritesAnUnprocessedRow()
    {
        var entity = new TestAggregate { Id = 1, Name = "Test" };
        entity.AddDomainEvent(new TestIntegrationEvent());
        _dbContext.TestAggregates.Add(entity);

        await _dbContext.SaveChangesAsync();

        (await GetOutboxRowsAsync()).Should().ContainSingle().Which.ProcessedOn.Should().BeNull(
            "integration events are delivered by the transport, so local handler presence never decides their row");
    }

    [Fact]
    public void SaveChanges_Sync_SkipsTheUnhandledLocalEventAndKeepsTheHandledOne()
    {
        var entity = new TestAggregate { Id = 1, Name = "Test" };
        entity.AddDomainEvent(new UnhandledLocalEvent());
        entity.AddDomainEvent(new TestLocalEvent("sync"));
        _dbContext.TestAggregates.Add(entity);

        _dbContext.SaveChanges();

        var rows = _dbContext.Set<OutboxMessage>().AsNoTracking().ToList();
        rows.Should().ContainSingle().Which.EventType.Should().Contain(nameof(TestLocalEvent));
        rows[0].ProcessedOn.Should().BeNull("the sync path leaves delivery to the outbox processor");
        entity.DomainEvents.Should().BeEmpty();
    }

    public sealed record UnhandledLocalEvent : BaseDomainEvent;

    private sealed class RecordingLocalHandler : IDomainEventHandler<TestLocalEvent>
    {
        public List<TestLocalEvent> Handled { get; } = [];

        public Task HandleAsync(TestLocalEvent domainEvent, CancellationToken cancellationToken = default)
        {
            Handled.Add(domainEvent);
            return Task.CompletedTask;
        }
    }
}
