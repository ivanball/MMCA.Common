using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Repositories;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Repositories.Read;

/// <summary>
/// <c>HasNoColumn</c> is what a read refuses a client's sort, filter or lookup name on, so it says yes
/// only when the model is sure: a member EF can query keeps working, and a question the model cannot
/// answer refuses nothing.
/// </summary>
public sealed class EFReadRepositoryColumnTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ColumnTestDbContext _context;

    public EFReadRepositoryColumnTests()
    {
        _connection.Open();
        _context = new ColumnTestDbContext(new DbContextOptionsBuilder<ColumnTestDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Theory]
    [InlineData("Total", true)]
    [InlineData("total", true)]
    [InlineData("Items", true)]
    [InlineData("Size", true)]
    [InlineData("Quantity", false)]
    [InlineData("quantity", false)]
    [InlineData("Shelf", false)] // A reference to another entity: EF orders by its key.
    [InlineData("NoSuchMember", false)] // Not a member at all: the validators refuse it themselves.
    public void HasNoColumn_AnswersFromTheModel(string propertyName, bool expected) =>
        new EFReadRepository<Crate, int>(_context).HasNoColumn(propertyName).Should().Be(expected);

    [Fact]
    public void HasNoColumn_OfAnEntityTheModelDoesNotKnow_IsFalse() =>
        new EFReadRepository<Unmapped, int>(_context).HasNoColumn(nameof(Unmapped.Total)).Should().BeFalse();

    [Fact]
    public void HasNoColumn_ThroughTheProfilingDecorator_IsTheRepositorysAnswer() =>
        new EFReadRepositoryDecorator<Crate, int>(new EFReadRepository<Crate, int>(_context))
            .HasNoColumn(nameof(Crate.Total)).Should().BeTrue();

    [Fact]
    public async Task OrderByAReferenceToAnotherEntity_IsAQueryEfTranslates()
    {
        var act = () => _context.Set<Crate>().OrderBy(c => c.Shelf).ToListAsync(TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync("this is why a reference is not reported as having no column");
    }

    public sealed class Shelf : AuditableBaseEntity<int>;

    public sealed class CrateItem : AuditableBaseEntity<int>;

    public sealed class Unmapped : AuditableBaseEntity<int>
    {
        public int Total => Id;
    }

    public sealed record Measure(int Width, int Height);

    public sealed class Crate : AuditableBaseEntity<int>
    {
        private readonly List<CrateItem> _items = [];

        public int Quantity { get; set; }

        public int Total => Quantity * 2;

        public Shelf? Shelf { get; set; }

        public Measure? Size { get; set; }

        public IReadOnlyCollection<CrateItem> Items => _items;
    }

    private sealed class ColumnTestDbContext(DbContextOptions<ColumnTestDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Crate>(crate =>
            {
                crate.HasOne(c => c.Shelf).WithMany();
                crate.HasMany(c => c.Items).WithOne();
                crate.OwnsOne(c => c.Size);
            });
    }
}
