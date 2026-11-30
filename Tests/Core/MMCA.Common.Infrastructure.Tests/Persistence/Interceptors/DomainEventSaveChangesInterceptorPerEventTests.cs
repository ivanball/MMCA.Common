using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using Moq;
using static MMCA.Common.Infrastructure.Tests.Persistence.Interceptors.DomainEventSaveChangesInterceptorOutboxRoutingTests;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Interceptors;

/// <summary>
/// G4-2: the in-process fast path finalizes each local event on its own outcome. One failing event
/// no longer leaves the events before it unprocessed (so the outbox processor ran their handlers a
/// second time) nor holds back the unrelated events after it; only a later event sharing the failed
/// event's <see cref="IHasOrderingKey.OrderingKey"/> waits, so a key is still delivered in order.
/// </summary>
public sealed class DomainEventSaveChangesInterceptorPerEventTests : IDisposable
{
    private readonly Mock<IDomainEventDispatcher> _mockDispatcher = new();
    private readonly OutboxRoutingTestDbContext _dbContext;

    /// <summary>Every event the dispatcher was handed, in order, failed ones included.</summary>
    private readonly List<string> _dispatched = [];

    public DomainEventSaveChangesInterceptorPerEventTests()
    {
        _mockDispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<IDomainEvent>, CancellationToken>((events, _) =>
            {
                foreach (var domainEvent in events.Cast<KeyedLocalEvent>())
                {
                    _dispatched.Add(domainEvent.Data);
                    if (domainEvent.Fails)
                        return Task.FromException(new InvalidOperationException($"handler failed for {domainEvent.Data}"));
                }

                return Task.CompletedTask;
            });

        var interceptor = new DomainEventSaveChangesInterceptor(
            _mockDispatcher.Object,
            NullLogger<DomainEventSaveChangesInterceptor>.Instance,
            Mock.Of<IOutboxSignal>(),
            timeProvider: TimeProvider.System);
        _dbContext = OutboxRoutingTestDbContext.Create(interceptor);
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task MiddleEventFails_DifferentKeys_TheOthersAreFinalizedAndOnlyTheFailedOneIsRetried()
    {
        await SaveAsync(
            new KeyedLocalEvent("E1", "order-1"),
            new KeyedLocalEvent("E2", "order-2", Fails: true),
            new KeyedLocalEvent("E3", "order-3"));

        var rows = await RowsByDataAsync();
        rows["E1"].ProcessedOn.Should().NotBeNull(
            "E1 succeeded; leaving it unprocessed made the outbox processor run its handlers a second time");
        rows["E3"].ProcessedOn.Should().NotBeNull("E3 does not share a key with the failed event, so nothing holds it back");
        rows["E2"].ProcessedOn.Should().BeNull("the failed event is the one the outbox processor retries");
        rows["E2"].LockedUntil.Should().BeNull("its lease is released so the processor can retry it promptly");
        _dispatched.Should().Equal(["E1", "E2", "E3"], "every event is attempted once, in raise order");
    }

    [Fact]
    public async Task EventFails_ALaterEventWithTheSameKeyWaits_ButOtherKeysAndUnkeyedEventsProceed()
    {
        await SaveAsync(
            new KeyedLocalEvent("E1", "order-1"),
            new KeyedLocalEvent("E2", "order-1", Fails: true),
            new KeyedLocalEvent("E3", "order-1"),
            new KeyedLocalEvent("E4", "order-2"),
            new KeyedLocalEvent("E5", Key: null));

        var rows = await RowsByDataAsync();
        rows["E1"].ProcessedOn.Should().NotBeNull("it ran before the failure in its key and succeeded");
        rows["E2"].ProcessedOn.Should().BeNull();
        rows["E3"].ProcessedOn.Should().BeNull(
            "running E3 ahead of the retried E2 would deliver key order-1 out of order");
        rows["E3"].LockedUntil.Should().BeNull("the held-back event is released to the processor with its predecessor");
        rows["E4"].ProcessedOn.Should().NotBeNull("the stop is per key, not for the whole save");
        rows["E5"].ProcessedOn.Should().NotBeNull("an unkeyed event has no order to protect");
        _dispatched.Should().Equal(["E1", "E2", "E4", "E5"], "E3 is never dispatched in-process");
    }

    private async Task SaveAsync(params KeyedLocalEvent[] events)
    {
        var entity = new TestAggregate { Id = 1, Name = "Test" };
        foreach (var domainEvent in events)
            entity.AddDomainEvent(domainEvent);

        _dbContext.TestAggregates.Add(entity);
        await _dbContext.SaveChangesAsync();
    }

    private async Task<Dictionary<string, OutboxMessage>> RowsByDataAsync()
    {
        var rows = await _dbContext.Set<OutboxMessage>().AsNoTracking().ToListAsync();
        return rows.ToDictionary(r => ((KeyedLocalEvent)r.DeserializeEvent()!).Data, StringComparer.Ordinal);
    }

    /// <summary>A local (non-integration) event, optionally keyed, optionally failing its dispatch.</summary>
    /// <param name="Data">The event's label.</param>
    /// <param name="Key">The ordering key, or null for an unordered event.</param>
    /// <param name="Fails">Whether the dispatcher throws for this event.</param>
    public sealed record KeyedLocalEvent(string Data, string? Key, bool Fails = false) : BaseDomainEvent, IHasOrderingKey
    {
        public string? OrderingKey => Key;
    }
}
