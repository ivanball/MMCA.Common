using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Outbox.Processing;

/// <summary>
/// EVT-102: generated-SQL tests for the processor's two fetch statements on every engine the outbox
/// processor drains (SQL Server, PostgreSQL, SQLite; Cosmos has no outbox table). The plain fetch must
/// stay exactly the key-unaware statement a host without ordering keys always ran, and the key-aware
/// fetch must apply the ordering guard (a correlated <c>NOT EXISTS</c> on an earlier pending row of
/// the same key) BEFORE the window is cut, inside the same statement as the ORDER BY and the row
/// limit. <c>ToQueryString</c> renders each statement without a server, so SQL Server and PostgreSQL
/// are checked here without a database; the behaviour itself runs against SQLite in
/// <see cref="OutboxProcessorOrderingTests"/>.
/// </summary>
public sealed class OutboxProcessorFetchSqlTests
{
    private static readonly DateTime Now = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> Engines => new() { "SqlServer", "PostgreSql", "Sqlite" };

    [Theory]
    [MemberData(nameof(Engines))]
    public void PlainFetch_HasNoKeyGuard(string engine)
    {
        using var context = FetchShapeContext.For(engine);

        var sql = OutboxProcessor.PendingCandidates(context.Set<OutboxMessage>(), Now, 50).ToQueryString();

        sql.Should().NotContain("EXISTS", "a host that never declares an ordering key runs the statement it always ran");
        AssertWindowShape(sql, engine);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void KeyAwareFetch_FiltersBlockedRowsBeforeTheWindowIsCut(string engine)
    {
        using var context = FetchShapeContext.For(engine);

        var sql = OutboxProcessor.UnblockedCandidates(context.Set<OutboxMessage>(), Now, 50).ToQueryString();

        sql.Should().Contain("NOT EXISTS", "a keyed row behind an earlier pending row of its key is excluded in SQL");
        var guard = sql[sql.IndexOf("NOT EXISTS", StringComparison.Ordinal)..];
        guard.Should().Contain("OrderingKey").And.Contain("OccurredOn").And.Contain("DeadLetteredOn");
        sql.IndexOf("NOT EXISTS", StringComparison.Ordinal).Should().BeLessThan(
            sql.IndexOf("ORDER BY", StringComparison.Ordinal),
            "the guard is part of the WHERE clause, so blocked rows never occupy a slot of the window");
        AssertWindowShape(sql, engine);
    }

    /// <summary>Both fetches order by OccurredOn then Id and cut the window in the same statement.</summary>
    private static void AssertWindowShape(string sql, string engine)
    {
        var orderBy = sql[sql.IndexOf("ORDER BY", StringComparison.Ordinal)..];
        orderBy.IndexOf("OccurredOn", StringComparison.Ordinal).Should().BeLessThan(
            orderBy.IndexOf("Id", orderBy.IndexOf("OccurredOn", StringComparison.Ordinal), StringComparison.Ordinal));
        if (string.Equals(engine, "SqlServer", StringComparison.Ordinal))
            sql.Should().Contain("TOP(");
        else
            sql.Should().Contain("LIMIT");
    }

    /// <summary>A context that maps only the outbox table, for rendering statements per engine.</summary>
    private sealed class FetchShapeContext(DbContextOptions<FetchShapeContext> options) : DbContext(options)
    {
        private SqliteConnection? _connection;

        public static FetchShapeContext For(string engine)
        {
            var builder = new DbContextOptionsBuilder<FetchShapeContext>();
            SqliteConnection? connection = null;
            switch (engine)
            {
                case "SqlServer":
                    builder.UseSqlServer("Server=unused;Database=unused;Trusted_Connection=True;");
                    break;
                case "PostgreSql":
                    builder.UseNpgsql("Host=unused;Database=unused");
                    break;
                default:
                    connection = new SqliteConnection("DataSource=:memory:");
                    builder.UseSqlite(connection);
                    break;
            }

            return new FetchShapeContext(builder.Options) { _connection = connection };
        }

        public override void Dispose()
        {
            base.Dispose();
            _connection?.Dispose();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<OutboxMessage>(entity =>
            {
                entity.ToTable("OutboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.Property(e => e.Payload).IsRequired();
                entity.Property(e => e.OrderingKey).HasMaxLength(200);
            });
    }
}
