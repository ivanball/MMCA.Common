using System.Linq.Expressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Filtering;
using MMCA.Common.Application.Specifications;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Specifications;

/// <summary>
/// SQL-shape checks rendered by the SQL Server provider with <c>ToQueryString</c> (no database is
/// opened). Two questions the onboarding second pass left open (check C2): whether the key list a
/// <see cref="CrossSourceSpecification"/> carries reaches SQL Server as literals or as parameters, and
/// whether a LIKE wildcard inside a CONTAINS / STARTS WITH filter value is escaped.
/// </summary>
/// <remarks>
/// Recorded result before the fix: the cross-source key list was a constant in the expression tree
/// and rendered as <c>WHERE [d].[PrincipalId] IN (1, 2)</c> versus <c>IN (3, 4, 5)</c>, one SQL text
/// and one compiled-query cache entry per distinct key set (the cache compared the lists by value: an
/// equal list in a new instance hit, a different list missed). The LIKE question needed no fix: EF
/// already sends <c>N'%50\%%'</c> with <c>ESCAPE N'\'</c>.
/// </remarks>
public sealed class SqlServerQueryShapeTests : IDisposable
{
    private static readonly Dictionary<string, string> EmptyMap = [];

    private readonly ShapeContext _context = ShapeContext.Create();

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task CrossSourceKeys_ReachSqlServerAsParameters_NotLiterals()
    {
        var specification = await SpecificationFor(1, 2);

        var sql = _context.Dependents.Where(specification.Criteria).ToQueryString();

        Statement(sql).Should().NotContain("IN (1, 2)", "an inlined key list mints a new SQL text and plan per key set");
        Statement(sql).Should().MatchRegex(@"\[PrincipalId\] IN \(@\w+, @\w+\)", "each key must reach the database as a parameter");
    }

    [Fact]
    public async Task CrossSourceKeys_DifferentKeySetsOfOneSize_ProduceIdenticalSql()
    {
        var first = await SpecificationFor(1, 2);
        var second = await SpecificationFor(7, 8);

        var firstSql = Statement(_context.Dependents.Where(first.Criteria).ToQueryString());
        var secondSql = Statement(_context.Dependents.Where(second.Criteria).ToQueryString());

        secondSql.Should().Be(firstSql, "only the parameter values may differ between two principal sets");
    }

    [Theory]
    [InlineData("CONTAINS", "50%", @"N'%50\%%'")]
    [InlineData("STARTS WITH", "a_b", @"N'a\_b%'")]
    [InlineData("CONTAINS", "x[y]z", @"N'%x\[y]z%'")]
    public void StringFilter_EscapesLikeWildcardsInTheValue(string op, string value, string escapedParameter)
    {
        var sql = QueryFilterService
            .ApplyFilters(_context.Dependents, new Dictionary<string, (string, string)> { ["Name"] = (op, value) }, EmptyMap, fieldContract: null)
            .ToQueryString();

        sql.Should().Contain(escapedParameter, "a wildcard the caller typed must match itself, not any text");
        Statement(sql).Should().Contain("LIKE @").And.Contain(@"ESCAPE N'\'");
    }

    /// <summary>The statement without the <c>DECLARE</c> lines that carry the parameter values.</summary>
    private static string Statement(string sql) =>
        string.Join(
            '\n',
            sql.Split('\n').Where(l => !l.TrimStart().StartsWith("DECLARE", StringComparison.Ordinal)))
        .Trim();

    private static Task<Specification<Dependent, int>> SpecificationFor(params int[] keys)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var principalRepository = new Mock<IReadRepository<Principal, int>>();
        unitOfWork.Setup(u => u.GetReadRepository<Principal, int>()).Returns(principalRepository.Object);
        principalRepository
            .Setup(r => r.GetProjectedAsync(
                It.IsAny<Expression<Func<Principal, int>>>(),
                It.IsAny<Expression<Func<Principal, bool>>>(),
                false,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(keys);

        return CrossSourceSpecification.BuildAsync<Dependent, int, Principal, int>(
            unitOfWork.Object,
            principalPredicate: p => p.IsActive,
            dependentForeignKey: d => d.PrincipalId,
            cancellationToken: CancellationToken.None);
    }

    public sealed class Dependent : AuditableBaseEntity<int>
    {
        public int PrincipalId { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public sealed class Principal : AuditableBaseEntity<int>
    {
        public bool IsActive { get; set; }
    }

    /// <summary>A plain SQL Server context; <c>ToQueryString</c> renders without connecting.</summary>
    private sealed class ShapeContext(DbContextOptions<ShapeContext> options) : DbContext(options)
    {
        public DbSet<Dependent> Dependents => Set<Dependent>();

        public static ShapeContext Create() =>
            new(new DbContextOptionsBuilder<ShapeContext>().UseSqlServer("Server=unused;Database=unused;").Options);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Dependent>(entity =>
            {
                entity.HasKey(d => d.Id);
                entity.Property(d => d.Name).HasMaxLength(100);
            });
    }
}
