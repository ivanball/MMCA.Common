using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.TestDoubles;

/// <summary>
/// The entity the owner-routed tests name as the owner of a message. The registry double maps it to
/// <see cref="OwnerRouting.OwnerKey"/>, a source distinct from the configured one.
/// </summary>
public sealed class RoutedOwner;

/// <summary>An entity no entity type configuration registers, so the registry does not know it.</summary>
public sealed class UnregisteredOwner;

/// <summary>An entity whose source is non-relational (<see cref="OwnerRouting.NonRelationalKey"/>).</summary>
public sealed class NonRelationalOwner;

/// <summary>An integration event the owner-routed tests publish.</summary>
public sealed class OwnerRoutedEvent : IIntegrationEvent
{
    public DateTime DateOccurred { get; init; } = DateTime.UtcNow;

    public Guid MessageId { get; init; } = Guid.NewGuid();
}

/// <summary>
/// Keys and helpers shared by the owner-routed outbox and deferred-command tests (gaps wave
/// 2026-12-21, items 1 and 17): one configured source, one owner source and one non-relational
/// owner source, each backed by its own context so a test can see which one received a row.
/// </summary>
internal static class OwnerRouting
{
    /// <summary>The configured target: the settings name SQLite, and the default resolver maps any name to Default.</summary>
    public static readonly DataSourceKey ConfiguredKey = DataSourceKey.Default(DataSource.Sqlite);

    /// <summary>The source that owns <see cref="RoutedOwner"/>.</summary>
    public static readonly DataSourceKey OwnerKey = new(DataSource.Sqlite, "Owners");

    /// <summary>The non-relational source that owns <see cref="NonRelationalOwner"/>.</summary>
    public static readonly DataSourceKey NonRelationalKey = new(DataSource.CosmosDB, "Catalog");

    /// <summary>A registry that knows <see cref="RoutedOwner"/> and <see cref="NonRelationalOwner"/> and nothing else.</summary>
    public static OwnerDataSourceRegistry Registry() => new(new Dictionary<Type, DataSourceKey>
    {
        [typeof(RoutedOwner)] = OwnerKey,
        [typeof(NonRelationalOwner)] = NonRelationalKey,
    });

    /// <summary>A context factory that hands out one context per key.</summary>
    public static Mock<IDbContextFactory> Factory(
        ApplicationDbContext configured,
        ApplicationDbContext owner,
        ApplicationDbContext nonRelational)
    {
        var factory = new Mock<IDbContextFactory>();
        factory.Setup(f => f.GetDbContext(ConfiguredKey)).Returns(configured);
        factory.Setup(f => f.GetDbContext(OwnerKey)).Returns(owner);
        factory.Setup(f => f.GetDbContext(NonRelationalKey)).Returns(nonRelational);
        return factory;
    }

    /// <summary>
    /// The declaring types of the methods an implementation maps the named interface member to, one
    /// per overload. A default interface member that is not overridden maps to the interface itself.
    /// </summary>
    public static IReadOnlyList<Type?> SlotOwners(Type implementation, Type contract, string member)
    {
        var map = implementation.GetInterfaceMap(contract);
        return [.. map.InterfaceMethods
            .Select((method, index) => (Method: method, Target: map.TargetMethods[index]))
            .Where(slot => string.Equals(slot.Method.Name, member, StringComparison.Ordinal))
            .Select(slot => slot.Target.DeclaringType)];
    }

    /// <summary>The outbox rows a context holds, read without tracking.</summary>
    public static Task<List<OutboxMessage>> OutboxRowsAsync(ApplicationDbContext context) =>
        context.Set<OutboxMessage>().AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);

    /// <summary>The deferred-command rows a context holds, read without tracking.</summary>
    public static Task<List<InternalCommandMessage>> CommandRowsAsync(ApplicationDbContext context) =>
        context.Set<InternalCommandMessage>().AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
}

/// <summary>
/// An <see cref="IEntityDataSourceRegistry"/> over a fixed owner map that answers a type it does not
/// know exactly as the real <see cref="EntityDataSourceRegistry"/> does: <see cref="GetDataSourceKey(Type)"/>
/// throws <see cref="InvalidOperationException"/>, <see cref="TryGetDataSourceKey"/> returns false.
/// </summary>
/// <param name="owners">The entity types this registry knows, with their sources.</param>
internal sealed class OwnerDataSourceRegistry(IReadOnlyDictionary<Type, DataSourceKey> owners) : IEntityDataSourceRegistry
{
    public DataSourceKey GetDataSourceKey(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        return GetDataSourceKey(entityType.FullName!);
    }

