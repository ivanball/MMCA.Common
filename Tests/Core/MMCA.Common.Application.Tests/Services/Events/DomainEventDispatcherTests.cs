using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Services.Events;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Application.Tests.Services.Events;

public class DomainEventDispatcherTests
{
    private sealed record TestEvent(string Data) : BaseDomainEvent;

    private sealed record TestIntegrationEvent(string Data) : BaseDomainEvent, IIntegrationEvent;

    private sealed class TestEventHandler : IDomainEventHandler<TestEvent>
    {
        public List<TestEvent> HandledEvents { get; } = [];

        public Task HandleAsync(TestEvent domainEvent, CancellationToken cancellationToken = default)
        {
            HandledEvents.Add(domainEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class TestIntegrationEventDomainHandler : IDomainEventHandler<TestIntegrationEvent>
    {
        public List<TestIntegrationEvent> HandledEvents { get; } = [];

        public Task HandleAsync(TestIntegrationEvent domainEvent, CancellationToken cancellationToken = default)
        {
            HandledEvents.Add(domainEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class TestIntegrationEventHandler : IIntegrationEventHandler<TestIntegrationEvent>
    {
        public List<TestIntegrationEvent> HandledEvents { get; } = [];

        public Task HandleAsync(TestIntegrationEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            HandledEvents.Add(integrationEvent);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task DispatchAsync_WithRegisteredHandler_InvokesHandler()
    {
        var handler = new TestEventHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<TestEvent>>(handler);
        var provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);
        var evt = new TestEvent("test-data");

        await dispatcher.DispatchAsync([evt]);

        handler.HandledEvents.Should().ContainSingle()
            .Which.Data.Should().Be("test-data");
    }

    [Fact]
    public async Task DispatchAsync_WithMultipleEvents_InvokesHandlerForEach()
    {
        var handler = new TestEventHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<TestEvent>>(handler);
        var provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);

        await dispatcher.DispatchAsync([new TestEvent("A"), new TestEvent("B")]);

        handler.HandledEvents.Should().HaveCount(2);
    }

    [Fact]
    public async Task DispatchAsync_WithNoHandlers_DoesNotThrow()
    {
        var services = new ServiceCollection();
        var provider = services.BuildServiceProvider();
        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);

        await FluentActions.Invoking(() => dispatcher.DispatchAsync([new TestEvent("orphan")]))
            .Should().NotThrowAsync();
    }

    [Fact]
    public async Task DispatchAsync_WithEmptyEvents_DoesNothing()
    {
        var handler = new TestEventHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<TestEvent>>(handler);
        var provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);

        await dispatcher.DispatchAsync([]);

        handler.HandledEvents.Should().BeEmpty();
    }

    [Fact]
    public void DispatchAsync_WithNullEvents_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();
        var provider = services.BuildServiceProvider();
        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);

        FluentActions.Invoking(() => dispatcher.DispatchAsync(null!))
            .Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_WithNullServiceProvider_ThrowsArgumentNullException() =>
        FluentActions.Invoking(() => new DomainEventDispatcher(null!, NullLogger<DomainEventDispatcher>.Instance))
            .Should().Throw<ArgumentNullException>();

    // ── Integration event dispatching ──
    [Fact]
    public async Task DispatchAsync_WithIntegrationEvent_DispatchesToBothDomainAndIntegrationHandlers()
    {
        var domainHandler = new TestIntegrationEventDomainHandler();
        var integrationHandler = new TestIntegrationEventHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<TestIntegrationEvent>>(domainHandler);
        services.AddSingleton<IIntegrationEventHandler<TestIntegrationEvent>>(integrationHandler);
        var provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);
        var evt = new TestIntegrationEvent("cross-module-data");

        await dispatcher.DispatchAsync([evt]);

        domainHandler.HandledEvents.Should().ContainSingle()
            .Which.Data.Should().Be("cross-module-data");
        integrationHandler.HandledEvents.Should().ContainSingle()
            .Which.Data.Should().Be("cross-module-data");
    }

    [Fact]
    public async Task DispatchAsync_WithIntegrationEvent_NoIntegrationHandlerRegistered_DoesNotThrow()
    {
        var domainHandler = new TestIntegrationEventDomainHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<TestIntegrationEvent>>(domainHandler);
        var provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);
        var evt = new TestIntegrationEvent("no-integration-handler");

        await dispatcher.DispatchAsync([evt]);

        domainHandler.HandledEvents.Should().ContainSingle();
    }

    // ── Multiple handlers for same event ──
    private sealed record MultiHandlerEvent(string Data) : BaseDomainEvent;

    private sealed class MultiHandlerEventHandler1 : IDomainEventHandler<MultiHandlerEvent>
    {
        public bool Called { get; private set; }

        public Task HandleAsync(MultiHandlerEvent domainEvent, CancellationToken cancellationToken = default)
        {
            Called = true;
            return Task.CompletedTask;
        }
    }

    private sealed class MultiHandlerEventHandler2 : IDomainEventHandler<MultiHandlerEvent>
    {
        public bool Called { get; private set; }

