using System.Reflection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Messaging;

public sealed class InProcessEventBusTests : IDisposable
{
    private readonly Mock<IDbContextFactory> _mockDbContextFactory = new();
    private readonly Mock<IDomainEventDispatcher> _mockDispatcher = new();
    private readonly Mock<IDataSourceResolver> _mockResolver = new();
    private readonly OutboxSettings _outboxSettings = new() { DataSource = DataSource.SQLServer };
    private readonly TestNonOutboxContext _testContext;
    private readonly InProcessEventBus _sut;

    public InProcessEventBusTests()
    {
        _testContext = TestNonOutboxContext.Create();
        _mockDbContextFactory
            .Setup(x => x.GetDbContext(It.IsAny<DataSourceKey>()))
            .Returns(_testContext);
        _mockResolver
            .Setup(x => x.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));

        IOptions<OutboxSettings> options = Options.Create(_outboxSettings);
        _sut = new InProcessEventBus(
            _mockDbContextFactory.Object,
            _mockDispatcher.Object,
            new FrameworkTableTargets(new EmptyEntityDataSourceRegistry(), _mockResolver.Object),
            options,
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<InProcessEventBus>.Instance);
    }

    public void Dispose() => _testContext.Dispose();

    // ── Null guard — single event ──
    [Fact]
    public async Task PublishAsync_NullEvent_ThrowsArgumentNullException()
    {
        Func<Task> act = () => _sut.PublishAsync((IIntegrationEvent)null!);

        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithParameterName("integrationEvent");
    }

    // ── Non-outbox path dispatches directly ──
    [Fact]
    public async Task PublishAsync_WithoutOutboxSupport_DispatchesDirectly()
    {
        var integrationEvent = new Mock<IIntegrationEvent>();

        await _sut.PublishAsync(integrationEvent.Object, CancellationToken.None);

        _mockDispatcher.Verify(
            x => x.DispatchAsync(
                It.Is<IEnumerable<IDomainEvent>>(events => events.Contains(integrationEvent.Object)),
                CancellationToken.None),
            Times.Once);
    }

    // ── Null guard — batch overload ──
    [Fact]
    public async Task PublishBatch_NullEvents_ThrowsArgumentNullException()
    {
        Func<Task> act = () => _sut.PublishAsync((IEnumerable<IIntegrationEvent>)null!);

        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithParameterName("integrationEvents");
    }

    // -- Batch dispatches each event in its own call --
    [Fact]
    public async Task PublishBatch_DispatchesEachEvent()
    {
        var event1 = new Mock<IIntegrationEvent>();
        var event2 = new Mock<IIntegrationEvent>();
        IIntegrationEvent[] events = [event1.Object, event2.Object];

        await _sut.PublishAsync(events, CancellationToken.None);

        // One dispatch per event (the G4-2 shape the save interceptor uses), so a throwing handler
        // settles only its own event instead of every event after it in the batch.
        _mockDispatcher.Verify(
            x => x.DispatchAsync(
                It.Is<IEnumerable<IDomainEvent>>(e => e.Take(2).Count() == 1 && e.Contains(event1.Object)),
                CancellationToken.None),
            Times.Once);
        _mockDispatcher.Verify(
            x => x.DispatchAsync(
                It.Is<IEnumerable<IDomainEvent>>(e => e.Take(2).Count() == 1 && e.Contains(event2.Object)),
                CancellationToken.None),
            Times.Once);
    }

    // ── Empty batch does not dispatch ──
    [Fact]
    public async Task PublishBatch_EmptyCollection_DoesNotDispatch()
    {
        IIntegrationEvent[] events = [];

        await _sut.PublishAsync(events, CancellationToken.None);

        _mockDispatcher.Verify(
            x => x.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Test helpers ──

    /// <summary>
    /// A minimal <see cref="ApplicationDbContext"/> subclass keyed to the Cosmos engine (no outbox support,
    /// while the store underneath is SQLite),
    /// used to test the non-outbox dispatch path of <see cref="InProcessEventBus"/>.
    /// </summary>
    private sealed class TestNonOutboxContext : ApplicationDbContext
    {
        private TestNonOutboxContext(DbContextOptions<TestNonOutboxContext> options, IServiceProvider serviceProvider)
            : base(options, serviceProvider, new NullAssemblyProvider(), TestPhysicalDataSources.Cosmos())
        {
        }

        public static TestNonOutboxContext Create()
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

            var options = new DbContextOptionsBuilder<TestNonOutboxContext>()
                .UseSqlite("DataSource=:memory:")
                .Options;

            var context = new TestNonOutboxContext(options, sp);
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }
    }

    private sealed class NullAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [];
    }
}
