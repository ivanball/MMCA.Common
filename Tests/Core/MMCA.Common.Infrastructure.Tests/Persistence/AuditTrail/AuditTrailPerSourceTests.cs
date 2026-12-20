using System.Reflection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail;

/// <summary>
/// The audit history of an entity is read from, and explicit events are written to, the database
/// that holds the entity: when the entity data source registry knows the entity type name, its key
/// picks the context; otherwise (no registry, or an unregistered name) the configured Default
/// source is used, as before. Two SQLite databases hold different rows for the same entity type and
/// key, so the rows that come back say which database was used.
/// </summary>
public sealed class AuditTrailPerSourceTests : IDisposable
{
    private const string RegisteredType = "MMCA.Tests.PerSource.Ticket";
    private const string UnregisteredType = "MMCA.Tests.PerSource.Unregistered";
    private const string NoTrailHomeType = "MMCA.Tests.PerSource.NoTrailHome";

    private static readonly DataSourceKey DefaultSource = DataSourceKey.Default(DataSource.Sqlite);
    private static readonly DataSourceKey SecondSource = new(DataSource.Sqlite, "Helpdesk");
    private static readonly DataSourceKey NoTrailSource = new(DataSource.Sqlite, "NoTrail");

    private readonly FakeTimeProvider _timeProvider = AuditTrailTestHarness.CreateTimeProvider();
    private readonly AuditTrailTestContext _defaultContext;
    private readonly AuditTrailTestContext _secondContext;
    private readonly Mock<IDbContextFactory> _dbContextFactory = new();
    private readonly Mock<IEntityDataSourceRegistry> _registry = new();

    public AuditTrailPerSourceTests()
    {
        _defaultContext = AuditTrailTestContext.Create(_timeProvider);
        _secondContext = AuditTrailTestContext.Create(_timeProvider);

        _dbContextFactory.Setup(f => f.GetDbContext(DefaultSource)).Returns(_defaultContext);
        _dbContextFactory.Setup(f => f.GetDbContext(SecondSource)).Returns(_secondContext);

        var registeredKey = SecondSource;
        _registry.Setup(r => r.TryGetDataSourceKey(RegisteredType, out registeredKey)).Returns(true);
    }

    public void Dispose()
    {
        _defaultContext.Dispose();
        _secondContext.Dispose();
    }

    // -- Reader --
    [Fact]
    public async Task Reader_RegisteredEntityType_IsReadFromItsOwnDatabase()
    {
        await SeedBothAsync(RegisteredType);

        var rows = await CreateReader(_registry.Object)
            .GetForEntityAsync(RegisteredType, "1", cancellationToken: TestContext.Current.CancellationToken);

        rows.Select(r => r.PropertyName).Should().Equal(
            ["held-in-second"],
            "the history of an entity lives in the database that holds the entity, not in Default");
    }

    [Fact]
    public async Task Reader_UnregisteredEntityType_IsReadFromTheConfiguredDefault()
    {
        await SeedBothAsync(UnregisteredType);

        var rows = await CreateReader(_registry.Object)
            .GetForEntityAsync(UnregisteredType, "1", cancellationToken: TestContext.Current.CancellationToken);

        rows.Select(r => r.PropertyName).Should().Equal("held-in-default");
    }

    [Fact]
    public async Task Reader_WithoutARegistry_IsReadFromTheConfiguredDefault()
    {
        await SeedBothAsync(RegisteredType);

        var rows = await CreateReader(entityDataSources: null)
            .GetForEntityAsync(RegisteredType, "1", cancellationToken: TestContext.Current.CancellationToken);

        rows.Select(r => r.PropertyName).Should().Equal("held-in-default");
    }

