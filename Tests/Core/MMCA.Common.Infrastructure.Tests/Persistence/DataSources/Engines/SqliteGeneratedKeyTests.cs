using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Shared.Identifiers;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DataSources.Engines;

/// <summary>
/// The key mapping of the SQLite engine agrees with the migration made from it. A generated strongly
/// typed key used to be AUTOINCREMENT in the migration and not in the running model, so a host that
/// migrates at startup stopped with <c>PendingModelChangesWarning</c>.
/// </summary>
public sealed class SqliteGeneratedKeyTests
{
    [Fact]
    public void AMigrationMadeBeforeTheFix_HasNoPendingChanges()
    {
        using var context = new KeyContextBefore();

        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void AMigrationMadeWithTheWorkaroundOrWithTheFix_HasNoPendingChanges()
    {
        using var context = new KeyContextAfter();

        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void OnlyWholeNumberKeys_AreAutoincrement()
    {
        using var context = new KeyContextAfter();

        Strategy<TypedKeyRow>(context).Should().Be(SqliteValueGenerationStrategy.Autoincrement);
        Strategy<PlainKeyRow>(context).Should().Be(SqliteValueGenerationStrategy.Autoincrement);
        Strategy<GuidKeyRow>(context).Should().Be(SqliteValueGenerationStrategy.None, "SQLite cannot autoincrement a Guid");
    }

    private static SqliteValueGenerationStrategy Strategy<T>(DbContext context) =>
        SqlitePropertyExtensions.GetValueGenerationStrategy(
            context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(T))!.FindProperty("Id")!);

    public readonly record struct TypedKey(int Value) : IStronglyTypedId<TypedKey, int>
    {
        public static TypedKey From(int value) => new(value);
    }

    public readonly record struct GuidKey(Guid Value) : IStronglyTypedId<GuidKey, Guid>
    {
        public static GuidKey From(Guid value) => new(value);
    }

    [IdValueGenerated]
    public sealed class TypedKeyRow : AuditableBaseEntity<TypedKey>;

    [IdValueGenerated]
    public sealed class PlainKeyRow : AuditableBaseEntity<int>;

    [IdValueGenerated]
    public sealed class GuidKeyRow : AuditableBaseEntity<GuidKey>;

    /// <summary>Three tables of one column, mapped by the engine under test. Never connects.</summary>
    public abstract class KeyContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlite("DataSource=:memory:", sqlite => sqlite.MigrationsAssembly(typeof(KeyContext).Assembly.GetName().Name));

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            ArgumentNullException.ThrowIfNull(configurationBuilder);
            configurationBuilder.Properties<TypedKey>().HaveConversion<StronglyTypedIdValueConverter<TypedKey, int>>();
            configurationBuilder.Properties<GuidKey>().HaveConversion<StronglyTypedIdValueConverter<GuidKey, Guid>>();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            Map<TypedKeyRow, TypedKey>(modelBuilder);
            Map<PlainKeyRow, int>(modelBuilder);
            Map<GuidKeyRow, GuidKey>(modelBuilder);
        }

        private static void Map<TEntity, TKey>(ModelBuilder modelBuilder)
            where TEntity : AuditableBaseEntity<TKey>
            where TKey : notnull
        {
            var entity = modelBuilder.Entity<TEntity>();
            foreach (var property in typeof(TEntity).GetProperties().Where(p => p.Name != "Id"))
            {
                entity.Ignore(property.Name);
            }

            new SqliteDataSourceEngine().ApplyKeyAndTableMapping<TEntity, TKey>(entity);
        }
    }

    public sealed class KeyContextBefore : KeyContext;

    public sealed class KeyContextAfter : KeyContext;

    /// <summary>What <c>dotnet ef migrations add</c> wrote while the engine named SQL Server's identity.</summary>
    [DbContext(typeof(KeyContextBefore))]
    public sealed class SnapshotBefore : ModelSnapshot
    {
        protected override void BuildModel(ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            foreach (var row in new[] { typeof(TypedKeyRow), typeof(PlainKeyRow) })
            {
                modelBuilder.Entity(row.FullName!, b =>
                {
                    b.Property<int>("Id").ValueGeneratedOnAdd().HasColumnType("INTEGER")
                        .HasAnnotation("SqlServer:IdentityIncrement", 1)
                        .HasAnnotation("SqlServer:IdentitySeed", 1L);
                    b.HasKey("Id");
                    b.ToTable(row.Name);
                });
            }

            MapGuidRow(modelBuilder);
        }

        internal static void MapGuidRow(ModelBuilder modelBuilder) =>
            modelBuilder.Entity(typeof(GuidKeyRow).FullName!, b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.HasKey("Id");
                b.ToTable(nameof(GuidKeyRow));
            });
    }

    /// <summary>What it writes when the configuration says <c>UseAutoincrement()</c>.</summary>
    [DbContext(typeof(KeyContextAfter))]
    public sealed class SnapshotAfter : ModelSnapshot
    {
        protected override void BuildModel(ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            foreach (var row in new[] { typeof(TypedKeyRow), typeof(PlainKeyRow) })
            {
                modelBuilder.Entity(row.FullName!, b =>
                {
                    b.Property<int>("Id").ValueGeneratedOnAdd().HasColumnType("INTEGER").UseAutoincrement();
                    b.HasKey("Id");
                    b.ToTable(row.Name);
                });
            }

            SnapshotBefore.MapGuidRow(modelBuilder);
        }
    }
}
