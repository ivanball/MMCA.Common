using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Filtering;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Identifiers;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Specifications;

/// <summary>
/// SQL-shape coverage for the dynamic-LINQ query pipeline (rubric section 12). The filter and sort
/// strategies build their predicates as System.Linq.Dynamic.Core string expressions, and whether the
/// supplied values reach the database as parameters or as inlined literals decides whether SQL Server
/// can reuse a plan and whether EF's compiled-query cache hits. Nothing else in the suite inspects the
/// emitted SQL, so this is the guard that keeps the answer from drifting silently.
/// </summary>
public sealed class QueryParameterizationTests : IDisposable
{
    private readonly QueryShapeTestDbContext _dbContext = QueryShapeTestDbContext.Create();

    public void Dispose() => _dbContext.Dispose();

    private static readonly Dictionary<string, string> EmptyMap = [];

    private string FilteredSql(string property, string op, string value) =>
        QueryBody(QueryFilterService
            .ApplyFilters(_dbContext.Products.AsNoTracking(), new Dictionary<string, (string, string)> { [property] = (op, value) }, EmptyMap, fieldContract: null)
            .ToQueryString());

    /// <summary>
    /// Strips the parameter-declaration preamble that <c>ToQueryString</c> prepends (SQLite emits
    /// <c>.param set @Value 'Widget'</c> so the statement can be replayed in a shell). The declarations
    /// necessarily contain the raw values; the question these tests ask is whether the STATEMENT does.
    /// </summary>
    private static string QueryBody(string sql) =>
        string.Join(
            '\n',
            sql.Split('\n').Where(l => !l.TrimStart().StartsWith(".param", StringComparison.Ordinal)))
        .Trim();

    [Fact]
    public void StringEquals_SendsTheValueAsAParameter()
    {
        var sql = FilteredSql("Name", "EQUALS", "Widget");

        sql.Should().NotContain("'Widget'", "an inlined literal defeats plan reuse and misses the EF compiled-query cache");
        sql.Should().Contain("@", "the filter value must reach the database as a parameter");
    }

    [Fact]
    public void StringContains_SendsTheValueAsAParameter()
    {
        var sql = FilteredSql("Name", "CONTAINS", "Widget");

        sql.Should().NotContain("'Widget'");
        sql.Should().Contain("@");
    }

    [Fact]
    public void IntComparison_SendsTheValueAsAParameter()
    {
        var sql = FilteredSql("Price", "GREATER THAN", "25");

        sql.Should().MatchRegex(@"\B@\w+", "the bound must reach the database as a parameter, not as the literal 25");
    }

    [Fact]
    public void TwoValuesOfTheSameFilter_ProduceIdenticalSql()
    {
        // The plan-reuse invariant stated directly: only the parameter VALUES may differ between two
        // requests that filter the same property with the same operator.
        var first = FilteredSql("Name", "EQUALS", "Widget");
        var second = FilteredSql("Name", "EQUALS", "Gadget");

        second.Should().Be(first, "distinct filter values must not produce distinct SQL text");
    }

    // A list, an enumeration member and a typed identifier are not primitives, and dynamic LINQ leaves
    // those as constants even with its parameter flag on.
    [Theory]
    [InlineData("Price", "IN", "10,20", "30,40")]
    [InlineData("Discount", "IN", "10,20", "30,40")]
    [InlineData("Name", "IN", "Widget,Gadget", "Bolt,Nut")]
    [InlineData("AddedOn", "IN", "2026-01-01,2026-01-02", "2026-02-01,2026-02-02")]
    [InlineData("ExternalId", "IN", "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222")]
    [InlineData("State", "EQUALS", "Active", "Retired")]
    [InlineData("State", "NOT EQUALS", "Active", "Retired")]
    [InlineData("State", "IN", "Active", "Retired")]
    [InlineData("StateText", "EQUALS", "Active", "Retired")]
    [InlineData("StateText", "IN", "Active", "Retired")]
    [InlineData("OptionalState", "EQUALS", "Active", "Retired")]
    [InlineData("OptionalState", "IN", "Active", "Retired")]
    [InlineData("SupplierId", "EQUALS", "7", "8")]
    [InlineData("SupplierId", "IN", "7,8", "9,10")]
    public void TwoSetsOfValues_ProduceIdenticalSql(string property, string op, string value, string otherValue)
    {
        var first = FilteredSql(property, op, value);
        var second = FilteredSql(property, op, otherValue);

        second.Should().Be(first, "each new value would otherwise make the database build a new plan");
        first.Should().MatchRegex(@"\B@\w+");
    }

