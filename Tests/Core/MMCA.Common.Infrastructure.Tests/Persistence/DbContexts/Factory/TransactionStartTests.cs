using System.Data.Common;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;
using TestAggregate = MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.DbContextFactoryTransactionTests.TestAggregate;
using TransactionTestDbContext = MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.DbContextFactoryTransactionTests.TransactionTestDbContext;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.Factory;

/// <summary>
/// How <see cref="DbContextFactory.ExecuteInTransactionAsync{TResult}"/> starts its transactions: without
/// blocking a thread while the connection pool is busy, and with the caller's cancellation token.
/// </summary>
public sealed class TransactionStartTests : IAsyncLifetime
{
    private static readonly DataSourceKey Default = DataSourceKey.Default(DataSource.SQLServer);

    private readonly string _connectionString = $"Data Source=transaction-start-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly OpeningRecorder _openings = new();
    private readonly StartingRecorder _starts = new();
    private SqliteConnection _keepAlive = null!;
    private SqliteConnection _connection = null!;
    private TransactionTestDbContext _dbContext = null!;
    private DbContextFactory _sut = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync(TestContext.Current.CancellationToken);

        // Closed, so that starting a transaction has to open it, as with a pooled SQL Server connection.
        _connection = new SqliteConnection(_connectionString);
        _dbContext = TransactionTestDbContext.Create(_connection, Mock.Of<IDomainEventDispatcher>(), _openings, _starts);

        var physicalFactory = new Mock<IPhysicalDbContextFactory>();
        physicalFactory.Setup(f => f.Create(It.IsAny<DataSourceKey>())).Returns(_dbContext);
        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);
        _sut = new DbContextFactory(
            physicalFactory.Object,
            registry.Object,
            new DefaultDataSourceResolver(),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<ITenantContext>(),
            Options.Create(new TenancySettings()));

        // Creating the schema opened the connection too; only what the transaction does counts.
        _openings.Clear();
        _starts.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await _sut.DisposeAsync();
        await _dbContext.DisposeAsync();
        await _connection.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }

    [Fact]
    public async Task ATransaction_OpensItsConnectionAndStartsWithoutBlocking()
    {
        (await SaveOneAsync(id: 1, CancellationToken.None)).IsSuccess.Should().BeTrue();

        _openings.Blocking.Should().Be(0, "a thread that waits for the connection pool is lost to every other request");
        _openings.Async.Should().BePositive();
        _starts.Blocking.Should().Be(0);
        _starts.Async.Should().Be(1);
    }

    [Fact]
    public async Task AStartThatIsCancelled_EndsTheWait_AndLeavesTheScopeUsable()
    {
        using var cancellation = new CancellationTokenSource();
        _openings.OnOpening = cancellation.Cancel;

        var act = () => SaveOneAsync(id: 1, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("the caller's token reaches the wait for a connection");
        _openings.OnOpening = null;
        bool? inTransaction = null;
        (await SaveOneAsync(id: 2, CancellationToken.None, () => inTransaction = _dbContext.Database.CurrentTransaction is not null))
            .IsSuccess.Should().BeTrue();
        inTransaction.Should().BeTrue("a start that failed must not make the next unit look like a nested one, which would run without a transaction");
        (await _dbContext.Set<TestAggregate>().AsNoTracking().Select(a => a.Id).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal(2);
    }

    private Task<Result> SaveOneAsync(int id, CancellationToken cancellationToken, Action? inside = null) =>
        _sut.ExecuteInTransactionAsync(
            async ct =>
            {
                inside?.Invoke();
                _sut.GetDbContext(Default).Set<TestAggregate>().Add(new TestAggregate { Id = id, Name = "Test" });
                await _sut.SaveChangesAsync(ct);
                return Result.Success();
            },
            cancellationToken);

    private sealed class OpeningRecorder : DbConnectionInterceptor
    {
        public int Blocking { get; private set; }

        public int Async { get; private set; }

        public Action? OnOpening { get; set; }

        public void Clear() => (Blocking, Async) = (0, 0);

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Blocking++;
            OnOpening?.Invoke();
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Async++;
            OnOpening?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class StartingRecorder : DbTransactionInterceptor
    {
        public int Blocking { get; private set; }

        public int Async { get; private set; }

        public void Clear() => (Blocking, Async) = (0, 0);

        public override InterceptionResult<DbTransaction> TransactionStarting(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result)
        {
            Blocking++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Async++;
            return ValueTask.FromResult(result);
        }
    }
}
