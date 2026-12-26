using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Configuration;

public sealed class EntityTypeConfigurationTests : IDisposable
{
    private readonly SqliteConnection _connection;

    public EntityTypeConfigurationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public void SqliteConfig_Configure_SetsTableNameAndKey()
    {
        var options = new DbContextOptionsBuilder<SqliteTestDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var context = new SqliteTestDbContext(options);
        context.Database.EnsureCreated();

        var entityType = context.Model.FindEntityType(typeof(SqliteTestEntity));
        entityType.Should().NotBeNull();
        entityType!.GetTableName().Should().Be(nameof(SqliteTestEntity));
        entityType.FindPrimaryKey()!.Properties.Should().ContainSingle().Which.Name.Should().Be(nameof(SqliteTestEntity.Id));
    }

    [Fact]
    public void SqliteConfig_Configure_SetsValueGeneratedNever_WhenNoAttribute()
    {
        var options = new DbContextOptionsBuilder<SqliteTestDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var context = new SqliteTestDbContext(options);
        context.Database.EnsureCreated();

        var entityType = context.Model.FindEntityType(typeof(SqliteTestEntity));
        var idProperty = entityType!.FindProperty(nameof(SqliteTestEntity.Id));
        idProperty.Should().NotBeNull();
        idProperty!.ValueGenerated.Should().Be(ValueGenerated.Never, "EF's own default for an integer key is to let the database number it");
    }

    // -- Test entity (no IdValueGenerated attribute, so ValueGeneratedNever) --
    public sealed class SqliteTestEntity : AuditableAggregateRootEntity<int>
    {
        public string Name { get; set; } = string.Empty;
    }

    // -- Concrete Sqlite configuration --
    public sealed class SqliteTestEntityConfig
        : EntityTypeConfigurationSqlite<SqliteTestEntity, int>;

    // -- Test DbContext using the Sqlite configuration --
    public sealed class SqliteTestDbContext(DbContextOptions options)
        : DbContext(options)
    {
        public DbSet<SqliteTestEntity> SqliteTestEntities => Set<SqliteTestEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var config = new SqliteTestEntityConfig();
            modelBuilder.Entity<SqliteTestEntity>(builder =>
            {
                config.Configure(builder);
                builder.Property(e => e.Name);
            });
        }
    }
}
