using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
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

    private static readonly DataSourceKey DefaultSource = DataSourceKey.Default(DataSource.Sqlite);
    private static readonly DataSourceKey SecondSource = new(DataSource.Sqlite, "Helpdesk");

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
}