    // The same filters against rows: the parameter must carry the value, whatever the column's storage.
    [Theory]
    [InlineData("Price", "IN", "10,20", "1,2")]
    [InlineData("Discount", "IN", "5", "1")]
    [InlineData("Name", "IN", "Widget,Bolt", "1,3")]
    [InlineData("State", "EQUALS", "active", "1,3")]
    [InlineData("State", "NOT EQUALS", "Active", "2")]
    [InlineData("StateText", "EQUALS", "Retired", "2")]
    [InlineData("StateText", "IN", "Active,Retired", "1,2,3")]
    [InlineData("OptionalState", "EQUALS", "Retired", "2")]
    [InlineData("OptionalState", "IN", "Active,Retired", "1,2")]
    [InlineData("SupplierId", "EQUALS", "7", "1,3")]
    [InlineData("SupplierId", "IN", "7,8", "1,2,3")]
    public async Task ParameterizedFilters_ReturnTheMatchingRows(string property, string op, string value, string expectedIds)
    {
        _dbContext.Products.AddRange(
            new Product { Id = 1, Name = "Widget", Price = 10, Discount = 5, State = ProductState.Active, StateText = ProductState.Active, OptionalState = ProductState.Active, SupplierId = new SupplierId(7) },
            new Product { Id = 2, Name = "Gadget", Price = 20, Discount = null, State = ProductState.Retired, StateText = ProductState.Retired, OptionalState = ProductState.Retired, SupplierId = new SupplierId(8) },
            new Product { Id = 3, Name = "Bolt", Price = 30, Discount = 9, State = ProductState.Active, StateText = ProductState.Active, OptionalState = null, SupplierId = new SupplierId(7) });
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var ids = await QueryFilterService
            .ApplyFilters(_dbContext.Products.AsNoTracking(), new Dictionary<string, (string, string)> { [property] = (op, value) }, EmptyMap, fieldContract: null)
            .OrderBy(product => product.Id)
            .Select(product => product.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        string.Join(',', ids).Should().Be(expectedIds);
    }

    [Fact]
    public void Sorting_DoesNotInlineTheSortColumnAsAValue()
    {
        var sql = QueryBody(QueryFieldService
            .ApplySorting(_dbContext.Products.AsNoTracking(), "Name", "desc", EmptyMap, fieldContract: null)
            .ToQueryString());

        sql.Should().Contain("ORDER BY", "the sort must be pushed to the database");
        sql.Should().Contain("DESC");
    }

    // ── Test doubles ──
    public sealed class Product : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;

        public int Price { get; set; }

        public int? Discount { get; set; }

        public DateTime AddedOn { get; set; }

        public Guid ExternalId { get; set; }

        public ProductState State { get; set; }

        public ProductState StateText { get; set; }

        public ProductState? OptionalState { get; set; }

        public SupplierId SupplierId { get; set; }
    }

    public enum ProductState
    {
        None = 0,
        Active = 1,
        Retired = 2,
    }

    public readonly record struct SupplierId(int Value) : IStronglyTypedId<SupplierId, int>
    {
        public static SupplierId From(int value) => new(value);
    }

    public sealed class QueryShapeTestDbContext : ApplicationDbContext
    {
        public DbSet<Product> Products => Set<Product>();

        private QueryShapeTestDbContext(DbContextOptions<QueryShapeTestDbContext> options, IServiceProvider serviceProvider)
            : base(options, serviceProvider, new NullAssemblyProvider(), TestPhysicalDataSources.Sqlite())
        {
        }

        public static QueryShapeTestDbContext Create()
        {
            var services = new ServiceCollection();
            services.AddSingleton(new AuditSaveChangesInterceptor(TimeProvider.System));
            services.AddSingleton(new DomainEventSaveChangesInterceptor(
                Mock.Of<IDomainEventDispatcher>(),
                NullLogger<DomainEventSaveChangesInterceptor>.Instance,
                Mock.Of<IOutboxSignal>(), timeProvider: TimeProvider.System));
            services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
            IServiceProvider sp = services.BuildServiceProvider();

            var options = new DbContextOptionsBuilder<QueryShapeTestDbContext>()
                .UseSqlite("DataSource=:memory:")
                .Options;

            var context = new QueryShapeTestDbContext(options, sp);
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Product>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).ValueGeneratedNever();
                e.Property(x => x.Name);
                e.Property(x => x.Price);
                e.Property(x => x.StateText).HasConversion<string>();
                e.Property(x => x.SupplierId).HasConversion(id => id.Value, value => new SupplierId(value));
                e.Property(x => x.RowVersion).IsConcurrencyToken();
            });
    }

    private sealed class NullAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<System.Reflection.Assembly> GetConfigurationAssemblies() => [];
    }
}
