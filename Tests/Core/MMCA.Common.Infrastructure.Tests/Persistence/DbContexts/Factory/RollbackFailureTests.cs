using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
using static MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.DbContextFactoryCommitAmbiguityTests;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.Factory;

/// <summary>
/// A rollback that itself fails is logged, never replaces the failure that caused it, and never leaves
/// a transaction open for the retry to commit. Two databases, each on its own SQLite connection, and an
/// execution strategy that retries on any exception.
/// </summary>
public sealed class RollbackFailureTests : IAsyncLifetime
{
    private static readonly DataSourceKey First = DataSourceKey.Default(DataSource.SQLServer);
    private static readonly DataSourceKey Second = new(DataSource.SQLServer, "Orders");

    private readonly RecordingLogger<DbContextFactory> _logger = new();
    private readonly SqliteConnection _firstConnection = new("DataSource=:memory:");
    private readonly SqliteConnection _secondConnection = new("DataSource=:memory:");
    private readonly InvalidOperationException _rollbackError = new("This SqlTransaction has completed");
    private CommitFailingDbContext _first = null!;
    private CommitFailingDbContext _second = null!;
    private ServiceProvider _provider = null!;
    private DbContextFactory _sut = null!;

    public async ValueTask InitializeAsync()
    {
        await _firstConnection.OpenAsync();
        await _secondConnection.OpenAsync();
        _first = CommitFailingDbContext.Create(_firstConnection, Mock.Of<IDomainEventDispatcher>(), _logger);
        _second = CommitFailingDbContext.Create(_secondConnection, Mock.Of<IDomainEventDispatcher>(), _logger);

        var physicalFactory = new Mock<IPhysicalDbContextFactory>();
        physicalFactory.Setup(f => f.Create(First)).Returns(_first);
        physicalFactory.Setup(f => f.Create(Second)).Returns(_second);
        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);

        _provider = new ServiceCollection()
            .AddSingleton(physicalFactory.Object)
            .AddSingleton(registry.Object)
            .AddSingleton<IDataSourceResolver>(new DefaultDataSourceResolver())
            .AddSingleton(Mock.Of<ICurrentUserService>())
            .AddSingleton(Mock.Of<ITenantContext>())
            .AddSingleton(Options.Create(new TenancySettings()))
            .AddScoped<DbContextFactory>()
            .BuildServiceProvider();
        _sut = _provider.GetRequiredService<DbContextFactory>();
    }

    public async ValueTask DisposeAsync()
    {
        await _sut.DisposeAsync();
        await _provider.DisposeAsync();
        await _first.DisposeAsync();
        await _second.DisposeAsync();
        await _firstConnection.DisposeAsync();
        await _secondConnection.DisposeAsync();
    }

    [Fact]
    public async Task OperationFails_AndTheRollbackFails_LogsTheRollbackAndKeepsTheOriginalError()
    {
        _first.FailRollbackWith = _rollbackError;
        var original = new TimeoutException("the operation failed");

        var act = async () => await _sut.ExecuteInTransactionAsync<Result>(_ => throw original);

        (await act.Should().ThrowAsync<RetryLimitExceededException>()).And.InnerException.Should().BeSameAs(original);
        _logger.Entries.Should().HaveCount(4, "each of the four attempts failed to roll back")
            .And.OnlyContain(entry => entry.Level == LogLevel.Warning
                && entry.Exception == _rollbackError
                && entry.Message.Contains(First.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task CommitFails_AndALaterSourceFailsToRollBack_LogsThatSource()
    {
        _first.FailCommitWith = new TimeoutException("commit acknowledgement lost");
        _second.FailRollbackWith = _rollbackError;

        var act = async () => await _sut.ExecuteInTransactionAsync(
            async ct =>
            {
                await AddAsync(First, 1, ct);
                await AddAsync(Second, 1, ct);
                return Result.Success();
            });

        (await act.Should().ThrowAsync<TransactionCommitAmbiguousException>())
            .And.InnerException.Should().BeSameAs(_first.FailCommitWith);
        var entry = _logger.Entries.Should().ContainSingle().Which;
        entry.Exception.Should().BeSameAs(_rollbackError);
        entry.Message.Should().Contain(Second.ToString());
    }

    [Fact]
    public async Task FirstSourceFailsToRollBack_TheSecondIsStillRolledBackBeforeTheRetry()
    {
        _first.FailRollbackWith = _rollbackError;

        await RunFailingOnceAsync();

        (await IdsAsync(_second)).Should().Equal(
            [2], "the first attempt's row must not be committed together with the retry's");
        (await IdsAsync(_first)).Should().Equal(2);
    }

    [Fact]
    public async Task ARollbackThatLeavesTheTransactionOpen_IsClosedBeforeTheRetry()
    {
        _first.FailRollbackWith = _rollbackError;
        _first.FailedRollbackLeavesTheTransactionOpen = true;

        await RunFailingOnceAsync();

        (await IdsAsync(_first)).Should().Equal([2], "the retry needs a transaction of its own");
        (await IdsAsync(_second)).Should().Equal(2);
    }

    [Fact]
    public async Task ARollbackThatWorks_LogsNothing()
    {
        await RunFailingOnceAsync();

        _logger.Entries.Should().BeEmpty();
        (await IdsAsync(_first)).Should().Equal(2);
    }

    /// <summary>Attempt n writes row n to both sources; the first attempt then fails, the second succeeds.</summary>
    private async Task RunFailingOnceAsync()
    {
        var attempt = 0;
        var result = await _sut.ExecuteInTransactionAsync(
            async ct =>
            {
                attempt++;
                await AddAsync(First, attempt, ct);
                await AddAsync(Second, attempt, ct);
                return attempt == 1 ? throw new TimeoutException("the first attempt failed") : Result.Success();
            });

        result.IsSuccess.Should().BeTrue();
    }

    private async Task AddAsync(DataSourceKey source, int id, CancellationToken cancellationToken)
    {
        _sut.GetDbContext(source).Set<TestAggregate>().Add(new TestAggregate { Id = id, Name = "Test" });
        await _sut.SaveChangesAsync(cancellationToken);
    }

    private static Task<List<int>> IdsAsync(CommitFailingDbContext context) =>
        context.Set<TestAggregate>().AsNoTracking().Select(row => row.Id).Order().ToListAsync();
}