    // -- Writer --
    [Fact]
    public async Task Writer_RegisteredEntityType_WritesTheRowToItsOwnDatabase()
    {
        await CreateWriter(_registry.Object)
            .RecordAsync(RegisteredType, "7", "Restored", actorId: 9, TestContext.Current.CancellationToken);

        (await _secondContext.TrailRows.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken))
            .Should().ContainSingle(r => r.EntityType == RegisteredType && r.EntityKey == "7" && r.Operation == "Restored");
        (await _defaultContext.TrailRows.AsNoTracking().CountAsync(TestContext.Current.CancellationToken))
            .Should().Be(0, "the event row belongs beside the entity it describes");
    }

    [Fact]
    public async Task Writer_UnregisteredEntityType_WritesTheRowToTheConfiguredDefault()
    {
        await CreateWriter(_registry.Object)
            .RecordAsync(UnregisteredType, "7", "Restored", actorId: 9, TestContext.Current.CancellationToken);

        (await _defaultContext.TrailRows.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken))
            .Should().ContainSingle(r => r.EntityType == UnregisteredType && r.EntityKey == "7");
        (await _secondContext.TrailRows.AsNoTracking().CountAsync(TestContext.Current.CancellationToken))
            .Should().Be(0);
    }

    // -- Registered, but the entity's own database has no trail table --
    [Fact]
    public async Task Reader_RegisteredEntityTypeWhoseDatabaseHasNoTrailTable_IsReadFromTheConfiguredDefault()
    {
        await using var noTrailHome = NoTrailContext.Create();
        RegisterNoTrailHome(noTrailHome);
        await SeedBothAsync(NoTrailHomeType);

        var rows = await CreateReader(_registry.Object)
            .GetForEntityAsync(NoTrailHomeType, "1", cancellationToken: TestContext.Current.CancellationToken);

        rows.Select(r => r.PropertyName).Should().Equal(
            ["held-in-default"],
            "an entity whose own database carries no trail table has its history in the configured Default");
    }

    [Fact]
    public async Task Writer_RegisteredEntityTypeWhoseDatabaseHasNoTrailTable_WritesTheRowToTheConfiguredDefault()
    {
        await using var noTrailHome = NoTrailContext.Create();
        RegisterNoTrailHome(noTrailHome);

        await CreateWriter(_registry.Object)
            .RecordAsync(NoTrailHomeType, "7", "Restored", actorId: 9, TestContext.Current.CancellationToken);

        (await _defaultContext.TrailRows.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken))
            .Should().ContainSingle(
                r => r.EntityType == NoTrailHomeType && r.EntityKey == "7" && r.Operation == "Restored",
                "an entity whose own database carries no trail table has its events recorded in the configured Default");
        (await _secondContext.TrailRows.AsNoTracking().CountAsync(TestContext.Current.CancellationToken))
            .Should().Be(0);
        noTrailHome.ChangeTracker.Entries().Should().BeEmpty("nothing may be staged on a context with no trail table");
    }

    // -- Neither the entity's own database nor Default has a trail table --
    [Fact]
    public async Task Reader_NoTrailTableInTheEntityDatabaseOrDefault_ReturnsAnEmptyList()
    {
        await using var noTrailHome = NoTrailContext.Create();
        await using var noTrailDefault = NoTrailContext.Create();
        RegisterNoTrailHome(noTrailHome);
        var factory = CreateFactory(noTrailHome, noTrailDefault);

        var rows = await new AuditTrailReader(factory, new DefaultDataSourceResolver(), EnabledSettings(), _registry.Object)
            .GetForEntityAsync(NoTrailHomeType, "1", cancellationToken: TestContext.Current.CancellationToken);

        rows.Should().BeEmpty("with no trail table anywhere there is no history to read");
    }

    [Fact]
    public async Task Writer_NoTrailTableInTheEntityDatabaseOrDefault_RecordsNothingAndDoesNotThrow()
    {
        await using var noTrailHome = NoTrailContext.Create();
        await using var noTrailDefault = NoTrailContext.Create();
        RegisterNoTrailHome(noTrailHome);
        var factory = CreateFactory(noTrailHome, noTrailDefault);
        var writer = new AuditTrailWriter(factory, new DefaultDataSourceResolver(), EnabledSettings(), _timeProvider, _registry.Object);

        var record = () => writer.RecordAsync(NoTrailHomeType, "7", "Restored", actorId: 9, TestContext.Current.CancellationToken);

        await record.Should().NotThrowAsync("with no trail table anywhere the event is dropped, not failed");
        noTrailHome.ChangeTracker.Entries().Should().BeEmpty();
        noTrailDefault.ChangeTracker.Entries().Should().BeEmpty();
        (await _defaultContext.TrailRows.AsNoTracking().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        (await _secondContext.TrailRows.AsNoTracking().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>
    /// Registers <see cref="NoTrailHomeType"/> to <see cref="NoTrailSource"/> and points the shared
    /// factory at <paramref name="noTrailHome"/> for that key.
    /// </summary>
    private void RegisterNoTrailHome(NoTrailContext noTrailHome)
    {
        var noTrailKey = NoTrailSource;
        _registry.Setup(r => r.TryGetDataSourceKey(NoTrailHomeType, out noTrailKey)).Returns(true);
        _dbContextFactory.Setup(f => f.GetDbContext(NoTrailSource)).Returns(noTrailHome);
    }

    /// <summary>A factory in which neither the entity's own source nor Default maps the trail table.</summary>
    private static IDbContextFactory CreateFactory(NoTrailContext noTrailHome, NoTrailContext noTrailDefault)
    {
        var factory = new Mock<IDbContextFactory>();
        factory.Setup(f => f.GetDbContext(NoTrailSource)).Returns(noTrailHome);
        factory.Setup(f => f.GetDbContext(DefaultSource)).Returns(noTrailDefault);
        return factory.Object;
    }

    private static IOptions<AuditTrailSettings> EnabledSettings() =>
        Options.Create(new AuditTrailSettings { Enabled = true, DataSource = DataSource.Sqlite });

    private AuditTrailReader CreateReader(IEntityDataSourceRegistry? entityDataSources) =>
        new(_dbContextFactory.Object, new DefaultDataSourceResolver(), EnabledSettings(), entityDataSources);

    private AuditTrailWriter CreateWriter(IEntityDataSourceRegistry? entityDataSources) =>
        new(_dbContextFactory.Object, new DefaultDataSourceResolver(), EnabledSettings(), _timeProvider, entityDataSources);

    /// <summary>Seeds one row for the same entity type and key in each database, each naming its home.</summary>
    private async Task SeedBothAsync(string entityType)
    {
        await SeedAsync(_defaultContext, entityType, "held-in-default");
        await SeedAsync(_secondContext, entityType, "held-in-second");
    }

    private static async Task SeedAsync(AuditTrailTestContext context, string entityType, string marker)
    {
        context.TrailRows.Add(new AuditTrailEntry
        {
            EntityType = entityType,
            EntityKey = "1",
            PropertyName = marker,
            Operation = "Modified",
            ChangedOn = AuditTrailTestHarness.EpochUtc,
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A relational context whose model has no <see cref="AuditTrailEntry"/>: a database built with
    /// the trail off. It maps one ordinary entity so the model is not empty.
    /// </summary>
    private sealed class NoTrailContext : ApplicationDbContext
    {
        private NoTrailContext(DbContextOptions<NoTrailContext> options, IServiceProvider serviceProvider)
            : base(options, serviceProvider, new NullAssemblyProvider(), TestPhysicalDataSources.Sqlite())
        {
        }

        public static NoTrailContext Create()
        {
            var services = new ServiceCollection();
            services.AddSingleton(new AuditSaveChangesInterceptor(TimeProvider.System));
            services.AddSingleton(_ =>
            {
                var dispatcher = new Mock<IDomainEventDispatcher>();
                var logger = new Mock<ILogger<DomainEventSaveChangesInterceptor>>();
                var outboxSignal = new Mock<IOutboxSignal>();
                return new DomainEventSaveChangesInterceptor(dispatcher.Object, logger.Object, outboxSignal.Object, timeProvider: TimeProvider.System);
            });
            services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());

            var options = new DbContextOptionsBuilder<NoTrailContext>()
                .UseSqlite("DataSource=:memory:")
                .Options;

            var context = new NoTrailContext(options, services.BuildServiceProvider());
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);

            modelBuilder.Entity<PlainThing>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedNever();
            });
        }
    }

    private sealed class NullAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [];
    }
}
