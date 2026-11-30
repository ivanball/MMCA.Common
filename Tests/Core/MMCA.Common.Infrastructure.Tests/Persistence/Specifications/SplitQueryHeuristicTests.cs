using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Repositories;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Specifications;

/// <summary>
/// Pins the ONE split-query heuristic (<c>SpecificationEvaluator.ApplyIncludes</c>) to both include
/// paths that use it: the string/specification include path and the <see cref="EntityQueryPipeline"/>
/// navigation-metadata path (which reaches it through <see cref="EFQueryableExecutor"/>). One theory
/// drives both, so the two can never choose differently for the same include set.
/// </summary>
/// <remarks>
/// The decision is asserted on the expression tree, as <c>SpecificationEvaluatorTests</c> explains:
/// <c>AsSplitQuery</c> is a query-level flag that <c>ToQueryString</c> does not render.
/// </remarks>
public sealed class SplitQueryHeuristicTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SplitTestDbContext _context;

    public SplitQueryHeuristicTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new SplitTestDbContext(
            new DbContextOptionsBuilder<SplitTestDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    public static TheoryData<string, bool, bool, string[], bool> IncludeShapes => new()
    {
        // name, includeFKs, includeChildren, include paths, expected split
        { "two child collections", false, true, [nameof(SplitParent.Lines), nameof(SplitParent.Notes)], true },
        { "reference only", true, false, [nameof(SplitParent.Owner)], false },
    };

    [Theory]
    [MemberData(nameof(IncludeShapes))]
    public async Task BothIncludePaths_ChooseTheSameSplitMode(
        string shape,
        bool includeFKs,
        bool includeChildren,
        string[] includePaths,
        bool expectSplit)
    {
        // Path 1: the evaluator itself (string includes and QuerySpecification includes).
        var evaluatorSplits = SpecificationEvaluator
            .ApplyIncludes(_context.Parents.AsNoTracking(), includePaths)
            .Expression.ToString()
            .Contains("AsSplitQuery", StringComparison.Ordinal);

        // Path 2: the entity query pipeline over the same entity, with navigation metadata built the
        // way EntityQueryService builds it.
        var dataSources = new Mock<IDataSourceService>();
        dataSources.Setup(d => d.HaveIncludeSupport(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        var metadata = new NavigationMetadataProvider(dataSources.Object).BuildIncludes<SplitParent>(includeFKs, includeChildren);
        metadata.SupportedIncludes.Select(i => i.PropertyName).Should().BeEquivalentTo(includePaths, shape);

        var executor = new CapturingExecutor(new EFQueryableExecutor());
        await new EntityQueryPipeline(executor).ExecuteAsync<SplitParent, int>(
            _context.Parents.AsNoTracking(),
            metadata,
            new EntityQueryParameters<SplitParent> { PageNumber = 1, PageSize = 10 },
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        var pipelineSplits = executor.Materialized!.Expression.ToString()
            .Contains("AsSplitQuery", StringComparison.Ordinal);

        evaluatorSplits.Should().Be(expectSplit, "the evaluator decides split mode for {0}", shape);
        pipelineSplits.Should().Be(evaluatorSplits, "the pipeline must choose what the evaluator chooses for {0}", shape);
    }

    /// <summary>Delegates to the real executor and records the query it materialized.</summary>
    private sealed class CapturingExecutor(IQueryableExecutor inner) : IQueryableExecutor
    {
        public IQueryable? Materialized { get; private set; }

        public IQueryable<T> Include<T>(IQueryable<T> query, string navigationPropertyPath)
            where T : class
            => inner.Include(query, navigationPropertyPath);

        public IQueryable<T> AsSplitQuery<T>(IQueryable<T> query)
            where T : class
            => inner.AsSplitQuery(query);

        public Task<List<T>> ToListAsync<T>(IQueryable<T> query, CancellationToken cancellationToken = default)
        {
            Materialized = query;
            return inner.ToListAsync(query, cancellationToken);
        }

        public Task<int> CountAsync<T>(IQueryable<T> query, CancellationToken cancellationToken = default)
            => inner.CountAsync(query, cancellationToken);
    }
}

/// <summary>A parent with two child collections and one reference navigation.</summary>
public sealed class SplitParent : AuditableBaseEntity<int>
{
    /// <summary>Gets or sets the owner's identifier.</summary>
    public int? OwnerId { get; set; }

    /// <summary>Gets or sets the owner (a reference navigation).</summary>
    [Navigation]
    public SplitOwner? Owner { get; set; }

    /// <summary>Gets or sets the first child collection.</summary>
    [Navigation(IsCollection = true)]
    public ICollection<SplitLine> Lines { get; set; } = [];

    /// <summary>Gets or sets the second child collection.</summary>
    [Navigation(IsCollection = true)]
    public ICollection<SplitNote> Notes { get; set; } = [];
}

/// <summary>The reference target of <see cref="SplitParent.Owner"/>.</summary>
public sealed class SplitOwner : AuditableBaseEntity<int>;

/// <summary>An element of <see cref="SplitParent.Lines"/>.</summary>
public sealed class SplitLine : AuditableBaseEntity<int>
{
    /// <summary>Gets or sets the owning parent's identifier.</summary>
    public int SplitParentId { get; set; }
}

/// <summary>An element of <see cref="SplitParent.Notes"/>.</summary>
public sealed class SplitNote : AuditableBaseEntity<int>
{
    /// <summary>Gets or sets the owning parent's identifier.</summary>
    public int SplitParentId { get; set; }
}

/// <summary>A SQLite-mappable context over the split-query test entities.</summary>
public sealed class SplitTestDbContext(DbContextOptions options) : DbContext(options)
{
    /// <summary>Gets the parent set.</summary>
    public DbSet<SplitParent> Parents => Set<SplitParent>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SplitOwner>(b =>
        {
            b.HasKey(e => e.Id);
            b.Ignore(e => e.RowVersion);
        });

        modelBuilder.Entity<SplitLine>(b =>
        {
            b.HasKey(e => e.Id);
            b.Ignore(e => e.RowVersion);
        });

        modelBuilder.Entity<SplitNote>(b =>
        {
            b.HasKey(e => e.Id);
            b.Ignore(e => e.RowVersion);
        });

        modelBuilder.Entity<SplitParent>(b =>
        {
            b.HasKey(e => e.Id);
            b.Ignore(e => e.RowVersion);
            b.HasOne(e => e.Owner).WithMany().HasForeignKey(e => e.OwnerId);
            b.HasMany(e => e.Lines).WithOne().HasForeignKey(l => l.SplitParentId);
            b.HasMany(e => e.Notes).WithOne().HasForeignKey(n => n.SplitParentId);
        });
    }
}
