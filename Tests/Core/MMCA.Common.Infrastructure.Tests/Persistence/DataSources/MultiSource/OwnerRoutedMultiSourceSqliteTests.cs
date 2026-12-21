using System.Globalization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Settings;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Persistence.Repositories.Factory;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands;
using MMCA.Common.Shared.Abstractions;
using Moq;
using Customer = MMCA.Common.Infrastructure.Tests.Persistence.DataSources.MultiSourceSqliteIntegrationTests.MultiSourceCustomer;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DataSources.MultiSource;

/// <summary>
/// The two-database proof of owner-routed hand-offs (gaps wave 2026-12-21, items 1 and 17), on the
/// SQLite composition of <see cref="MultiSourceSqliteIntegrationTests"/>: two real database files,
/// the real <see cref="DbContextFactory"/>, <see cref="UnitOfWork"/> and
/// <see cref="EntityDataSourceRegistry"/>, and an <see cref="ITransactional"/> command run through
/// the real <see cref="TransactionalCommandDecorator{TCommand, TResult}"/>. The outbox and the
/// deferred-command queue are configured on SourceA; the aggregate the command changes
/// (<c>MultiSourceCustomer</c>) lives in SourceB, and the handler publishes and schedules naming it as
/// the owner. The event bus (outbox on) and the scheduler are built through
/// <see cref="ActivatorUtilities"/> over a provider that registers the registry, so the optional
/// registry dependency the implementation adds is supplied.
/// </summary>
public sealed class OwnerRoutedMultiSourceSqliteTests : IDisposable
{
    private readonly string _databaseAPath;
    private readonly string _databaseBPath;
    private readonly DataSourceResolver _resolver;
    private readonly EntityDataSourceRegistry _registry;
    private readonly ServiceProvider _contextServices;
    private readonly DbContextFactory _dbContextFactory;
    private readonly UnitOfWork _unitOfWork;
    private readonly ServiceProvider _handOffServices;

    public OwnerRoutedMultiSourceSqliteTests()
    {
        _databaseAPath = Path.Combine(Path.GetTempPath(), $"mmca-owner-routed-a-{Guid.NewGuid():N}.db");
        _databaseBPath = Path.Combine(Path.GetTempPath(), $"mmca-owner-routed-b-{Guid.NewGuid():N}.db");

        var connectionStrings = new ConnectionStringSettings { SQLServerConnectionString = "Server=unused;" };
        var dataSources = new DataSourcesSettings(new Dictionary<string, DataSourceEntrySettings>(StringComparer.Ordinal)
        {
            ["SourceA"] = new() { SqliteConnectionString = $"Data Source={_databaseAPath}" },
            ["SourceB"] = new() { SqliteConnectionString = $"Data Source={_databaseBPath}" },
        });

        _resolver = new DataSourceResolver(Options.Create(connectionStrings), dataSources, NullLogger<DataSourceResolver>.Instance);

        var assemblyProvider = new TestAssemblyProvider();
        _registry = new EntityDataSourceRegistry(assemblyProvider, _resolver);

        _contextServices = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ILoggerFactory, NullLoggerFactory>()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton(Mock.Of<IDomainEventDispatcher>())
            .AddSingleton<IOutboxSignal, OutboxSignal>()
            .AddSingleton<AuditSaveChangesInterceptor>()
            .AddSingleton<DomainEventSaveChangesInterceptor>()
            .AddSingleton<IEntityDataSourceRegistry>(_registry)
            .AddSingleton<IDataSourceResolver>(_resolver)
            .BuildServiceProvider();

        _dbContextFactory = CreateFactory();
        _unitOfWork = new UnitOfWork(
            _dbContextFactory,
            new DataSourceService(_registry),
            new RepositoryFactory(_contextServices, Options.Create(new ApplicationSettings())));

        _dbContextFactory.GetDbContext(SourceA).Database.EnsureCreated();
        _dbContextFactory.GetDbContext(SourceB).Database.EnsureCreated();

        // The configured outbox and deferred-command target is SourceA: the source the customer does
        // NOT live in, so a row there is a second commit.
        _handOffServices = new ServiceCollection()
            .AddSingleton<IDbContextFactory>(_dbContextFactory)
            .AddSingleton<IDataSourceResolver>(_resolver)
            .AddSingleton<IEntityDataSourceRegistry>(_registry)
            .AddSingleton<FrameworkTableTargets>()
            .AddSingleton(Mock.Of<IDomainEventDispatcher>())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton(Options.Create(new OutboxSettings { DataSource = DataSource.Sqlite, DatabaseName = "SourceA" }))
            .AddSingleton(Options.Create(new MessageBusSettings { EnableOutbox = true }))
            .AddSingleton(Options.Create(new InternalCommandsSettings { DataSource = DataSource.Sqlite, DatabaseName = "SourceA" }))
            .AddSingleton(Mock.Of<IInternalCommandSignal>())
            .AddSingleton(new InternalCommandOriginCapture(new AnonymousCurrentUserService(), new TenantContext(), new CorrelationContext()))
            .BuildServiceProvider();
    }

    private DataSourceKey SourceA => _resolver.ResolveLogical(DataSource.Sqlite, "SourceA");

    private DataSourceKey SourceB => _resolver.ResolveLogical(DataSource.Sqlite, "SourceB");

    public void Dispose()
    {
        _handOffServices.Dispose();
        _unitOfWork.Dispose();
        _dbContextFactory.Dispose();
        _contextServices.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TryDelete(_databaseAPath);
        TryDelete(_databaseBPath);
    }

