using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Settings;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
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
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Tests.Shared.Persistence;
using Testcontainers.MsSql;

namespace MMCA.Common.Infrastructure.SQLServer.Tests.Messaging;

/// <summary>
/// The two-database proof of owner-routed hand-offs (gaps wave 2026-12-21, items 1 and 17) against a
/// REAL SQL Server: two databases on one server, the real <see cref="DbContextFactory"/>,
/// <see cref="UnitOfWork"/> and <see cref="EntityDataSourceRegistry"/>, and an
/// <see cref="ITransactional"/> command run through the real
/// <see cref="TransactionalCommandDecorator{TCommand, TResult}"/>. The outbox and the deferred-command
/// queue are configured on database A; the aggregate the command changes (<see cref="OwnedCustomer"/>)
/// lives in database B, and the handler publishes and schedules naming it as the owner.
/// <para>
/// The SQLite twin (<c>OwnerRoutedMultiSourceSqliteTests</c> in the unit tier) proves the routing;
/// this one proves the rows commit or roll back on SQL Server's own transactions, one per database.
/// Needs a Docker daemon, so it runs only in the <c>sqlserver-integration</c> CI job.
/// </para>
/// </summary>
public sealed class OwnerRoutedTwoDatabaseSqlServerTests : IAsyncLifetime
{
    private const string DatabaseA = "MmcaOwnerRoutedA";
    private const string DatabaseB = "MmcaOwnerRoutedB";
    private const string DefaultDatabase = "MmcaOwnerRoutedDefault";

    // Same pinned image as SQLServerPersistenceTests, so the tier moves as one when the pin is bumped.
    private readonly MsSqlContainer _sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04").Build();

    private DataSourceResolver _resolver = null!;
    private EntityDataSourceRegistry _registry = null!;
    private ServiceProvider _contextServices = null!;

    private DataSourceKey SourceA => _resolver.ResolveLogical(DataSource.SQLServer, "SourceA");

    private DataSourceKey SourceB => _resolver.ResolveLogical(DataSource.SQLServer, "SourceB");

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sqlServer.StartAsync(ct);

        await using (var master = new SqlConnection(_sqlServer.GetConnectionString()))
        {
            await master.OpenAsync(ct);
            foreach (var database in new[] { DatabaseA, DatabaseB, DefaultDatabase })
            {
                await using var create = master.CreateCommand();
                create.CommandText = "CREATE DATABASE " + database;
                await create.ExecuteNonQueryAsync(ct);
            }
        }

        // No entity of this proof maps to Default, but its database has to exist: an ITransactional
        // command that runs before any repository call begins its unit on the Default source
        // (DbContextFactory.ExecuteInTransactionAsync takes the execution strategy from it).
        var connectionStrings = new ConnectionStringSettings { SQLServerConnectionString = ConnectionString(DefaultDatabase) };
        var dataSources = new DataSourcesSettings(new Dictionary<string, DataSourceEntrySettings>(StringComparer.Ordinal)
        {
            ["SourceA"] = new() { SQLServerConnectionString = ConnectionString(DatabaseA) },
            ["SourceB"] = new() { SQLServerConnectionString = ConnectionString(DatabaseB) },
        });

        _resolver = new DataSourceResolver(Options.Create(connectionStrings), dataSources, NullLogger<DataSourceResolver>.Instance);
        _registry = new EntityDataSourceRegistry(new FixedAssemblyProvider(), _resolver);

        _contextServices = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ILoggerFactory, NullLoggerFactory>()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton<IDomainEventDispatcher, NoOpDomainEventDispatcher>()
            .AddSingleton<IOutboxSignal, OutboxSignal>()
            .AddSingleton<AuditSaveChangesInterceptor>()
            .AddSingleton<DomainEventSaveChangesInterceptor>()
            .AddSingleton<IEntityDataSourceRegistry>(_registry)
            .AddSingleton<IDataSourceResolver>(_resolver)
            .BuildServiceProvider();

