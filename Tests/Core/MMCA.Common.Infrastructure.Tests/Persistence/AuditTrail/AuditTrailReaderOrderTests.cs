using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Shared.Auditing;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail;

/// <summary>
/// Pins the <see cref="AuditHistoryOrder"/> argument of <see cref="AuditTrailReader"/> against a real
/// SQLite database: <c>NewestFirst</c> is change time descending then row id descending,
/// <c>OldestFirst</c> is change time ascending then row id ascending, paging is applied after the
/// order, omitting the order means newest first, and an undefined value throws.
/// </summary>
/// <remarks>
/// Rows are saved one at a time in an order that matches neither direction, so the physical insert
/// order (which SQLite would return for an unordered or partly ordered query) can never satisfy an
/// assertion by accident.
/// </remarks>
public sealed class AuditTrailReaderOrderTests : IDisposable
{
    private const string EntityType = "MMCA.Tests.Order";

    // Ids whose order is the same as text (SQLite), as a Guid and as uniqueidentifier (SQL Server).
    // 00000000-0000-0000-0000-00000000000N: only the last byte differs.
    private static readonly Guid IdOne = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
    private static readonly Guid IdTwo = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2);
    private static readonly Guid IdThree = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3);

    private readonly FakeTimeProvider _timeProvider = AuditTrailTestHarness.CreateTimeProvider();
    private readonly AuditTrailTestContext _context;

    public AuditTrailReaderOrderTests() => _context = AuditTrailTestContext.Create(_timeProvider);

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task OldestFirst_ReturnsDistinctChangeTimesAscending()
    {
        await SeedDistinctTimesAsync();

        var rows = await CreateReader().GetForEntityAsync(EntityType, "1", order: AuditHistoryOrder.OldestFirst);

        rows.Select(r => r.PropertyName).Should().Equal("M1", "M2", "M3", "M4", "M5");
    }

    [Fact]
    public async Task NewestFirst_ReturnsDistinctChangeTimesDescending()
    {
        await SeedDistinctTimesAsync();

        var rows = await CreateReader().GetForEntityAsync(EntityType, "1", order: AuditHistoryOrder.NewestFirst);

        rows.Select(r => r.PropertyName).Should().Equal("M5", "M4", "M3", "M2", "M1");
    }

    [Fact]
    public async Task NoOrderGiven_IsNewestFirst()
    {
        await SeedDistinctTimesAsync();

        var rows = await CreateReader().GetForEntityAsync(EntityType, "1");

        rows.Select(r => r.PropertyName).Should().Equal("M5", "M4", "M3", "M2", "M1");
    }

    [Fact]
    public async Task OldestFirst_TieOnChangeTime_IsBrokenByIdAscending()
    {
        await SeedTieAsync();

        var rows = await CreateReader().GetForEntityAsync(EntityType, "1", order: AuditHistoryOrder.OldestFirst);

        rows.Select(r => r.PropertyName).Should().Equal("Before", "Tie1", "Tie2", "Tie3", "After");
        rows.Skip(1).Take(3).Select(r => r.Id).Should().Equal(IdOne, IdTwo, IdThree);
    }

    [Fact]
    public async Task NewestFirst_TieOnChangeTime_IsBrokenByIdDescending()
    {
        await SeedTieAsync();

        var rows = await CreateReader().GetForEntityAsync(EntityType, "1", order: AuditHistoryOrder.NewestFirst);

        rows.Select(r => r.PropertyName).Should().Equal("After", "Tie3", "Tie2", "Tie1", "Before");
        rows.Skip(1).Take(3).Select(r => r.Id).Should().Equal(IdThree, IdTwo, IdOne);
    }

    [Fact]
    public async Task OldestFirst_PagingIsAppliedAfterOrdering()
    {
        await SeedDistinctTimesAsync();
        var reader = CreateReader();

        (await reader.GetForEntityAsync(EntityType, "1", page: 1, pageSize: 2, order: AuditHistoryOrder.OldestFirst))
            .Select(r => r.PropertyName).Should().Equal("M1", "M2");
        (await reader.GetForEntityAsync(EntityType, "1", page: 2, pageSize: 2, order: AuditHistoryOrder.OldestFirst))
            .Select(r => r.PropertyName).Should().Equal("M3", "M4");
        (await reader.GetForEntityAsync(EntityType, "1", page: 3, pageSize: 2, order: AuditHistoryOrder.OldestFirst))
            .Select(r => r.PropertyName).Should().Equal("M5");
    }

    [Fact]
    public async Task NewestFirst_PagingIsAppliedAfterOrdering()
    {
        await SeedDistinctTimesAsync();
        var reader = CreateReader();

        (await reader.GetForEntityAsync(EntityType, "1", page: 1, pageSize: 2, order: AuditHistoryOrder.NewestFirst))
            .Select(r => r.PropertyName).Should().Equal("M5", "M4");
        (await reader.GetForEntityAsync(EntityType, "1", page: 2, pageSize: 2, order: AuditHistoryOrder.NewestFirst))
            .Select(r => r.PropertyName).Should().Equal("M3", "M2");
    }

    [Fact]
    public async Task OldestFirst_StillFiltersToThatEntity()
    {
        await SeedOneAsync(EntityType, "2", "OtherKey", 0, Guid.NewGuid());
        await SeedOneAsync("MMCA.Tests.Other", "1", "OtherType", 0, Guid.NewGuid());
        await SeedDistinctTimesAsync();

        var rows = await CreateReader().GetForEntityAsync(EntityType, "1", order: AuditHistoryOrder.OldestFirst);

        rows.Should().HaveCount(5).And.OnlyContain(r => r.EntityType == EntityType && r.EntityKey == "1");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-1)]
    [InlineData(99)]
    public async Task UndefinedOrder_ThrowsArgumentOutOfRange(int value)
    {
        await SeedDistinctTimesAsync();

        var act = () => CreateReader().GetForEntityAsync(EntityType, "1", order: (AuditHistoryOrder)value);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // Five changes one minute apart, inserted as 3, 1, 5, 2, 4.
    private async Task SeedDistinctTimesAsync()
    {
        foreach (var minute in new[] { 3, 1, 5, 2, 4 })
        {
            await SeedOneAsync(EntityType, "1", "M" + minute.ToString(CultureInfo.InvariantCulture), minute, Guid.NewGuid());
        }
    }

    // Three changes in the same instant (ids inserted as 2, 3, 1), one before and one after them.
    private async Task SeedTieAsync()
    {
        await SeedOneAsync(EntityType, "1", "After", 20, Guid.NewGuid());
        await SeedOneAsync(EntityType, "1", "Tie2", 10, IdTwo);
        await SeedOneAsync(EntityType, "1", "Tie3", 10, IdThree);
        await SeedOneAsync(EntityType, "1", "Before", 0, Guid.NewGuid());
        await SeedOneAsync(EntityType, "1", "Tie1", 10, IdOne);
    }

    private async Task SeedOneAsync(string entityType, string entityKey, string propertyName, int minutesOffset, Guid id)
    {
        _context.TrailRows.Add(new AuditTrailEntry
        {
            Id = id,
            EntityType = entityType,
            EntityKey = entityKey,
            PropertyName = propertyName,
            Operation = "Modified",
            ChangedOn = AuditTrailTestHarness.EpochUtc.AddMinutes(minutesOffset),
        });

        await _context.SaveChangesAsync();
    }

    private AuditTrailReader CreateReader()
    {
        var dbContextFactory = new Mock<IDbContextFactory>();
        dbContextFactory
            .Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>()))
            .Returns(_context);

        var resolver = new Mock<IDataSourceResolver>();
        resolver
            .Setup(r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));

        return new AuditTrailReader(
            dbContextFactory.Object,
            resolver.Object,
            Options.Create(new AuditTrailSettings { Enabled = true, DataSource = DataSource.Sqlite }));
    }
}
