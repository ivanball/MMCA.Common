using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Repositories;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Repositories.Read;

/// <summary>
/// What the tracking argument of the by-id read with includes means for the CHILD it loads: a change to
/// it reaches the database only when tracking was asked for.
/// </summary>
public sealed class EFReadRepositoryIncludeTrackingTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public EFReadRepositoryIncludeTrackingTests()
    {
        _connection.Open();
        using var context = CreateContext();
        context.Database.EnsureCreated();
        context.Add(new Parent { Id = 1, Children = { new Child { Id = 10, Name = "before" } } });
        context.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    [Theory]
    [InlineData(true, "after")]
    [InlineData(false, "before")]
    public async Task AChangeToAnIncludedChild_IsSavedOnlyWhenTrackingWasAskedFor(bool asTracking, string stored)
    {
        await using (var context = CreateContext())
        {
            var parent = await new EFReadRepository<Parent, int>(context)
                .GetByIdAsync(1, [nameof(Parent.Children)], asTracking, TestContext.Current.CancellationToken);

            parent!.Children.Should().ContainSingle().Which.Name = "after";
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var verification = CreateContext();
        (await verification.Set<Child>().AsNoTracking().SingleAsync(TestContext.Current.CancellationToken))
            .Name.Should().Be(stored);
    }

    private ParentContext CreateContext() =>
        new(new DbContextOptionsBuilder<ParentContext>().UseSqlite(_connection).Options);

    public sealed class Parent : AuditableBaseEntity<int>
    {
        public List<Child> Children { get; } = [];
    }

    public sealed class Child : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;
    }

    private sealed class ParentContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Child>().Property(c => c.Id).ValueGeneratedNever();
            modelBuilder.Entity<Parent>(b =>
            {
                b.Property(p => p.Id).ValueGeneratedNever();
                b.HasMany(p => p.Children).WithOne();
            });
        }
    }
}
