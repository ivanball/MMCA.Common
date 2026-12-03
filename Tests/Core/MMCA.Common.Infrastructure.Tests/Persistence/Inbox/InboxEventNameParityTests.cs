using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Inbox;

/// <summary>
/// EVT-6: the inbox event-name rule is written twice, once in Application
/// (<c>InboxConsumer.EventNameOf</c>, used when a <see cref="ScopedIntegrationEventHandlerBase{TIntegrationEvent}"/>
/// stages its own row) and once in Infrastructure (<see cref="EventNameResolver.GetInboxName"/>, used
/// when <see cref="IntegrationEventConsumer{TEvent}"/> records the row for every other handler),
/// because Application cannot reference Infrastructure. Both write the same <c>EventType</c> column,
/// so they must agree. One consume drives both writers through their public paths, and the two names
/// they hand the inbox are compared, with and without <see cref="EventNameAttribute"/>.
/// </summary>
public sealed class InboxEventNameParityTests
{
    private const string DeclaredName = "MMCA.Tests.Parity.Declared.v1";

    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    public sealed record class UnnamedParityEvent : BaseIntegrationEvent;

    [EventName(DeclaredName)]
    public sealed record class NamedParityEvent : BaseIntegrationEvent;

    [Fact]
    public async Task UnnamedEvent_BothWritersStoreTheShortTypeName()
    {
        var (handlerSide, consumerSide) = await ConsumeOnceAsync(new UnnamedParityEvent());

        handlerSide.Should().Be(consumerSide, "the two writers of one InboxMessages column must not drift");
        consumerSide.Should().Be(nameof(UnnamedParityEvent));
        consumerSide.Should().Be(EventNameResolver.GetInboxName(typeof(UnnamedParityEvent)));
    }

    [Fact]
    public async Task NamedEvent_BothWritersStoreTheDeclaredName()
    {
        var (handlerSide, consumerSide) = await ConsumeOnceAsync(new NamedParityEvent());

        handlerSide.Should().Be(consumerSide, "the two writers of one InboxMessages column must not drift");
        consumerSide.Should().Be(DeclaredName);
        consumerSide.Should().Be(EventNameResolver.GetInboxName(typeof(NamedParityEvent)));
    }

    /// <summary>
    /// Consumes <paramref name="evt"/> once through <see cref="IntegrationEventConsumer{TEvent}"/> with
    /// a single scoped handler: the handler stages its row through the scope's
    /// <see cref="IInboxRecorder"/> (the Application rule), then the consumer records it through
    /// <see cref="IInboxStore"/> (the Infrastructure rule).
    /// </summary>
    private static async Task<(string HandlerSide, string ConsumerSide)> ConsumeOnceAsync<TEvent>(TEvent evt)
        where TEvent : class, IIntegrationEvent
    {
        var recorder = new RecordingRecorder();
        var store = new RecordingStore();
        var services = new ServiceCollection();
        services.AddScoped<IInboxRecorder>(_ => recorder);
        await using var provider = services.BuildServiceProvider();

        var handler = new ParityHandler<TEvent>(provider.GetRequiredService<IServiceScopeFactory>());
        var consumer = new IntegrationEventConsumer<TEvent>(
            [handler],
            store,
            NullLogger<IntegrationEventConsumer<TEvent>>.Instance,
            provider);

        await consumer.ConsumeAsync(evt, NoHeaders, CancellationToken.None);

        recorder.EventTypes.Should().ContainSingle();
        store.EventTypes.Should().ContainSingle();
        return (recorder.EventTypes[0], store.EventTypes[0]);
    }

    private sealed class ParityHandler<TEvent>(IServiceScopeFactory scopeFactory)
        : ScopedIntegrationEventHandlerBase<TEvent>(scopeFactory, NullLogger.Instance)
        where TEvent : IIntegrationEvent
    {
        protected override Task HandleScopedAsync(TEvent integrationEvent, IServiceProvider services, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class RecordingRecorder : IInboxRecorder
    {
        public List<string> EventTypes { get; } = [];

        public void Stage(Guid messageId, string eventType, string consumer) => EventTypes.Add(eventType);

        public Task RevokeAsync(Guid messageId, string consumer, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingStore : IInboxStore
    {
        public List<string> EventTypes { get; } = [];

        public Task<IReadOnlySet<string>> GetProcessedConsumersAsync(Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

        public Task RecordAsync(Guid messageId, string eventType, string consumer, CancellationToken cancellationToken)
        {
            EventTypes.Add(eventType);
            return Task.CompletedTask;
        }
    }
}
