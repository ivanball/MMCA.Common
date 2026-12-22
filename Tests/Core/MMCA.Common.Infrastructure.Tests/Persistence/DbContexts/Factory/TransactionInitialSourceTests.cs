using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
/// Which database <see cref="DbContextFactory.ExecuteInTransactionAsync{TResult}"/> opens when a
/// transactional command starts before anything touched a repository: one the host maps entities to
/// (the default source when it is one of them), never a default database nothing is stored in.
/// </summary>
public sealed class TransactionInitialSourceTests : IDisposable
{
    private static readonly DataSourceKey Default = DataSourceKey.Default(DataSource.SQLServer);
    private static readonly DataSourceKey Catalog = new(DataSource.SQLServer, "Catalog");
    private static readonly DataSourceKey Orders = new(DataSource.SQLServer, "Orders");
    private static readonly DataSourceKey Documents = new(DataSource.CosmosDB, "Archive");

    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            owned.Dispose();
        }
    }

    [Fact]
    public async Task UnmappedDefaultThatIsUnreachable_TheCommandStillCommitsInTheMappedSource()
    {
        var host = CreateHost(Default, Orders);

        var result = await SaveOneInTransactionAsync(host.Factory, Orders);

        result.IsSuccess.Should().BeTrue();
        (await CountAsync(host.Factory, Orders)).Should().Be(1);
        host.Opened.Should().Equal([Orders], "nothing is stored in the default database, so nothing may need it");
    }

    [Fact]
    public async Task UnmappedDefaultThatIsUnreachable_AFailedResultStillRollsTheMappedSourceBack()
    {
        var host = CreateHost(Default, Orders);

        var result = await SaveOneInTransactionAsync(host.Factory, Orders, Result.Failure(Error.Validation("Order.Refused", "refused")));

        result.IsFailure.Should().BeTrue();
        (await CountAsync(host.Factory, Orders)).Should().Be(0);
    }

    [Fact]
    public async Task SourceThatHasNoTransactions_IsPassedOverForOneThatDoes()
    {
        var host = CreateHost(Default, Documents, Orders);

        (await SaveOneInTransactionAsync(host.Factory, Orders)).IsSuccess.Should().BeTrue();

        host.Opened.Should().Equal(Orders);
    }

    [Fact]
    public async Task SeveralMappedSources_TheSameOneIsOpenedWhateverOrderTheRegistryReportsThemIn()
    {
        var forward = CreateHost(Default, Catalog, Orders);
        var backward = CreateHost(Default, Orders, Catalog);

        await RunEmptyTransactionAsync(forward.Factory);
        await RunEmptyTransactionAsync(backward.Factory);

        forward.Opened.Should().ContainSingle();
        backward.Opened.Should().Equal(forward.Opened, "the registry reports a set, so its order must not pick the database");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultThatIsMapped_IsTheOneOpened(bool reportedFirst)
    {
        var host = CreateHost(null, reportedFirst ? [Default, Catalog] : [Catalog, Default]);

        await RunEmptyTransactionAsync(host.Factory);

        host.Opened.Should().Equal(Default);
    }

    [Fact]
    public async Task NoSourceInUse_FallsBackToTheDefault()
    {
        var host = CreateHost(null);

        await RunEmptyTransactionAsync(host.Factory);

        host.Opened.Should().Equal(Default);
    }

    private static Task<Result> SaveOneInTransactionAsync(DbContextFactory factory, DataSourceKey source, Result? outcome = null) =>
        factory.ExecuteInTransactionAsync(
            async ct =>
            {
                factory.GetDbContext(source).Set<TestAggregate>().Add(new TestAggregate { Id = 1, Name = "Test" });
                await factory.SaveChangesAsync(ct);
                return outcome ?? Result.Success();
            },
            TestContext.Current.CancellationToken);

    private static Task<Result> RunEmptyTransactionAsync(DbContextFactory factory) =>
        factory.ExecuteInTransactionAsync(_ => Task.FromResult(Result.Success()), TestContext.Current.CancellationToken);

    private static Task<int> CountAsync(DbContextFactory factory, DataSourceKey source) =>
        factory.GetDbContext(source).Set<TestAggregate>().AsNoTracking().CountAsync(TestContext.Current.CancellationToken);

    /// <summary>
    /// A host whose registry reports <paramref name="inUse"/>, each relational source being its own
    /// SQLite database, with an optional source whose server does not answer.
    /// </summary>
    private Host CreateHost(DataSourceKey? unreachable, params DataSourceKey[] inUse)
    {
        var opened = new List<DataSourceKey>();
        var physicalFactory = new Mock<IPhysicalDbContextFactory>();
        physicalFactory.Setup(f => f.Create(It.IsAny<DataSourceKey>())).Returns((DataSourceKey key) =>
        {
            opened.Add(key);
            return CreateContext(key, reachable: key != unreachable);
        });
        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns(inUse);

        var factory = new DbContextFactory(
            physicalFactory.Object,
            registry.Object,
            new DefaultDataSourceResolver(),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<ITenantContext>(),
            Options.Create(new TenancySettings()));
        _owned.Add(factory);
        return new Host(factory, opened);
    }

    private TransactionTestDbContext CreateContext(DataSourceKey key, bool reachable)
    {
        if (key.Engine == DataSource.CosmosDB)
        {
            throw new InvalidOperationException($"{key} cannot hold a transaction, so a transaction has no reason to open it.");
        }

        var connection = new SqliteConnection("DataSource=:memory:");
        _owned.Add(connection);
        connection.Open();
        var context = TransactionTestDbContext.Create(connection, Mock.Of<IDomainEventDispatcher>());
        _owned.Add(context);

        if (!reachable)
        {
            // Every later attempt to open it fails, as it does against a server that is not there.
            connection.Close();
            connection.ConnectionString = $"Data Source={Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "absent.db")};Mode=ReadWrite";
        }

        return context;
    }

    private sealed record Host(DbContextFactory Factory, IReadOnlyList<DataSourceKey> Opened);
}