        await using var factory = CreateFactory();
        await factory.GetDbContext(SourceA).Database.EnsureCreatedAsync(ct);
        await factory.GetDbContext(SourceB).Database.EnsureCreatedAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_contextServices is not null)
        {
            await _contextServices.DisposeAsync();
        }

        await _sqlServer.DisposeAsync();
    }

    // The change and both hand-offs commit together, in the owner's (second) database.
    [Fact]
    public async Task TransactionalCommand_PublishingAndSchedulingForTheOwner_WritesBothRowsToTheOwnersDatabase()
    {
        var result = await RunAsync(new RegisterCustomer(100, ThrowAfterHandOff: false));

        result.IsSuccess.Should().BeTrue();
        var counts = await CountInAFreshScopeAsync(100);
        counts.CustomerInB.Should().Be(1, "the command's change committed in database B");
        counts.OutboxInB.Should().Be(1, "the event belongs with the customer, so its outbox row commits in the customer's database");
        counts.CommandsInB.Should().Be(1, "the deferred command belongs with the customer, so its row commits in the customer's database");
        counts.OutboxInA.Should().Be(0, "no row may land in the configured database, which would be a second commit");
        counts.CommandsInA.Should().Be(0, "no row may land in the configured database, which would be a second commit");
    }

    // A throw after both hand-offs leaves no change and no row in either database.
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

    private string ConnectionString(string database) =>
        new SqlConnectionStringBuilder(_sqlServer.GetConnectionString()) { InitialCatalog = database }.ConnectionString;

    private async Task<Result> RunAsync(RegisterCustomer command)
    {
        await using var factory = CreateFactory();
        await using var unitOfWork = new UnitOfWork(
            factory,
            new DataSourceService(_registry),
            new RepositoryFactory(_contextServices, Options.Create(new ApplicationSettings())));

        await using var provider = HandOffServices(factory);

        var handler = new RegisterCustomerHandler(
            unitOfWork,
            ActivatorUtilities.CreateInstance<InProcessEventBus>(provider),
            ActivatorUtilities.CreateInstance<InternalCommandScheduler>(provider));

        return await new TransactionalCommandDecorator<RegisterCustomer, Result>(handler, unitOfWork)
            .HandleAsync(command, TestContext.Current.CancellationToken);
    }

    // The configured outbox and deferred-command target is database A: the one the customer does NOT
    // live in, so a row there would be a second commit.
    private ServiceProvider HandOffServices(IDbContextFactory factory) =>
        new ServiceCollection()
            .AddSingleton(factory)
            .AddSingleton<IDataSourceResolver>(_resolver)
            .AddSingleton<IEntityDataSourceRegistry>(_registry)
            .AddSingleton<FrameworkTableTargets>()
            .AddSingleton<IDomainEventDispatcher, NoOpDomainEventDispatcher>()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton(Options.Create(new OutboxSettings { DataSource = DataSource.SQLServer, DatabaseName = "SourceA" }))
            .AddSingleton(Options.Create(new MessageBusSettings { EnableOutbox = true }))
            .AddSingleton(Options.Create(new InternalCommandsSettings { DataSource = DataSource.SQLServer, DatabaseName = "SourceA" }))
            .AddSingleton<IInternalCommandSignal, InternalCommandSignal>()
            .AddSingleton(new InternalCommandOriginCapture(new AnonymousUser(), new TenantContext(), new CorrelationContext()))
            .BuildServiceProvider();

    /// <summary>Counts what committed, through a new factory so no tracked state of the run is read.</summary>
    private async Task<Counts> CountInAFreshScopeAsync(int customerId)
    {
        await using var factory = CreateFactory();
        var contextA = factory.GetDbContext(SourceA);
        var contextB = factory.GetDbContext(SourceB);
        var ct = TestContext.Current.CancellationToken;

        return new Counts(
            await contextB.Set<OwnedCustomer>().IgnoreQueryFilters().CountAsync(c => c.Id == customerId, ct),
            await contextA.Set<OutboxMessage>().CountAsync(ct),
            await contextB.Set<OutboxMessage>().CountAsync(ct),
            await contextA.Set<InternalCommandMessage>().CountAsync(ct),
            await contextB.Set<InternalCommandMessage>().CountAsync(ct));
    }

    private DbContextFactory CreateFactory() =>
        new(
            new PhysicalDbContextFactory(_contextServices, _resolver, new FixedAssemblyProvider()),
            _registry,
            _resolver,
            new AnonymousUser(),
            new TenantContext(),
            Options.Create(new TenancySettings()));

    private sealed record Counts(int CustomerInB, int OutboxInA, int OutboxInB, int CommandsInA, int CommandsInB);

    /// <summary>The aggregate the command changes; it lives in database B.</summary>
    public sealed class OwnedCustomer : AuditableAggregateRootEntity<int>
    {
        public string Name { get; set; } = string.Empty;
    }

    [UseDatabase("SourceB")]
    private sealed class OwnedCustomerConfiguration : EntityTypeConfigurationSQLServer<OwnedCustomer, int>
    {
        public override void Configure(EntityTypeBuilder<OwnedCustomer> builder)
        {
            base.Configure(builder);

            builder.Property(p => p.Name).IsRequired().HasMaxLength(80);
        }
    }

    /// <summary>A request with no signed-in user.</summary>
    private sealed class AnonymousUser : ICurrentUserService
    {
        public ClaimsPrincipal User { get; } = new(new ClaimsIdentity());

        public UserIdentifierType? UserId => null;

        public string? Role => null;

        public T? GetClaimValue<T>(string claimType)
            where T : struct, IParsable<T> => null;
    }

    /// <summary>Registers a customer (database B), then publishes and schedules for it.</summary>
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
            await unitOfWork.GetRepository<OwnedCustomer, int>()
                .AddAsync(new OwnedCustomer { Id = command.CustomerId, Name = "Customer-" + command.CustomerId.ToString(CultureInfo.InvariantCulture) }, cancellationToken).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await eventBus.PublishForAsync<OwnedCustomer>(new CustomerRegistered(command.CustomerId), cancellationToken).ConfigureAwait(false);
            var scheduled = await scheduler.ScheduleForAsync<OwnedCustomer>(new WelcomeCustomer(command.CustomerId), runAt: null, cancellationToken).ConfigureAwait(false);
            if (scheduled.IsFailure)
                return Result.Failure(scheduled.Errors);

            if (command.ThrowAfterHandOff)
                throw new InvalidOperationException("A later step failed after the hand-off.");

            return Result.Success();
        }
    }
}
