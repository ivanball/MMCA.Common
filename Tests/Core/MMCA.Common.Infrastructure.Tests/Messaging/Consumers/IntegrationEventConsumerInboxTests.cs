using System.Reflection;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Messaging.Consumers;

/// <summary>
/// G4-1 end to end: <see cref="IntegrationEventConsumer{TEvent}"/> over the real
/// <see cref="EfInboxStore"/> and a SQLite database, one DI scope per delivery attempt exactly as the
/// broker receive pipeline opens them. The inbox is keyed per HANDLER, so a redelivery after one
/// handler failed re-runs only the handlers that have not succeeded yet, and a handler built on
/// <see cref="ScopedIntegrationEventHandlerBase{TIntegrationEvent}"/> records its own row in its own
/// transaction.
/// </summary>
public sealed class IntegrationEventConsumerInboxTests : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _root;

    public IntegrationEventConsumerInboxTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_connection);
        services.AddScoped(sp => InboxHarnessContext.Create(sp.GetRequiredService<SqliteConnection>()));
        services.AddScoped(sp =>
        {
            var context = sp.GetRequiredService<InboxHarnessContext>();
            var factory = new Mock<IDbContextFactory>();
            factory.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(context);
            return factory.Object;
        });
        services.AddSingleton(Mock.Of<IDataSourceResolver>(r =>
            r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()) == DataSourceKey.Default(DataSource.Sqlite)));
        services.AddSingleton(Options.Create(new OutboxSettings()));
        services.AddSingleton<ICurrentUserService>(
            new DeferredPermissionGate.FixedCurrentUserService(new System.Security.Claims.ClaimsPrincipal()));
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddScoped<IInboxStore, EfInboxStore>();
        services.AddScoped<IInboxRecorder, EfInboxRecorder>();
        _root = services.BuildServiceProvider();

        using var scope = _root.CreateScope();
        scope.ServiceProvider.GetRequiredService<InboxHarnessContext>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        _root.Dispose();
        _connection.Dispose();
    }

    // -- T: two handlers, the second throws on the first delivery --
    [Fact]
    public async Task Redelivery_AfterTheSecondHandlerFailed_RunsOnlyTheSecondHandler()
    {
        var evt = new HarnessEvent();
        var first = new CountingHandler();
        var second = new FailsOnceHandler();

        var firstDelivery = async () => await DeliverAsync(evt, first, second);
        await firstDelivery.Should().ThrowAsync<InvalidOperationException>("the broker pipeline retries on a throw");

        await DeliverAsync(evt, first, second);

        first.Invocations.Should().Be(1, "the first handler already succeeded and is recorded, so the redelivery skips it");
        second.Invocations.Should().Be(2, "the failed handler is the one the redelivery is for");
    }

    // -- T: a handler whose own transaction rolls back leaves no inbox row for it --
    [Fact]
    public async Task ScopedHandlerWhoseTransactionRollsBack_LeavesNoInboxRow()
    {
        var evt = new HarnessEvent();
        var handler = new RollingBackScopedHandler(_root.GetRequiredService<IServiceScopeFactory>());

        var delivery = async () => await DeliverAsync(evt, handler);
        await delivery.Should().ThrowAsync<InvalidOperationException>();

        (await InboxRowCountAsync(evt.MessageId)).Should().Be(
            0, "the row was staged in the handler's own unit of work, so the rollback took it too");
    }

    [Fact]
    public async Task ScopedHandlerThatSaves_CommitsItsInboxRowInTheSameSave()
    {
        // The atomic path: the row is in the database the instant the handler's own save returns,
        // before the consumer gets control back, so no crash window separates the two.
        var evt = new HarnessEvent();
        var handler = new SavingScopedHandler(_root.GetRequiredService<IServiceScopeFactory>(), this);

        await DeliverAsync(evt, handler);

        handler.InboxRowsRightAfterItsSave.Should().Be(1);
        (await InboxRowCountAsync(evt.MessageId)).Should().Be(1, "the consumer's own record absorbs the row the handler committed");
    }

    [Fact]
    public async Task ScopedHandlerThatSavesThenThrows_LeavesNoInboxRow_AndTheRedeliveryRunsItAgain()
    {
        // The at-least-once contract is "a failed handler runs again". Its first save committed the
        // staged row with its partial writes; the failure must take the row back out, or the
        // redelivery would skip a handler that never finished.
        var evt = new HarnessEvent();
        var handler = new SavesThenFailsOnceScopedHandler(_root.GetRequiredService<IServiceScopeFactory>());

        var firstDelivery = async () => await DeliverAsync(evt, handler);
        await firstDelivery.Should().ThrowAsync<InvalidOperationException>();

        (await InboxRowCountAsync(evt.MessageId)).Should().Be(
            0, "the row the handler's save committed is revoked when the handler fails afterwards");

        await DeliverAsync(evt, handler);

        handler.Invocations.Should().Be(2, "the redelivery runs the failed handler again");
        (await InboxRowCountAsync(evt.MessageId)).Should().Be(1, "and records it once it succeeds");
    }

    [Fact]
    public async Task LegacyMessageWideRow_SkipsEveryHandler()
    {
        // A row written before the upgrade (empty consumer) meant the whole message was processed.
        var evt = new HarnessEvent();
        await using (var context = InboxHarnessContext.Create(_connection))
        {
            context.Set<InboxMessage>().Add(new InboxMessage
            {
                MessageId = evt.MessageId,
                EventType = nameof(HarnessEvent),
                Consumer = string.Empty,
            });
            await context.SaveChangesAsync();
        }

        var first = new CountingHandler();
        var second = new FailsOnceHandler();

        await DeliverAsync(evt, first, second);

        first.Invocations.Should().Be(0);
        second.Invocations.Should().Be(0, "an upgrade must not re-run a message the old inbox already recorded");
    }

    [Fact]
    public async Task AHandlerIsRecordedUnderItsDeclaredConsumerName()
    {
        var evt = new HarnessEvent();

        await DeliverAsync(evt, new NamedHandler());

        await using var context = InboxHarnessContext.Create(_connection);
        (await context.Set<InboxMessage>().SingleAsync(m => m.MessageId == evt.MessageId)).Consumer.Should().Be(
            NamedHandler.ConsumerName,
            "the attribute is what keeps the key stable across a class rename");
    }

    /// <summary>One delivery attempt: a fresh scope, a fresh consumer, the given handlers.</summary>
    private async Task DeliverAsync(HarnessEvent evt, params IIntegrationEventHandler<HarnessEvent>[] handlers)
    {
        await using var scope = _root.CreateAsyncScope();
        var consumer = new IntegrationEventConsumer<HarnessEvent>(
            handlers,
            scope.ServiceProvider.GetRequiredService<IInboxStore>(),
            NullLogger<IntegrationEventConsumer<HarnessEvent>>.Instance,
            scope.ServiceProvider);

        await consumer.ConsumeAsync(evt, NoHeaders, CancellationToken.None);
    }

    private async Task<int> InboxRowCountAsync(Guid messageId)
    {
        await using var context = InboxHarnessContext.Create(_connection);
        return await context.Set<InboxMessage>().CountAsync(m => m.MessageId == messageId);
    }

    public sealed record HarnessEvent : BaseIntegrationEvent;

    /// <summary>A plain singleton-style handler that counts its invocations.</summary>
    private sealed class CountingHandler : IIntegrationEventHandler<HarnessEvent>
    {
        public int Invocations { get; private set; }

        public Task HandleAsync(HarnessEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            Invocations++;
            return Task.CompletedTask;
        }
    }

    /// <summary>A handler that pins its inbox identity with the attribute.</summary>
    [InboxConsumerName(ConsumerName)]
    private sealed class NamedHandler : IIntegrationEventHandler<HarnessEvent>
    {
        public const string ConsumerName = "Tests.Harness.NamedHandler";

        public Task HandleAsync(HarnessEvent integrationEvent, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    /// <summary>Throws on its first invocation and succeeds afterwards.</summary>
    private sealed class FailsOnceHandler : IIntegrationEventHandler<HarnessEvent>
    {
        public int Invocations { get; private set; }

        public Task HandleAsync(HarnessEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            Invocations++;
            return Invocations == 1
                ? Task.FromException(new InvalidOperationException("transient failure"))
                : Task.CompletedTask;
        }
    }

    /// <summary>Writes inside its own transaction, rolls it back, and fails the delivery.</summary>
    private sealed class RollingBackScopedHandler(IServiceScopeFactory scopeFactory)
        : ScopedIntegrationEventHandlerBase<HarnessEvent>(scopeFactory, NullLogger.Instance)
    {
        protected override async Task HandleScopedAsync(
            HarnessEvent integrationEvent,
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
            var context = services.GetRequiredService<InboxHarnessContext>();
            context.Add(new HandlerWrite { Id = Guid.NewGuid() });

            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.RollbackAsync(cancellationToken);

            throw new InvalidOperationException("business rule failed after the save");
        }
    }

    /// <summary>
    /// Saves through its own scope (committing its staged inbox row), then fails on its first
    /// invocation only: the partial-work case.
    /// </summary>
    private sealed class SavesThenFailsOnceScopedHandler(IServiceScopeFactory scopeFactory)
        : ScopedIntegrationEventHandlerBase<HarnessEvent>(scopeFactory, NullLogger.Instance)
    {
        public int Invocations { get; private set; }

        protected override async Task HandleScopedAsync(
            HarnessEvent integrationEvent,
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
            Invocations++;
            var context = services.GetRequiredService<InboxHarnessContext>();
            context.Add(new HandlerWrite { Id = Guid.NewGuid() });
            await context.SaveChangesAsync(cancellationToken);

            if (Invocations == 1)
                throw new InvalidOperationException("failed after the save");
        }
    }

    /// <summary>Writes and saves through its own scope, then reports what the database already holds.</summary>
    private sealed class SavingScopedHandler(IServiceScopeFactory scopeFactory, IntegrationEventConsumerInboxTests owner)
        : ScopedIntegrationEventHandlerBase<HarnessEvent>(scopeFactory, NullLogger.Instance)
    {
        public int InboxRowsRightAfterItsSave { get; private set; } = -1;

        protected override async Task HandleScopedAsync(
            HarnessEvent integrationEvent,
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
            var context = services.GetRequiredService<InboxHarnessContext>();
            context.Add(new HandlerWrite { Id = Guid.NewGuid() });
            await context.SaveChangesAsync(cancellationToken);

            InboxRowsRightAfterItsSave = await owner.InboxRowCountAsync(integrationEvent.MessageId);
        }
    }

    /// <summary>A row a handler writes, so its save has something of its own to commit.</summary>
    public sealed class HandlerWrite
    {
        public Guid Id { get; init; }
    }

    /// <summary>
    /// A context mapping the inbox the way production does (the unique index included) plus the
    /// handlers' own table, over one shared in-memory SQLite connection.
    /// </summary>
    private sealed class InboxHarnessContext : ApplicationDbContext
    {
        private InboxHarnessContext(DbContextOptions<InboxHarnessContext> options, IServiceProvider serviceProvider)
            : base(options, serviceProvider, new NoAssemblies(), TestPhysicalDataSources.Sqlite())
        {
        }

        public static InboxHarnessContext Create(SqliteConnection connection)
        {
            var options = new DbContextOptionsBuilder<InboxHarnessContext>().UseSqlite(connection).Options;
            return new InboxHarnessContext(options, ContextServices.Value);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<InboxMessage>(entity =>
            {
                entity.ToTable("InboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.Property(e => e.Consumer).IsRequired().HasMaxLength(256).HasDefaultValue(string.Empty);
                entity.HasIndex(e => new { e.MessageId, e.Consumer }).IsUnique();
            });
            modelBuilder.Entity<HandlerWrite>(entity => entity.HasKey(e => e.Id));
        }

        private static readonly Lazy<IServiceProvider> ContextServices = new(() =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(new AuditSaveChangesInterceptor(TimeProvider.System));
            services.AddSingleton(_ => new DomainEventSaveChangesInterceptor(
                Mock.Of<IDomainEventDispatcher>(),
                NullLogger<DomainEventSaveChangesInterceptor>.Instance,
                Mock.Of<IOutboxSignal>(),
                timeProvider: TimeProvider.System));
            services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
            return services.BuildServiceProvider();
        });
    }

    private sealed class NoAssemblies : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [];
    }
}