    public DataSourceKey GetDataSourceKey(string entityFullName) =>
        TryGetDataSourceKey(entityFullName, out var key)
            ? key
            : throw new InvalidOperationException(
                $"DataSource not defined for {entityFullName}. " +
                "Ensure an entity type configuration (EntityTypeConfigurationSQLServer/PostgreSQL/Cosmos/Sqlite) exists " +
                "for the entity in a discovered configuration assembly.");

    public bool TryGetDataSourceKey(string entityFullName, out DataSourceKey key)
    {
        foreach (var (type, source) in owners)
        {
            if (string.Equals(type.FullName, entityFullName, StringComparison.Ordinal))
            {
                key = source;
                return true;
            }
        }

        key = default;
        return false;
    }

    public IReadOnlyCollection<DataSourceKey> GetPhysicalSourcesInUse() => [.. owners.Values.Distinct()];
}

/// <summary>
/// A relational (SQLite) context mapping the outbox and the deferred-command tables, each instance
/// over its own in-memory database, so two instances stand for two distinguishable sources.
/// </summary>
internal sealed class OwnerRoutingRelationalContext : ApplicationDbContext
{
    private OwnerRoutingRelationalContext(DbContextOptions<OwnerRoutingRelationalContext> options, IServiceProvider serviceProvider)
        : base(options, serviceProvider, new NoConfigurationAssemblies(), TestPhysicalDataSources.Sqlite())
    {
    }

    public static OwnerRoutingRelationalContext Create()
    {
        var options = new DbContextOptionsBuilder<OwnerRoutingRelationalContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        var context = new OwnerRoutingRelationalContext(options, OwnerRoutingContextServices.Build());
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return context;
    }

    /// <summary>
    /// A context whose database cannot be opened, so every statement fails as it does against a server
    /// that is down.
    /// </summary>
    /// <param name="retries">
    /// Whether the context runs under a retrying execution strategy: EF then reports the failure as
    /// <see cref="RetryLimitExceededException"/>, as SQL Server and PostgreSQL hosts see it.
    /// </param>
    public static OwnerRoutingRelationalContext CreateUnreachable(bool retries)
    {
        var missing = Path.Combine(Path.GetTempPath(), $"mmca-missing-{Guid.NewGuid():N}", "missing.db");
        var options = new DbContextOptionsBuilder<OwnerRoutingRelationalContext>()
            .UseSqlite(
                $"Data Source={missing};Mode=ReadOnly",
                sqlite =>
                {
                    if (retries)
                    {
                        sqlite.ExecutionStrategy(static dependencies => new RetryOnceStrategy(dependencies));
                    }
                })
            .Options;

        return new OwnerRoutingRelationalContext(options, OwnerRoutingContextServices.Build());
    }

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

        modelBuilder.Entity<InternalCommandMessage>(entity =>
        {
            entity.ToTable("InternalCommands");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CommandType).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Payload).IsRequired();
            entity.Property(e => e.LastError).HasMaxLength(4000);
            entity.Property(e => e.UserRoles).HasMaxLength(512);
        });
    }
}

/// <summary>Retries every database failure once, with no delay, then gives up.</summary>
internal sealed class RetryOnceStrategy(ExecutionStrategyDependencies dependencies)
    : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
{
    protected override bool ShouldRetryOn(Exception exception) => exception is DbException;

    protected override TimeSpan? GetNextDelay(Exception lastException) =>
        base.GetNextDelay(lastException) is null ? null : TimeSpan.Zero;
}

/// <summary>
/// A context keyed to the Cosmos engine (non-relational; the store underneath is SQLite) that maps
/// neither framework table, exactly as <c>CosmosDbContext</c> ignores both.
/// </summary>
internal sealed class OwnerRoutingNonRelationalContext : ApplicationDbContext
{
    private OwnerRoutingNonRelationalContext(DbContextOptions<OwnerRoutingNonRelationalContext> options, IServiceProvider serviceProvider)
        : base(options, serviceProvider, new NoConfigurationAssemblies(), TestPhysicalDataSources.Cosmos())
    {
    }

    public static OwnerRoutingNonRelationalContext Create()
    {
        var options = new DbContextOptionsBuilder<OwnerRoutingNonRelationalContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        var context = new OwnerRoutingNonRelationalContext(options, OwnerRoutingContextServices.Build());
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return context;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Maps nothing: no outbox, no deferred-command table.
    }
}

/// <summary>The services an <see cref="ApplicationDbContext"/> resolves its interceptors from.</summary>
internal static class OwnerRoutingContextServices
{
    public static ServiceProvider Build()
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
    }
}

/// <summary>An assembly provider with no configuration assemblies.</summary>
internal sealed class NoConfigurationAssemblies : IEntityConfigurationAssemblyProvider
{
    public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [];
}