        public Task HandleAsync(MultiHandlerEvent domainEvent, CancellationToken cancellationToken = default)
        {
            Called = true;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task DispatchAsync_WithMultipleHandlers_InvokesAll()
    {
        var handler1 = new MultiHandlerEventHandler1();
        var handler2 = new MultiHandlerEventHandler2();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<MultiHandlerEvent>>(handler1);
        services.AddSingleton<IDomainEventHandler<MultiHandlerEvent>>(handler2);
        ServiceProvider provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);

        await dispatcher.DispatchAsync([new MultiHandlerEvent("data")]);

        handler1.Called.Should().BeTrue();
        handler2.Called.Should().BeTrue();
    }

    // ── Upcasted integration-event dispatch (ADR-090) ──
    // The tests above are the no-registry regression guard: with no IEventUpcasterRegistry in the
    // provider the dispatcher behaves exactly as it always did. These add the registry.
    private sealed record RetiredEvent(string FullName) : BaseIntegrationEvent;

    private sealed record SuccessorEvent(string FullName) : BaseIntegrationEvent
    {
        public override int SchemaVersion => 2;
    }

    private sealed class RetiredToSuccessorUpcaster : IEventUpcaster<RetiredEvent, SuccessorEvent>
    {
        public SuccessorEvent Upcast(RetiredEvent integrationEvent) => new(integrationEvent.FullName);
    }

