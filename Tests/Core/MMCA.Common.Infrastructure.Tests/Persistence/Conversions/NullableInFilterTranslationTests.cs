using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Services.Filtering;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Conversions;

/// <summary>
/// The list filter over a nullable column against a real SQLite database: it translates, it
/// matches the listed values, and a row with no value never matches.
/// </summary>
public sealed class NullableInFilterTranslationTests : IDisposable
{
    private static readonly Dictionary<string, string> EmptyMap = [];

    private static readonly Guid FirstReference = new(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private static readonly Guid SecondReference = new(2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private readonly ReadingContext _context = ReadingContext.Create();

    public NullableInFilterTranslationTests()
    {
        _context.Readings.AddRange(
            NewReading(1, 10, FirstReference),
            NewReading(2, 20, SecondReference),
            NewReading(3, 30, Guid.NewGuid()),
            new Reading { Id = 4 });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public static TheoryData<string, string> Columns() => new()
    {
        { nameof(Reading.Count), "10,20" },
        { nameof(Reading.Ticks), "10,20" },
        { nameof(Reading.Amount), "10.5,20.5" },
        { nameof(Reading.TakenOn), "2026-01-10,2026-01-20" },
        { nameof(Reading.Reference), $"{FirstReference},{SecondReference}" },
    };

    public void Dispose() => _context.Dispose();

    [Theory]
    [MemberData(nameof(Columns))]
    public async Task Sqlite_InOnANullableColumn_MatchesTheListedValuesAndNoNullRow(string property, string value)
    {
        var filters = new Dictionary<string, (string Operator, string Value)> { [property] = ("in", value) };

        QueryFilterService.ValidateFilters<Reading>(filters, EmptyMap, fieldContract: null).IsSuccess
            .Should().BeTrue("a filter that passes validation must run");
        var matched = await QueryFilterService.ApplyFilters(_context.Readings, filters, EmptyMap, fieldContract: null)
            .OrderBy(r => r.Id)
            .Select(r => r.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        matched.Should().Equal(1, 2);
    }

    [Fact]
    public async Task Sqlite_InOnANullableStronglyTypedId_MatchesTheListedValuesAndNoNullRow()
    {
        await using var context = WrappedIdSqliteContext.Create();
        context.Speakers.AddRange(
            new WrappedSpeaker { Id = SpeakerId.From(Guid.NewGuid()), DisplayName = "Ada", SessionId = LineId.From(7) },
            new WrappedSpeaker { Id = SpeakerId.From(Guid.NewGuid()), DisplayName = "Alan", SessionId = LineId.From(8) },
            new WrappedSpeaker { Id = SpeakerId.From(Guid.NewGuid()), DisplayName = "Edsger", SessionId = LineId.From(9) },
            new WrappedSpeaker { Id = SpeakerId.From(Guid.NewGuid()), DisplayName = "Grace", SessionId = null });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        context.ChangeTracker.Clear();
        var filters = new Dictionary<string, (string Operator, string Value)> { [nameof(WrappedSpeaker.SessionId)] = ("in", "7,8") };

        QueryFilterService.ValidateFilters<WrappedSpeaker>(filters, EmptyMap, fieldContract: null).IsSuccess
            .Should().BeTrue("a filter that passes validation must run");
        var matched = await QueryFilterService.ApplyFilters(context.Speakers, filters, EmptyMap, fieldContract: null)
            .OrderBy(s => s.DisplayName)
            .Select(s => s.DisplayName)
            .ToListAsync(TestContext.Current.CancellationToken);

        matched.Should().Equal("Ada", "Alan");
    }

    private static Reading NewReading(int id, int value, Guid reference) => new()
    {
        Id = id,
        Count = value,
        Ticks = value,
        Amount = value + 0.5m,
        TakenOn = new DateTime(2026, 1, value, 0, 0, 0, DateTimeKind.Utc),
        Reference = reference,
    };

    /// <summary>One nullable column per type the built-in strategies filter.</summary>
    public sealed class Reading
    {
        public int Id { get; set; }

        public int? Count { get; set; }

        public long? Ticks { get; set; }

        public decimal? Amount { get; set; }

        public DateTime? TakenOn { get; set; }

        public Guid? Reference { get; set; }
    }

    private sealed class ReadingContext(DbContextOptions<ReadingContext> options) : DbContext(options)
    {
        public DbSet<Reading> Readings => Set<Reading>();

        public static ReadingContext Create()
        {
            var context = new ReadingContext(new DbContextOptionsBuilder<ReadingContext>().UseSqlite("DataSource=:memory:").Options);
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Reading>().Property(r => r.Id).ValueGeneratedNever();
    }
}
