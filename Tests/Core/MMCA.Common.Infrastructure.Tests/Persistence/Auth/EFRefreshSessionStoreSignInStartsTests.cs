using System.Data.Common;
using System.Globalization;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;
using StoreUnderTest = MMCA.Common.Infrastructure.Persistence.Auth.EFRefreshSessionStore;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Auth;

/// <summary>
/// <see cref="IRefreshSessionStore.GetSignInStartsAsync"/> against a real SQLite database: the earliest
/// row kept per sign-in, decided in one statement, scoped to the user and to the sign-ins asked for.
/// </summary>
public sealed class EFRefreshSessionStoreSignInStartsTests
{
    private const UserIdentifierType OwnerId = 42;
    private const UserIdentifierType OtherId = 43;

    private static readonly DateTime Start = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReturnsTheEarliestRowOfEachSignIn_RevokedRowsIncluded_WithoutLoadingARow()
    {
        await using var harness = await Harness.CreateAsync();
        var phone = Chain(OwnerId, "phone", Start, rows: 120);
        var laptop = Chain(OwnerId, "laptop", Start.AddDays(1), rows: 3);
        await harness.SeedAsync([.. phone, .. laptop]);
        harness.Counter.Reset();

        var starts = await harness.Store.GetSignInStartsAsync(OwnerId, [phone[0].Id, laptop[0].Id], Ct);

        starts.Should().BeEquivalentTo(new Dictionary<Guid, DateTime>
        {
            [phone[0].Id] = Start,
            [laptop[0].Id] = Start.AddDays(1),
        });
        harness.Counter.Commands.Should().ContainSingle("the database answers for every sign-in at once");
        harness.Counter.RowsRead.Should().BeLessThanOrEqualTo(3, "a device that renewed for months costs one row, not all of its rows");
    }

    [Fact]
    public async Task ReturnsOnlyTheSignInsAskedFor()
    {
        await using var harness = await Harness.CreateAsync();
        var phone = Chain(OwnerId, "phone", Start, rows: 2);
        await harness.SeedAsync([.. phone, .. Chain(OwnerId, "laptop", Start.AddDays(1), rows: 2)]);

        var starts = await harness.Store.GetSignInStartsAsync(OwnerId, [phone[0].Id, phone[0].Id, Guid.NewGuid()], Ct);

        starts.Should().BeEquivalentTo(
            new Dictionary<Guid, DateTime> { [phone[0].Id] = Start },
            "a repeated id counts once and an unknown one is absent");
    }

    [Fact]
    public async Task ASignInWhoseFirstRowsWereRemoved_StartsAtTheOldestRowKept()
    {
        await using var harness = await Harness.CreateAsync();
        var phone = Chain(OwnerId, "phone", Start, rows: 4);
        await harness.SeedAsync(phone[2..]);

        var starts = await harness.Store.GetSignInStartsAsync(OwnerId, [phone[0].Id], Ct);

        starts.Should().ContainKey(phone[0].Id).WhoseValue.Should().Be(phone[2].CreatedAt);
    }

    // -- Controls --
    [Fact]
    public async Task AnotherAccountsSignIn_IsAbsent()
    {
        await using var harness = await Harness.CreateAsync();
        var theirs = Chain(OtherId, "theirs", Start, rows: 2);
        await harness.SeedAsync(theirs);

        var starts = await harness.Store.GetSignInStartsAsync(OwnerId, [theirs[0].Id], Ct);

        starts.Should().BeEmpty();
    }

    [Fact]
    public async Task WithNoSignInAskedFor_AnswersEmptyWithoutAskingTheDatabase()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Counter.Reset();

        var starts = await harness.Store.GetSignInStartsAsync(OwnerId, [], Ct);

        starts.Should().BeEmpty();
        harness.Counter.Commands.Should().BeEmpty();
    }

    /// <summary>A sign-in of <paramref name="rows"/> sessions, each rotated into the next one hour later.</summary>
    private static List<RefreshSession> Chain(UserIdentifierType userId, string tokenPrefix, DateTime start, int rows)
    {
        List<RefreshSession> chain = [RefreshSession.Create(userId, $"{tokenPrefix}-0", start, start.AddDays(7)).Value!];
        for (var i = 1; i < rows; i++)
        {
            var createdAt = start.AddHours(i);
            var token = string.Create(CultureInfo.InvariantCulture, $"{tokenPrefix}-{i}");
            var successor = chain[^1].CreateSuccessor(token, createdAt, createdAt.AddDays(7)).Value!;
            chain[^1].Revoke(createdAt, RefreshSession.ReasonRotated, successor.TokenHash);
            chain.Add(successor);
        }

        return chain;
    }

    /// <summary>Counts the reads EF sends and the rows it takes from each (one more for the end of a result).</summary>
    private sealed class QueryCounter : DbCommandInterceptor
    {
        public int RowsRead { get; private set; }

        public List<string> Commands { get; } = [];

        public void Reset()
        {
            RowsRead = 0;
            Commands.Clear();
        }

        public override InterceptionResult DataReaderDisposing(
            DbCommand command,
            DataReaderDisposingEventData eventData,
            InterceptionResult result)
        {
            RowsRead += eventData.ReadCount;
            return base.DataReaderDisposing(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ApplicationDbContext _context;

        private Harness(SqliteConnection connection, ApplicationDbContext context, IRefreshSessionStore store, QueryCounter counter)
        {
            _connection = connection;
            _context = context;
            Store = store;
            Counter = counter;
        }

        public IRefreshSessionStore Store { get; }

        public QueryCounter Counter { get; }

        public static async Task<Harness> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync(CancellationToken.None);
            var counter = new QueryCounter();
            ApplicationDbContext context = RefreshSessionCleanupServiceTests.SessionCleanupTestContext.Create(connection, counter);

            var dbContextFactory = new Mock<IDbContextFactory>();
            dbContextFactory.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(context);
            var store = new StoreUnderTest(
                dbContextFactory.Object,
                new EmptyEntityDataSourceRegistry(),
                Mock.Of<IDataSourceResolver>(),
                Options.Create(new RefreshSessionSettings { Enabled = true }));

            return new Harness(connection, context, store, counter);
        }

        public async Task SeedAsync(IReadOnlyList<RefreshSession> sessions)
        {
            _context.AddRange(sessions);
            await _context.SaveChangesAsync(CancellationToken.None);
            _context.ChangeTracker.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            await _context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