    private sealed class RecordingIntegrationHandler<TEvent> : IIntegrationEventHandler<TEvent>
        where TEvent : class, IIntegrationEvent
    {
        public List<TEvent> HandledEvents { get; } = [];

        public Task HandleAsync(TEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            HandledEvents.Add(integrationEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingDomainHandlerForRetired : IDomainEventHandler<RetiredEvent>
    {
        public List<RetiredEvent> HandledEvents { get; } = [];

        public Task HandleAsync(RetiredEvent domainEvent, CancellationToken cancellationToken = default)
        {
            HandledEvents.Add(domainEvent);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task DispatchAsync_WithRegisteredUpcaster_InvokesTheSuccessorHandlerOnly()
    {
        var successorHandler = new RecordingIntegrationHandler<SuccessorEvent>();
        var retiredHandler = new RecordingIntegrationHandler<RetiredEvent>();
        var services = new ServiceCollection();
        services.AddSingleton<IIntegrationEventHandler<SuccessorEvent>>(successorHandler);
        services.AddSingleton<IIntegrationEventHandler<RetiredEvent>>(retiredHandler);
        services.AddSingleton<IEventUpcasterRegistry>(new EventUpcasterRegistry([new RetiredToSuccessorUpcaster()]));
        ServiceProvider provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);
        var retired = new RetiredEvent("Ada Lovelace");

        await dispatcher.DispatchAsync([retired]);

        successorHandler.HandledEvents.Should().ContainSingle()
            .Which.FullName.Should().Be("Ada Lovelace");
        successorHandler.HandledEvents[0].MessageId.Should().Be(retired.MessageId,
            "the registry preserves the envelope across the hop");
        retiredHandler.HandledEvents.Should().BeEmpty(
            "handlers are written once, against the newest contract: the retired-type handler must not also fire");
    }

    [Fact]
    public async Task DispatchAsync_WithRegisteredUpcaster_StillGivesDomainHandlersTheOriginalInstance()
    {
        var domainHandler = new RecordingDomainHandlerForRetired();
        var successorHandler = new RecordingIntegrationHandler<SuccessorEvent>();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<RetiredEvent>>(domainHandler);
        services.AddSingleton<IIntegrationEventHandler<SuccessorEvent>>(successorHandler);
        services.AddSingleton<IEventUpcasterRegistry>(new EventUpcasterRegistry([new RetiredToSuccessorUpcaster()]));
        ServiceProvider provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);
        var retired = new RetiredEvent("Ada Lovelace");

        await dispatcher.DispatchAsync([retired]);

        domainHandler.HandledEvents.Should().ContainSingle()
            .Which.Should().BeSameAs(retired, "intra-module domain handlers keep the original type and instance");
        successorHandler.HandledEvents.Should().ContainSingle();
    }

    [Fact]
    public async Task DispatchAsync_WithEmptyRegistry_LeavesTheOriginalContractInPlace()
    {
        var retiredHandler = new RecordingIntegrationHandler<RetiredEvent>();
        var services = new ServiceCollection();
        services.AddSingleton<IIntegrationEventHandler<RetiredEvent>>(retiredHandler);
        services.AddSingleton<IEventUpcasterRegistry>(new EventUpcasterRegistry([]));
        ServiceProvider provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider, NullLogger<DomainEventDispatcher>.Instance);
        var retired = new RetiredEvent("Ada Lovelace");

        await dispatcher.DispatchAsync([retired]);

        retiredHandler.HandledEvents.Should().ContainSingle()
            .Which.Should().BeSameAs(retired);
    }

    // ── Handler presence (the save interceptor skips outbox rows for handler-less local events) ──
    private abstract record BasePresenceEvent : BaseDomainEvent;

    private sealed record DerivedPresenceEvent : BasePresenceEvent;

    private sealed class BasePresenceEventHandler : IDomainEventHandler<BasePresenceEvent>
    {
        public int Calls { get; private set; }

        public Task HandleAsync(BasePresenceEvent domainEvent, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class OpenGenericHandler<TEvent> : IDomainEventHandler<TEvent>
        where TEvent : IDomainEvent
    {
        public Task HandleAsync(TEvent domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public void HasDomainEventHandlers_WithExactTypeHandler_ReturnsTrue()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<TestEvent>>(new TestEventHandler());
        var dispatcher = new DomainEventDispatcher(services.BuildServiceProvider(), NullLogger<DomainEventDispatcher>.Instance);

        dispatcher.HasDomainEventHandlers(typeof(TestEvent)).Should().BeTrue();
    }

    [Fact]
    public void HasDomainEventHandlers_WithNoHandler_ReturnsFalse()
    {
        var dispatcher = new DomainEventDispatcher(new ServiceCollection().BuildServiceProvider(), NullLogger<DomainEventDispatcher>.Instance);

        dispatcher.HasDomainEventHandlers(typeof(TestEvent)).Should().BeFalse();
    }

    [Fact]
    public void HasDomainEventHandlers_WithOnlyAnIntegrationHandler_ReturnsFalse()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIntegrationEventHandler<TestIntegrationEvent>>(new TestIntegrationEventHandler());
        var dispatcher = new DomainEventDispatcher(services.BuildServiceProvider(), NullLogger<DomainEventDispatcher>.Instance);

        dispatcher.HasDomainEventHandlers(typeof(TestIntegrationEvent)).Should().BeFalse(
            "only IDomainEventHandler<T> registrations count; integration handlers are reached through the transport");
    }

    [Fact]
    public async Task HasDomainEventHandlers_WithOnlyABaseTypeHandler_ReturnsFalseAndDispatchAgrees()
    {
        var baseHandler = new BasePresenceEventHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<BasePresenceEvent>>(baseHandler);
        var dispatcher = new DomainEventDispatcher(services.BuildServiceProvider(), NullLogger<DomainEventDispatcher>.Instance);

        dispatcher.HasDomainEventHandlers(typeof(DerivedPresenceEvent)).Should().BeFalse(
            "dispatch resolves handlers by the exact runtime type, so a base-type handler never runs");
        await dispatcher.DispatchAsync([new DerivedPresenceEvent()]);
        baseHandler.Calls.Should().Be(0, "the presence answer and the dispatch rule must agree");
    }

    [Fact]
    public void HasDomainEventHandlers_WithOpenGenericRegistration_ReturnsTrue()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(IDomainEventHandler<>), typeof(OpenGenericHandler<>));
        var dispatcher = new DomainEventDispatcher(services.BuildServiceProvider(), NullLogger<DomainEventDispatcher>.Instance);

        dispatcher.HasDomainEventHandlers(typeof(TestEvent)).Should().BeTrue();
    }

    [Fact]
    public void HasDomainEventHandlers_WhenTheProviderCannotAnswer_ReturnsTrue()
    {
        var provider = new Moq.Mock<IServiceProvider>();
        var dispatcher = new DomainEventDispatcher(provider.Object, NullLogger<DomainEventDispatcher>.Instance);

        dispatcher.HasDomainEventHandlers(typeof(TestEvent)).Should().BeTrue(
            "with no IServiceProviderIsService the answer is conservative, so no row is ever skipped wrongly");
    }

    [Fact]
    public void HasDomainEventHandlers_AsksTheContainerOncePerType()
    {
        var isService = new Moq.Mock<IServiceProviderIsService>();
        isService.Setup(s => s.IsService(typeof(IDomainEventHandler<TestEvent>))).Returns(true);
        var provider = new Moq.Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IServiceProviderIsService))).Returns(isService.Object);
        var dispatcher = new DomainEventDispatcher(provider.Object, NullLogger<DomainEventDispatcher>.Instance);

        dispatcher.HasDomainEventHandlers(typeof(TestEvent)).Should().BeTrue();
        dispatcher.HasDomainEventHandlers(typeof(TestEvent)).Should().BeTrue();
        dispatcher.HasDomainEventHandlers(typeof(MultiHandlerEvent)).Should().BeFalse();

        isService.Verify(s => s.IsService(typeof(IDomainEventHandler<TestEvent>)), Moq.Times.Once);
        isService.Verify(s => s.IsService(typeof(IDomainEventHandler<MultiHandlerEvent>)), Moq.Times.Once);
    }

    [Fact]
    public void HasDomainEventHandlers_WithNullType_Throws()
    {
        var dispatcher = new DomainEventDispatcher(new ServiceCollection().BuildServiceProvider(), NullLogger<DomainEventDispatcher>.Instance);

        var act = () => dispatcher.HasDomainEventHandlers(null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
