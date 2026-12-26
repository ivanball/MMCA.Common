using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Configuration;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Configuration;

/// <summary>
/// Tests for <c>IndexBuilderExtensions.HasSoftDeleteFilter</c>: the opt-in replacement for the
/// literal <c>HasFilter("[IsDeleted] = 0")</c> on hand-authored NON-unique indexes (the unique ones
/// are already covered automatically by <c>SoftDeleteUniqueIndexConvention</c>). It must produce the
/// same SQL the literal produced, and it must derive quoting from the engine using the very same
/// predicate builder the convention uses.
/// </summary>
public sealed class IndexBuilderExtensionsTests : IDisposable
{
    private readonly FilteredIndexTestDbContext _dbContext = FilteredIndexTestDbContext.Create();

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public void HasSoftDeleteFilter_DefaultsToSqlServerBracketQuoting()
        => Filter<SqlServerIndexedEntity>(nameof(SqlServerIndexedEntity.Name))
            .Should().Be("[IsDeleted] = 0", "this is the literal the 17 hand-authored call sites carry today");

    [Fact]
    public void HasSoftDeleteFilter_OnSqlite_UsesDoubleQuoteQuoting()
        => Filter<SqliteIndexedEntity>(nameof(SqliteIndexedEntity.Name))
            .Should().Be("\"IsDeleted\" = 0", "same branch SoftDeleteUniqueIndexConvention takes for SQLite");

    [Fact]
    public void HasSoftDeleteFilter_OnCosmos_LeavesTheIndexUnfiltered()
        => Filter<CosmosIndexedEntity>(nameof(CosmosIndexedEntity.Name))
            .Should().BeNull("Cosmos has no filtered indexes, exactly as the convention skips it");

    [Fact]
    public void HasSoftDeleteFilter_WithAnAdditionalFilter_CombinesInTheHandAuthoredOrder()
        => Filter<SqlServerIndexedEntity>(nameof(SqlServerIndexedEntity.Sku))
            .Should().Be(
                "[Sku] IS NOT NULL AND [IsDeleted] = 0",
                "the combined literal it replaces reads predicate first, soft-delete second");

    [Fact]
    public void HasSoftDeleteFilter_StaysChainable()
    {
        var index = _dbContext.Model.FindEntityType(typeof(SqlServerIndexedEntity))!
            .GetIndexes()
            .Single(i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(SqlServerIndexedEntity.Code));

        index.GetDatabaseName().Should().Be("IX_Chained");
        index.GetFilter().Should().Be("[IsDeleted] = 0");
    }

    [Fact]
    public void HasSoftDeleteFilter_FollowsARenamedIsDeletedColumn()
        => Filter<RenamedFlagEntity>(nameof(RenamedFlagEntity.Name))
            .Should().Be("[Deleted] = 0", "the column name comes from the model, not from a string literal");

    // -- A table without the soft-delete column --
    [Fact]
    public void HasSoftDeleteFilter_WithoutAnIsDeletedColumn_LeavesTheIndexUnfiltered()
        => Filter<HardDeletedEntity>(nameof(HardDeletedEntity.Name))
            .Should().BeNull("a filter on a column the table does not have fails the migration");

    [Fact]
    public void HasSoftDeleteFilter_WithoutAnIsDeletedColumn_KeepsTheAdditionalFilter()
        => Filter<HardDeletedEntity>(nameof(HardDeletedEntity.Sku))
            .Should().Be("[Sku] IS NOT NULL");

    // -- Owned types: the flag is the owner's, when they share a table --
    [Fact]
    public void HasSoftDeleteFilter_OnAnOwnedTypeInTheOwnersTable_FiltersOnTheOwnersFlag()
        => OwnedFilter<SqlServerIndexedEntity>(nameof(SqlServerIndexedEntity.Detail))
            .Should().Be("[IsDeleted] = 0");

    [Fact]
    public void HasSoftDeleteFilter_OnAnOwnedTypeInTheOwnersTable_FollowsTheOwnersRenamedColumn()
        => OwnedFilter<RenamedFlagEntity>(nameof(RenamedFlagEntity.Detail))
            .Should().Be("[Deleted] = 0", "the owned columns sit in the owner's table");

    [Fact]
    public void HasSoftDeleteFilter_OnANestedOwnedType_FollowsTheOutermostOwnersColumn()
    {
        var detail = OwnedType<RenamedFlagEntity>(nameof(RenamedFlagEntity.Detail));

        detail.FindNavigation(nameof(IndexedDetail.Part))!.TargetEntityType.GetIndexes().Single().GetFilter()
            .Should().Be("[Deleted] = 0");
    }

    [Fact]
    public void HasSoftDeleteFilter_OnAnOwnedTypeWhoseOwnerHasNoFlag_LeavesTheIndexUnfiltered()
        => OwnedFilter<HardDeletedEntity>(nameof(HardDeletedEntity.Detail))
            .Should().BeNull();