    // -- The change and both hand-offs commit together, in the owner's (second) database --
    [Fact]
    public async Task TransactionalCommand_PublishingAndSchedulingForTheOwner_WritesBothRowsToTheOwnersDatabase()
    {
        var result = await RunAsync(new RegisterCustomer(100, ThrowAfterHandOff: false));

        result.IsSuccess.Should().BeTrue();
        var counts = await CountInAFreshScopeAsync(100);
        counts.CustomerInB.Should().Be(1, "the command's change committed in SourceB");
        counts.OutboxInB.Should().Be(1, "the event belongs with the customer, so its outbox row commits in the customer's database");
        counts.CommandsInB.Should().Be(1, "the deferred command belongs with the customer, so its row commits in the customer's database");
        counts.OutboxInA.Should().Be(0, "no row may land in the configured source, which would be a second commit");
        counts.CommandsInA.Should().Be(0, "no row may land in the configured source, which would be a second commit");
    }

    // -- A throw after both hand-offs leaves nothing anywhere (green today: the configured source is
    // enlisted in the same unit, so today's rows roll back too; pinned so the owner path keeps it) --
    [Fact]
    public async Task TransactionalCommand_ThrowingAfterBothHandOffs_LeavesNoChangeAndNoRowInEitherDatabase()
    {
        var act = () => RunAsync(new RegisterCustomer(200, ThrowAfterHandOff: true));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*after the hand-off*");
        var counts = await CountInAFreshScopeAsync(200);
        counts.CustomerInB.Should().Be(0, "the change rolled back");
        counts.OutboxInA.Should().Be(0);
        counts.OutboxInB.Should().Be(0, "the outbox row rolled back with the change");
        counts.CommandsInA.Should().Be(0);
        counts.CommandsInB.Should().Be(0, "the deferred-command row rolled back with the change");
    }

    private Task<Result> RunAsync(RegisterCustomer command)
    {
        var handler = new RegisterCustomerHandler(
            _unitOfWork,
            ActivatorUtilities.CreateInstance<InProcessEventBus>(_handOffServices),
            ActivatorUtilities.CreateInstance<InternalCommandScheduler>(_handOffServices));

        return new TransactionalCommandDecorator<RegisterCustomer, Result>(handler, _unitOfWork)
            .HandleAsync(command, TestContext.Current.CancellationToken);
    }

    /// <summary>Counts what committed, through a new factory so no tracked state of the run is read.</summary>
    private async Task<Counts> CountInAFreshScopeAsync(int customerId)
    {
        await using var factory = CreateFactory();
        var contextA = factory.GetDbContext(SourceA);
        var contextB = factory.GetDbContext(SourceB);
        var ct = TestContext.Current.CancellationToken;

        return new Counts(
            await contextB.Set<Customer>().IgnoreQueryFilters().CountAsync(c => c.Id == customerId, ct),
            await contextA.Set<OutboxMessage>().CountAsync(ct),
            await contextB.Set<OutboxMessage>().CountAsync(ct),
            await contextA.Set<InternalCommandMessage>().CountAsync(ct),
            await contextB.Set<InternalCommandMessage>().CountAsync(ct));
    }

    private DbContextFactory CreateFactory() =>
        new(
            new PhysicalDbContextFactory(_contextServices, _resolver, new TestAssemblyProvider()),
            _registry,
            _resolver,
            Mock.Of<ICurrentUserService>(),
            Mock.Of<ITenantContext>(),
            Options.Create(new TenancySettings()));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort temp file cleanup.
        }
    }

    private sealed record Counts(int CustomerInB, int OutboxInA, int OutboxInB, int CommandsInA, int CommandsInB);

    private sealed class TestAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<System.Reflection.Assembly> GetConfigurationAssemblies() =>
            [typeof(MultiSourceSqliteIntegrationTests).Assembly];
    }

    /// <summary>Registers a customer (SourceB), then publishes and schedules for it.</summary>
    /// <param name="CustomerId">The new customer's id.</param>
    /// <param name="ThrowAfterHandOff">Whether the handler throws after both hand-offs.</param>
    private sealed record RegisterCustomer(int CustomerId, bool ThrowAfterHandOff) : ICommand<Result>, ITransactional;

    /// <summary>The integration event the handler publishes for the customer.</summary>
    /// <param name="CustomerId">The registered customer's id.</param>
    private sealed record CustomerRegistered(int CustomerId) : BaseIntegrationEvent;

    /// <summary>The deferred command the handler schedules for the customer.</summary>
    /// <param name="CustomerId">The registered customer's id.</param>
    private sealed record WelcomeCustomer(int CustomerId) : IInternalCommand;

    /// <summary>
    /// A transactional handler: saves the customer, then publishes and schedules naming the customer as
    /// the owner, then optionally throws.
    /// </summary>
    private sealed class RegisterCustomerHandler(
        IUnitOfWork unitOfWork,
        IEventBus eventBus,
        IInternalCommandScheduler scheduler) : ICommandHandler<RegisterCustomer, Result>
    {
        public async Task<Result> HandleAsync(RegisterCustomer command, CancellationToken cancellationToken = default)
        {
            await unitOfWork.GetRepository<Customer, int>()
                .AddAsync(new Customer { Id = command.CustomerId, Name = "Customer-" + command.CustomerId.ToString(CultureInfo.InvariantCulture) }, cancellationToken).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await eventBus.PublishForAsync<Customer>(new CustomerRegistered(command.CustomerId), cancellationToken).ConfigureAwait(false);
            var scheduled = await scheduler.ScheduleForAsync<Customer>(new WelcomeCustomer(command.CustomerId), runAt: null, cancellationToken).ConfigureAwait(false);
            if (scheduled.IsFailure)
                return Result.Failure(scheduled.Errors);

            if (command.ThrowAfterHandOff)
                throw new InvalidOperationException("A later step failed after the hand-off.");

            return Result.Success();
        }
    }
}
