using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Messaging.Consumers;

/// <summary>
/// The consumer's per-handler inbox calls (ADR-021) against a mocked <see cref="IInboxStore"/>:
/// each handler is checked, run and recorded under its own consumer name. The behaviour against the
/// real store and database is pinned by <see cref="IntegrationEventConsumerInboxTests"/>.
/// </summary>
public sealed class IntegrationEventConsumerTests
{
    public sealed record class TestIntegrationEvent : BaseIntegrationEvent;

    [EventName(NamedEventIdentity)]
    public sealed record class NamedIntegrationEvent : BaseIntegrationEvent;

    private const string NamedEventIdentity = "MMCA.Tests.NamedIntegrationEvent.v1";

    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    /// <summary>A scope with nothing to restore onto: the origin restore only ever asks for optional services.</summary>
    private static readonly IServiceProvider NoServices = Mock.Of<IServiceProvider>();

    /// <summary>An inbox whose <c>IsProcessedAsync</c> answers <paramref name="alreadyProcessed"/> for every handler.</summary>
    private static Mock<IInboxStore> InboxFor(Guid messageId, bool alreadyProcessed = false)
    {
        var inbox = new Mock<IInboxStore>();
        inbox.Setup(x => x.IsProcessedAsync(messageId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(alreadyProcessed);
        return inbox;
    }

    private static string ConsumerOf(object handler) => InboxConsumer.NameOf(handler.GetType());

    [Fact]
    public async Task Consume_RunsTheHandlerAndRecordsItUnderItsConsumerName_WhenNotYetProcessed()
    {
        var evt = new TestIntegrationEvent();
        var handler = new Mock<IIntegrationEventHandler<TestIntegrationEvent>>();
        var inbox = InboxFor(evt.MessageId);

        var sut = new IntegrationEventConsumer<TestIntegrationEvent>(
            [handler.Object], inbox.Object, Mock.Of<ILogger<IntegrationEventConsumer<TestIntegrationEvent>>>(), NoServices);

        await sut.ConsumeAsync(evt, NoHeaders, CancellationToken.None);

        handler.Verify(x => x.HandleAsync(evt, It.IsAny<CancellationToken>()), Times.Once);
        inbox.Verify(
            x => x.IsProcessedAsync(evt.MessageId, ConsumerOf(handler.Object), It.IsAny<CancellationToken>()),
            Times.Once,
            "the check is per handler, so a redelivery can skip exactly the handlers that already succeeded");
        inbox.Verify(
            x => x.RecordAsync(evt.MessageId, It.IsAny<string>(), ConsumerOf(handler.Object), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Consume_SkipsTheHandlerAndDoesNotRecordIt_WhenAlreadyProcessed()
    {
        var evt = new TestIntegrationEvent();
        var handler = new Mock<IIntegrationEventHandler<TestIntegrationEvent>>();
        var inbox = InboxFor(evt.MessageId, alreadyProcessed: true);

        var sut = new IntegrationEventConsumer<TestIntegrationEvent>(
            [handler.Object], inbox.Object, Mock.Of<ILogger<IntegrationEventConsumer<TestIntegrationEvent>>>(), NoServices);

        await sut.ConsumeAsync(evt, NoHeaders, CancellationToken.None);

        handler.Verify(x => x.HandleAsync(It.IsAny<TestIntegrationEvent>(), It.IsAny<CancellationToken>()), Times.Never);
        inbox.Verify(
            x => x.RecordAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Consume_HandlerThrows_RethrowsAndRecordsNothingForIt()
    {
        // Nothing is recorded for the failed handler, so the pipeline's retry runs it again.
        var evt = new TestIntegrationEvent();
        var handler = new Mock<IIntegrationEventHandler<TestIntegrationEvent>>();
        handler.Setup(x => x.HandleAsync(evt, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("handler blew up"));
        var inbox = InboxFor(evt.MessageId);

        var sut = new IntegrationEventConsumer<TestIntegrationEvent>(
            [handler.Object], inbox.Object, Mock.Of<ILogger<IntegrationEventConsumer<TestIntegrationEvent>>>(), NoServices);

        var consume = async () => await sut.ConsumeAsync(evt, NoHeaders, CancellationToken.None);
        await consume.Should().ThrowAsync<InvalidOperationException>();

        inbox.Verify(
            x => x.RecordAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a failed handler must not be recorded as having processed the message");
    }

    [Fact]
    public async Task Consume_AHandlerAfterAFailedOne_DoesNotRun_AndTheOneBeforeItStaysRecorded()
    {
        var evt = new TestIntegrationEvent();
        var first = new Mock<IIntegrationEventHandler<TestIntegrationEvent>>();
        var failing = new FailingHandler();
        var last = new Mock<IIntegrationEventHandler<TestIntegrationEvent>>();
        var inbox = InboxFor(evt.MessageId);

        var sut = new IntegrationEventConsumer<TestIntegrationEvent>(
            [first.Object, failing, last.Object], inbox.Object, Mock.Of<ILogger<IntegrationEventConsumer<TestIntegrationEvent>>>(), NoServices);

        var consume = async () => await sut.ConsumeAsync(evt, NoHeaders, CancellationToken.None);
        await consume.Should().ThrowAsync<InvalidOperationException>();

        inbox.Verify(
            x => x.RecordAsync(evt.MessageId, It.IsAny<string>(), ConsumerOf(first.Object), It.IsAny<CancellationToken>()),
            Times.Once,
            "the handler that succeeded is recorded, so the redelivery skips it");
        last.Verify(x => x.HandleAsync(It.IsAny<TestIntegrationEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Consume_RecordsTheShortTypeName_WhenTheEventDoesNotDeclareOne()
    {
        // The default identity is unchanged, so rows read the same as the ones written before
        // [EventName] existed.
        var evt = new TestIntegrationEvent();
        var handler = new Mock<IIntegrationEventHandler<TestIntegrationEvent>>();
        var inbox = InboxFor(evt.MessageId);

        var sut = new IntegrationEventConsumer<TestIntegrationEvent>(
            [handler.Object], inbox.Object, Mock.Of<ILogger<IntegrationEventConsumer<TestIntegrationEvent>>>(), NoServices);

        await sut.ConsumeAsync(evt, NoHeaders, CancellationToken.None);

        inbox.Verify(
            x => x.RecordAsync(evt.MessageId, nameof(TestIntegrationEvent), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Consume_RecordsTheDeclaredName_WhenTheEventCarriesTheAttribute()
    {
        var evt = new NamedIntegrationEvent();
        var handler = new Mock<IIntegrationEventHandler<NamedIntegrationEvent>>();
        var inbox = InboxFor(evt.MessageId);

        var sut = new IntegrationEventConsumer<NamedIntegrationEvent>(
            [handler.Object], inbox.Object, Mock.Of<ILogger<IntegrationEventConsumer<NamedIntegrationEvent>>>(), NoServices);

        await sut.ConsumeAsync(evt, NoHeaders, CancellationToken.None);

        inbox.Verify(
            x => x.RecordAsync(evt.MessageId, NamedEventIdentity, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the declared identity is what survives a rename, so it is what the inbox row must hold");
    }

    [Fact]
    public async Task Consume_WithNoHandlers_TouchesNoInbox()
    {
        var evt = new TestIntegrationEvent();
        var inbox = InboxFor(evt.MessageId);

        var sut = new IntegrationEventConsumer<TestIntegrationEvent>(
            [], inbox.Object, Mock.Of<ILogger<IntegrationEventConsumer<TestIntegrationEvent>>>(), NoServices);

        await sut.ConsumeAsync(evt, NoHeaders, CancellationToken.None);

        inbox.VerifyNoOtherCalls();
    }

    private sealed class FailingHandler : IIntegrationEventHandler<TestIntegrationEvent>
    {
        public Task HandleAsync(TestIntegrationEvent integrationEvent, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("second handler failed"));
    }
}
