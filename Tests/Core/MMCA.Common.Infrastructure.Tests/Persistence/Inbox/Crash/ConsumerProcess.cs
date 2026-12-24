using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Settings;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Persistence.Repositories.Factory;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Tests.Persistence.DataSources;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;
using Customer = MMCA.Common.Infrastructure.Tests.Persistence.DataSources.MultiSourceSqliteIntegrationTests.MultiSourceCustomer;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;
using Order = MMCA.Common.Infrastructure.Tests.Persistence.DataSources.MultiSourceSqliteIntegrationTests.MultiSourceOrder;
using OrderSaved = MMCA.Common.Infrastructure.Tests.Persistence.DataSources.MultiSourceSqliteIntegrationTests.MultiSourceTestEvent;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Inbox.Crash;

/// <summary>How the message handler makes its work durable.</summary>
public enum HandlerSave
{
    /// <summary><c>SaveChangesAsync</c>, one implicit transaction per database.</summary>
    Async,

    /// <summary><c>SaveChanges</c>.</summary>
    Sync,

    /// <summary>A save inside <c>ExecuteInTransactionAsync</c>, one commit per database.</summary>
    Transaction,
}

/// <summary>What the databases hold.</summary>
/// <param name="Orders">Orders the message handler wrote.</param>
/// <param name="Customers">Customers the domain event handler wrote.</param>
/// <param name="InboxRows">Inbox rows, that is, whether the message is marked processed.</param>
internal sealed record Durable(int Orders, int Customers, int InboxRows);

