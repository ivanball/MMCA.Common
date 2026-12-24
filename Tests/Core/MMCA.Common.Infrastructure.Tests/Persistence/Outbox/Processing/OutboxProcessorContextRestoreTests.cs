using System.Reflection;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Outbox.Processing;

/// <summary>
/// The delivery half of the context propagation contract: each row's captured tenant, principal and
/// correlation id are restored onto the cycle's scope BEFORE the row is published, and overwritten
/// again for the next row. That is what lets <c>BrokerMessageBus</c> stamp headers describing the
/// original request rather than the background poll, and what gives the in-process path the right
/// ambient context for free.
/// </summary>
public sealed class OutboxProcessorContextRestoreTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly RestoreTestDbContext _dbContext;
    private readonly ServiceProvider _rootProvider;
    private readonly CapturingMessageBus _messageBus = new();
    private readonly OutboxProcessor _sut;
    private readonly ServiceProvider _contextProvider;
    private readonly IEntityConfigurationAssemblyProvider _assemblyProvider;

    public OutboxProcessorContextRestoreTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var dispatcher = Mock.Of<IDomainEventDispatcher>();
        var assemblyProvider = Mock.Of<IEntityConfigurationAssemblyProvider>(
            p => p.GetConfigurationAssemblies() == Array.Empty<Assembly>());

        var contextServices = new ServiceCollection();
        contextServices.AddSingleton(TimeProvider.System);
        contextServices.AddSingleton(dispatcher);
        contextServices.AddSingleton(assemblyProvider);
        contextServices.AddSingleton(new AuditSaveChangesInterceptor(TimeProvider.System));
        contextServices.AddSingleton(new DomainEventSaveChangesInterceptor(
            dispatcher,
            NullLogger<DomainEventSaveChangesInterceptor>.Instance,
            Mock.Of<IOutboxSignal>(), timeProvider: TimeProvider.System));
        contextServices.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
        ServiceProvider contextProvider = contextServices.BuildServiceProvider();
        _contextProvider = contextProvider;
        _assemblyProvider = assemblyProvider;

        _dbContext = new RestoreTestDbContext(
            new DbContextOptionsBuilder<RestoreTestDbContext>().UseSqlite(_connection).Options,
            contextProvider,
            assemblyProvider);
        _dbContext.Database.EnsureCreated();

        var dbContextFactory = new Mock<IDbContextFactory>();
        dbContextFactory
            .Setup(f => f.GetDbContext(DataSourceKey.Default(DataSource.SQLServer)))
            .Returns(_dbContext);

        // The three ambient services registered exactly as AddInfrastructure registers them
        // (scoped), so the restore is exercised against the real implementations.
        var services = new ServiceCollection();
        services.AddSingleton(dbContextFactory.Object);
        services.AddSingleton(dispatcher);
        // Scoped, like the real bus: resolving it is what hands the capturing double the very scope
        // the processor restores each row's context onto.
        services.AddScoped<IMessageBus>(sp =>
        {
            _messageBus.Scope = sp;
            return _messageBus;
        });
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped<ICorrelationContext, CorrelationContext>();
        services.AddScoped<ScopedUserOverride>();
        services.AddScoped<ICurrentUserService>(sp => new OverrideOnlyCurrentUserService(
            sp.GetRequiredService<ScopedUserOverride>()));
        _rootProvider = services.BuildServiceProvider();

        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);

        var resolver = new Mock<IDataSourceResolver>();
        resolver
            .Setup(r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));

        _sut = new OutboxProcessor(
            _rootProvider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxProcessor>.Instance,
            Options.Create(new OutboxSettings { ProcessingDelaySeconds = 0 }),
            Mock.Of<IOutboxSignal>(),
            new FrameworkTableTargets(registry.Object, resolver.Object), timeProvider: TimeProvider.System);
    }

    public void Dispose()
    {
        _sut.Dispose();
        _dbContext.Dispose();
        _contextProvider.Dispose();
        _rootProvider.Dispose();
        _connection.Dispose();
    }

    private void Seed(params OutboxMessage[] messages)
    {
        // OccurredOn well in the past so every row is eligible on the first cycle.
        _dbContext.Set<OutboxMessage>().AddRange(messages);
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
    }

    private static OutboxMessage Row(OutboxOrigin origin) =>
        OutboxMessage.FromDomainEvent(
            new TestIntegrationEvent { DateOccurred = DateTime.UtcNow.AddMinutes(-5) },
            origin);

    // L181: an event raised by a request authorized ONLY through a Permission claim is captured by
    // the real factory, stored on the row and restored for delivery; the delivery scope must pass the
    // same gate the inline request did.
    [Fact]
    public async Task DispatchMessages_APrincipalGrantedOnlyByAPermissionClaim_PassesTheSameGateDeferred()
    {
        var inlineUser = new DeferredPermissionGate.FixedCurrentUserService(DeferredPermissionGate.ClaimOnlyPrincipal(7));
        (await DeferredPermissionGate.EvaluateAsync(inlineUser)).IsSuccess.Should().BeTrue(
            "control: the inline request is authorized by the claim alone");

        var writeContext = new RestoreTestDbContext(
            new DbContextOptionsBuilder<RestoreTestDbContext>().UseSqlite(_connection).Options,
            _contextProvider,
            _assemblyProvider);
        var physicalFactory = new Mock<IPhysicalDbContextFactory>();
        physicalFactory.Setup(f => f.Create(It.IsAny<DataSourceKey>())).Returns(writeContext);
        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);

        await using (var factory = new DbContextFactory(
            physicalFactory.Object,
            registry.Object,
            new DefaultDataSourceResolver(),
            inlineUser,
            new TenantContext(),
            Options.Create(new TenancySettings())))
        {
            var aggregate = new RaisingAggregate { Id = 1 };
            aggregate.Enqueue(new TestIntegrationEvent { DateOccurred = DateTime.UtcNow.AddMinutes(-5) });
            factory.GetDbContext(DataSourceKey.Default(DataSource.SQLServer)).Set<RaisingAggregate>().Add(aggregate);
            await factory.SaveChangesAsync(CancellationToken.None);
        }

        await _sut.ProcessPendingMessagesAsync(CancellationToken.None);

        var observed = _messageBus.Observations.Should().ContainSingle().Subject;
        observed.UserId.Should().Be(7);
        observed.PermissionGranted.Should().BeTrue(
            "the delivery scope must carry the Permission claim the inline gate granted on");
    }

    [Fact]
    public async Task DispatchMessages_RestoresTheRowsCapturedContextBeforePublishing()
    {
        Seed(Row(new OutboxOrigin(42, "Admin,Manager", null, "tenant-a", "correlation-1")));

        await _sut.ProcessPendingMessagesAsync(CancellationToken.None);

        var observed = _messageBus.Observations.Should().ContainSingle().Subject;
        observed.TenantId.Should().Be("tenant-a");
        observed.CorrelationId.Should().Be("correlation-1");
        observed.UserId.Should().Be(42);
        observed.Roles.Should().BeEquivalentTo("Admin", "Manager");
    }

    [Fact]
    public async Task DispatchMessages_DoesNotLeakOneRowsPrincipalIntoTheNext()
    {
        // The scope is kept for the whole batch, so the principal has to be cleared and not merely
        // overwritten: without the clear, a system-raised row would inherit the previous user.
        Seed(
            Row(new OutboxOrigin(42, "Admin", null, null, "correlation-1")),
            Row(new OutboxOrigin(null, null, null, null, "correlation-2")));

        await _sut.ProcessPendingMessagesAsync(CancellationToken.None);

        _messageBus.Observations.Should().HaveCount(2);
        _messageBus.Observations[0].UserId.Should().Be(42);
        _messageBus.Observations[1].UserId.Should().BeNull();
        _messageBus.Observations[1].CorrelationId.Should().Be("correlation-2");
    }

    // H36: the tenant context refuses a change once resolved, so a shared scope ran every later row
    // under the first row's tenant. Each row now gets a fresh scope.
    [Fact]
    public async Task DispatchMessages_RunsEachRowUnderItsOwnTenant()
    {
        Seed(
            Row(new OutboxOrigin(1, null, null, "tenant-a", "c-1")),
            Row(new OutboxOrigin(2, null, null, "tenant-b", "c-2")));

        await _sut.ProcessPendingMessagesAsync(CancellationToken.None);

        _messageBus.Observations.Should().HaveCount(2);
        _messageBus.Observations[0].TenantId.Should().Be("tenant-a");
        _messageBus.Observations[1].TenantId.Should().Be("tenant-b");
    }

    [Fact]
    public async Task DispatchMessages_DoesNotLeakATenantIntoATenantlessRow()
    {
        Seed(
            Row(new OutboxOrigin(1, null, null, "tenant-a", "c-1")),
            Row(new OutboxOrigin(2, null, null, null, "c-2")));

        await _sut.ProcessPendingMessagesAsync(CancellationToken.None);

        _messageBus.Observations.Should().HaveCount(2);
        _messageBus.Observations[1].TenantId.Should().BeNull();
    }

    [Fact]
    public async Task DispatchMessages_LeavesTheScopeDefaultsAlone_ForARowThatCapturedNothing()
    {
        // Every row written before these columns existed reads back as an empty origin.
        Seed(OutboxMessage.FromDomainEvent(
            new TestIntegrationEvent { DateOccurred = DateTime.UtcNow.AddMinutes(-5) }));

        await _sut.ProcessPendingMessagesAsync(CancellationToken.None);

        var observed = _messageBus.Observations.Should().ContainSingle().Subject;
        observed.TenantId.Should().BeNull();
        observed.UserId.Should().BeNull();
        observed.Roles.Should().BeEmpty();
    }

    // M184: a singleton handler opens its own scope from the ROOT factory; the restored origin
    // must still reach that scope, or the handler runs with no tenant, the system sentinel user and
    // a fresh correlation id.
    [Fact]
    public async Task DispatchMessages_RestoredOriginReachesTheScopeAScopedHandlerOpens()
    {
        var handler = new RecordingScopedHandler(_rootProvider.GetRequiredService<IServiceScopeFactory>());
        _messageBus.Forward = handler;
        Seed(Row(new OutboxOrigin(7, "Admin", null, "globex", "corr-1")));

        await _sut.ProcessPendingMessagesAsync(CancellationToken.None);

        handler.TenantId.Should().Be("globex");
        handler.UserId.Should().Be(7);
        handler.CorrelationId.Should().Be("corr-1");
    }

    /// <summary>An integration event, so the batch routes through <see cref="IMessageBus"/>.</summary>
    public sealed class TestIntegrationEvent : IIntegrationEvent
    {
        public DateTime DateOccurred { get; init; }

        public Guid MessageId { get; init; } = Guid.NewGuid();
    }

    /// <summary>What the scope looked like at the instant one message was published.</summary>
    private sealed record Observation(string? TenantId, string? CorrelationId, int? UserId, string[] Roles, bool PermissionGranted);

    /// <summary>An aggregate the real factory saves, so its event row is captured exactly as production captures it.</summary>
    public sealed class RaisingAggregate : AuditableAggregateRootEntity<int>
    {
        public void Enqueue(IDomainEvent domainEvent) => AddDomainEvent(domainEvent);

    }

    /// <summary>
    /// Stands in for <c>BrokerMessageBus</c>: it reads the same scoped services the real bus reads
    /// when it stamps its headers, and records what they answered per message.
    /// </summary>
    private sealed class CapturingMessageBus : IMessageBus
    {
        /// <summary>The scope the processor resolved this bus from, assigned on first resolution.</summary>
        public IServiceProvider? Scope { get; set; }

        public List<Observation> Observations { get; } = [];

        /// <summary>When set, each published event is also handed to this handler, as the in-process bus would.</summary>
        public RecordingScopedHandler? Forward { get; set; }

        public async Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            var services = Scope!;
            var user = services.GetRequiredService<ICurrentUserService>();

            Observations.Add(new Observation(
                services.GetRequiredService<ITenantContext>().TenantId,
                services.GetRequiredService<ICorrelationContext>().CorrelationId,
                user.UserId,
                [.. user.Roles],
                (await DeferredPermissionGate.EvaluateAsync(user).ConfigureAwait(false)).IsSuccess));

            if (Forward is not null && integrationEvent is TestIntegrationEvent forwarded)
            {
                await Forward.HandleAsync(forwarded, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task PublishAsync(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken = default)
        {
            foreach (var integrationEvent in integrationEvents)
                await PublishAsync(integrationEvent, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A singleton-style handler on the framework base: it opens its own scope per delivery and
    /// records what that scope answers.
    /// </summary>
    private sealed class RecordingScopedHandler(IServiceScopeFactory scopeFactory)
        : ScopedIntegrationEventHandlerBase<TestIntegrationEvent>(scopeFactory, NullLogger.Instance)
    {
        public string? TenantId { get; private set; }

        public int? UserId { get; private set; }

        public string? CorrelationId { get; private set; }

        protected override Task HandleScopedAsync(TestIntegrationEvent integrationEvent, IServiceProvider services, CancellationToken cancellationToken)
        {
            TenantId = services.GetRequiredService<ITenantContext>().TenantId;
            UserId = services.GetRequiredService<ICurrentUserService>().UserId;
            CorrelationId = services.GetRequiredService<ICorrelationContext>().CorrelationId;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// An <see cref="ICurrentUserService"/> that answers only from <see cref="ScopedUserOverride"/>,
    /// which is exactly what the framework's impersonating decorator reduces to outside an HTTP
    /// request.
    /// </summary>
    private sealed class OverrideOnlyCurrentUserService(ScopedUserOverride userOverride) : ICurrentUserService
    {
        public System.Security.Claims.ClaimsPrincipal User =>
            userOverride.Principal ?? new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());

        public UserIdentifierType? UserId =>
            int.TryParse(
                User.FindFirst(MMCA.Common.Shared.Auth.AuthClaimTypes.Subject)?.Value,
                System.Globalization.CultureInfo.InvariantCulture,
                out var id)
                    ? id
                    : null;

        public string? Role => null;

        public T? GetClaimValue<T>(string claimType)
            where T : struct, IParsable<T> => null;
    }

    /// <summary>
    /// A SQLite-backed <see cref="ApplicationDbContext"/> mapping only the outbox table, without the
    /// SQL Server partial-index filters SQLite rejects.
    /// </summary>
    private sealed class RestoreTestDbContext(
        DbContextOptions options,
        IServiceProvider serviceProvider,
        IEntityConfigurationAssemblyProvider assemblyProvider)
        : ApplicationDbContext(options, serviceProvider, assemblyProvider, TestPhysicalDataSources.Sqlite())
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OutboxMessage>(entity =>
            {
                entity.ToTable("OutboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.Property(e => e.Payload).IsRequired();
                entity.Property(e => e.LastError).HasMaxLength(4000);
            });
            modelBuilder.Entity<RaisingAggregate>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedNever();
                entity.Property(e => e.RowVersion).IsConcurrencyToken();
            });
        }
    }
}