    [Fact]
    public void HasSoftDeleteFilter_OnAnOwnedCollectionInItsOwnTable_LeavesTheIndexUnfiltered()
        => OwnedFilter<SqlServerIndexedEntity>(nameof(SqlServerIndexedEntity.Lines))
            .Should().BeNull("the owner's flag is a column of another table");

    private string? Filter<TEntity>(string propertyName)
        => _dbContext.Model.FindEntityType(typeof(TEntity))!
            .GetIndexes()
            .Single(i => i.Properties.Count == 1 && i.Properties[0].Name == propertyName)
            .GetFilter();

    private IEntityType OwnedType<TOwner>(string navigation)
        => _dbContext.Model.FindEntityType(typeof(TOwner))!.FindNavigation(navigation)!.TargetEntityType;

    private string? OwnedFilter<TOwner>(string navigation)
        => OwnedType<TOwner>(navigation)
            .GetIndexes()
            .Single(i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(IndexedDetail.Reference))
            .GetFilter();

    // ── Test doubles ──
    public sealed class SqlServerIndexedEntity : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;

        public string Code { get; set; } = string.Empty;

        public string? Sku { get; set; }

        public IndexedDetail? Detail { get; set; }

        public List<IndexedDetail> Lines { get; set; } = [];
    }

    /// <summary>An entity that is deleted for real: it has no soft-delete flag.</summary>
    public sealed class HardDeletedEntity
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string? Sku { get; set; }

        public IndexedDetail? Detail { get; set; }
    }

    /// <summary>An owned type with an indexed column.</summary>
    public sealed class IndexedDetail
    {
        public string Reference { get; set; } = string.Empty;

        public IndexedPart? Part { get; set; }
    }

    /// <summary>An owned type inside an owned type.</summary>
    public sealed class IndexedPart
    {
        public string Reference { get; set; } = string.Empty;
    }

    public sealed class SqliteIndexedEntity : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;
    }

    public sealed class CosmosIndexedEntity : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;
    }

    public sealed class RenamedFlagEntity : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;

        public IndexedDetail? Detail { get; set; }
    }

    public sealed class FilteredIndexTestDbContext : DbContext
    {
        private FilteredIndexTestDbContext(DbContextOptions<FilteredIndexTestDbContext> options)
            : base(options)
        {
        }

        public static FilteredIndexTestDbContext Create()
        {
            var options = new DbContextOptionsBuilder<FilteredIndexTestDbContext>()
                .UseSqlite("DataSource=:memory:")
                .Options;

            return new FilteredIndexTestDbContext(options);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SqlServerIndexedEntity>(builder =>
            {
                builder.HasKey(p => p.Id);
                builder.HasIndex(p => p.Name).HasSoftDeleteFilter();
                builder.HasIndex(p => p.Sku).HasSoftDeleteFilter(additionalFilter: "[Sku] IS NOT NULL");
                builder.HasIndex(p => p.Code).HasSoftDeleteFilter().HasDatabaseName("IX_Chained");
                builder.OwnsOne(p => p.Detail, IndexDetail);
                builder.OwnsMany(p => p.Lines, IndexDetail);
            });

            modelBuilder.Entity<HardDeletedEntity>(builder =>
            {
                builder.HasKey(p => p.Id);
                builder.HasIndex(p => p.Name).HasSoftDeleteFilter();
                builder.HasIndex(p => p.Sku).HasSoftDeleteFilter(additionalFilter: "[Sku] IS NOT NULL");
                builder.OwnsOne(p => p.Detail, IndexDetail);
            });

            modelBuilder.Entity<SqliteIndexedEntity>(builder =>
            {
                builder.HasKey(p => p.Id);
                builder.HasIndex(p => p.Name).HasSoftDeleteFilter(DataSource.Sqlite);
            });

            modelBuilder.Entity<CosmosIndexedEntity>(builder =>
            {
                builder.HasKey(p => p.Id);
                builder.HasIndex(p => p.Name).HasSoftDeleteFilter(DataSource.CosmosDB);
            });

            modelBuilder.Entity<RenamedFlagEntity>(builder =>
            {
                builder.HasKey(p => p.Id);

                // The column name is read when the extension is called, so the rename has to precede it.
                builder.Property(p => p.IsDeleted).HasColumnName("Deleted");
                builder.HasIndex(p => p.Name).HasSoftDeleteFilter();
                builder.OwnsOne(p => p.Detail, IndexDetail);
            });
        }

        private static void IndexDetail<TOwner>(OwnedNavigationBuilder<TOwner, IndexedDetail> detail)
            where TOwner : class
        {
            detail.HasIndex(d => d.Reference).HasSoftDeleteFilter();
            detail.OwnsOne(d => d.Part, part => part.HasIndex(p => p.Reference).HasSoftDeleteFilter());
        }
    }
}