/// <summary>
/// One run of a consumer service: the real broker consumer, inbox, unit of work and context factory over
/// real SQLite files, with one handler built on <see cref="ScopedIntegrationEventHandlerBase{TIntegrationEvent}"/>.
/// A second instance over the same files is the service after a restart.
/// </summary>
internal sealed class ConsumerProcess : IAsyncDisposable
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private readonly ServiceProvider _root;
    private readonly DataSourceResolver _resolver;
    private readonly string _inboxSource;

    public ConsumerProcess(ConsumerDatabases files, HandlerSave save, CrashPoint? crash = null)
    {
        // Named after the database it shares, as a host with one database per service configures it. A second
        // logical name for the same file would also give one model cache key two meanings in this test run.
        _inboxSource = files.Inbox == files.Orders ? "SourceA" : "Messaging";

        var connectionStrings = new ConnectionStringSettings { SQLServerConnectionString = "Server=unused;" };
        var dataSources = new DataSourcesSettings(new Dictionary<string, DataSourceEntrySettings>(StringComparer.Ordinal)
        {
            ["SourceA"] = new() { SqliteConnectionString = ConsumerDatabases.ConnectionString(files.Orders) },
            ["SourceB"] = new() { SqliteConnectionString = ConsumerDatabases.ConnectionString(files.Customers) },
            [_inboxSource] = new() { SqliteConnectionString = ConsumerDatabases.ConnectionString(files.Inbox) },
        });
        _resolver = new DataSourceResolver(Options.Create(connectionStrings), dataSources, NullLogger<DataSourceResolver>.Instance);

        var assemblies = new TestAssembly();
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IDomainEventDispatcher>(new CustomerWriter(this));
        services.AddSingleton<IOutboxSignal, OutboxSignal>();
        services.AddSingleton<AuditSaveChangesInterceptor>();
        services.AddSingleton<DomainEventSaveChangesInterceptor>();
        services.AddSingleton<IDataSourceResolver>(_resolver);
        services.AddSingleton<IEntityDataSourceRegistry>(new EntityDataSourceRegistry(assemblies, _resolver));
        services.AddSingleton<IPhysicalDbContextFactory>(sp => new CrashingContextFactory(sp, _resolver, assemblies, crash));
        services.AddSingleton<ICurrentUserService>(
            new DeferredPermissionGate.FixedCurrentUserService(new System.Security.Claims.ClaimsPrincipal()));
        services.AddSingleton(Mock.Of<ITenantContext>());
        services.AddSingleton(Options.Create(new TenancySettings()));
        services.AddSingleton(Options.Create(new ApplicationSettings()));
        services.AddSingleton(Options.Create(new OutboxSettings { DataSource = DataSource.Sqlite, DatabaseName = _inboxSource }));
        services.AddScoped<IDbContextFactory, DbContextFactory>();
        services.AddScoped<IDataSourceService, DataSourceService>();
        services.AddScoped<IRepositoryFactory, RepositoryFactory>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IInboxStore, EfInboxStore>();
        services.AddScoped<IInboxRecorder, EfInboxRecorder>();
        _root = services.BuildServiceProvider();

        Handler = new PlaceOrderHandler(this, _root.GetRequiredService<IServiceScopeFactory>(), save);
    }

    public PlaceOrderHandler Handler { get; }

    private DataSourceKey Orders => _resolver.ResolveLogical(DataSource.Sqlite, "SourceA");

    private DataSourceKey Customers => _resolver.ResolveLogical(DataSource.Sqlite, "SourceB");

    private DataSourceKey Inbox => _resolver.ResolveLogical(DataSource.Sqlite, _inboxSource);

    /// <summary>Gets or sets the scope the message handler runs in, which the domain event handler shares.</summary>
    private IServiceProvider? HandlerScope { get; set; }

    public async Task CreateDatabasesAsync()
    {
        await using var scope = _root.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory>();
        foreach (var source in new[] { Orders, Customers, Inbox }.Distinct())
            await factory.GetDbContext(source).Database.EnsureCreatedAsync();
    }

    /// <summary>One delivery attempt, as the broker receive pipeline makes it: a fresh scope and a fresh consumer.</summary>
    public async Task DeliverAsync(PlaceOrder message)
    {
        await using var scope = _root.CreateAsyncScope();
        var consumer = new IntegrationEventConsumer<PlaceOrder>(
            [Handler],
            scope.ServiceProvider.GetRequiredService<IInboxStore>(),
            NullLogger<IntegrationEventConsumer<PlaceOrder>>.Instance,
            scope.ServiceProvider);

        await consumer.ConsumeAsync(message, NoHeaders, CancellationToken.None);
    }

    public async Task<Durable> ReadAsync(Guid messageId)
    {
        await using var scope = _root.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory>();
        return new Durable(
            await factory.GetDbContext(Orders).Set<Order>().CountAsync(),
            await factory.GetDbContext(Customers).Set<Customer>().CountAsync(),
            await factory.GetDbContext(Inbox).Set<InboxMessage>().CountAsync(m => m.MessageId == messageId));
    }

    public ValueTask DisposeAsync() => _root.DisposeAsync();

    /// <summary>The message.</summary>
    /// <param name="WithCustomer">Whether the order raises the domain event whose handler writes the customer.</param>
    public sealed record PlaceOrder(bool WithCustomer) : BaseIntegrationEvent;

    /// <summary>
    /// Writes the order, and is idempotent as every handler must be: the order is added once, and the
    /// event is raised on every run, because a run that died may not have reached its handler.
    /// </summary>
    internal sealed class PlaceOrderHandler(ConsumerProcess process, IServiceScopeFactory scopeFactory, HandlerSave save)
        : ScopedIntegrationEventHandlerBase<PlaceOrder>(scopeFactory, NullLogger.Instance)
    {
        public int Invocations { get; private set; }

        protected override async Task HandleScopedAsync(
            PlaceOrder integrationEvent,
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
            Invocations++;
            process.HandlerScope = services;

            var unitOfWork = services.GetRequiredService<IUnitOfWork>();
            if (save == HandlerSave.Transaction)
            {
                await unitOfWork.ExecuteInTransactionAsync<Result>(
                    async ct =>
                    {
                        await WriteOrderAsync(integrationEvent, services, ct);
                        await unitOfWork.SaveChangesAsync(ct);
                        return Result.Success();
                    },
                    cancellationToken);
                return;
            }

            await WriteOrderAsync(integrationEvent, services, cancellationToken);
            if (save == HandlerSave.Sync)
                SaveSynchronously(services);
            else
                await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private static void SaveSynchronously(IServiceProvider services) =>
            services.GetRequiredService<IDbContextFactory>().SaveChanges();

        private async Task WriteOrderAsync(PlaceOrder message, IServiceProvider services, CancellationToken cancellationToken)
        {
            var context = services.GetRequiredService<IDbContextFactory>().GetDbContext(process.Orders);
            var order = await context.Set<Order>().SingleOrDefaultAsync(o => o.Id == 1, cancellationToken);
            if (order is null)
            {
                order = new Order { Id = 1, Name = "Order-1", CustomerId = 1 };
                context.Add(order);
            }

            if (message.WithCustomer)
                order.Enqueue(new OrderSaved());
        }
    }

    /// <summary>
    /// Stands in for the registered domain event handlers: adds the customer through the unit of work of
    /// the scope that is saving, and leaves the save to it.
    /// </summary>
    private sealed class CustomerWriter(ConsumerProcess process) : IDomainEventDispatcher
    {
        public async Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
        {
            if (!domainEvents.OfType<OrderSaved>().Any())
                return;

            var context = process.HandlerScope!.GetRequiredService<IDbContextFactory>().GetDbContext(process.Customers);
            if (!await context.Set<Customer>().AnyAsync(c => c.Id == 1, cancellationToken))
                context.Add(new Customer { Id = 1, Name = "Customer-1" });
        }
    }

    /// <summary>The framework's SQLite context, with the crash point observing its saves and commits.</summary>
    private sealed class CrashingContextFactory(
        IServiceProvider services,
        IDataSourceResolver resolver,
        IEntityConfigurationAssemblyProvider assemblies,
        CrashPoint? crash) : IPhysicalDbContextFactory
    {
        public ApplicationDbContext Create(DataSourceKey key) => Create(key, resolver.GetPhysical(key));

        public ApplicationDbContext Create(DataSourceKey key, PhysicalDataSource physicalDataSource)
        {
            // EF warns, and this suite throws, once a process holds twenty cached service providers: contexts
            // with an extra interceptor get their own, so they stay out of the cache other tests share.
            var options = new DbContextOptionsBuilder<SqliteDbContext>().EnableServiceProviderCaching(false);
            if (crash is not null)
                options.AddInterceptors(crash);

            return new SqliteDbContext(options.Options, services, assemblies, physicalDataSource);
        }
    }

    private sealed class TestAssembly : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<System.Reflection.Assembly> GetConfigurationAssemblies() =>
            [typeof(MultiSourceSqliteIntegrationTests).Assembly];
    }
}
