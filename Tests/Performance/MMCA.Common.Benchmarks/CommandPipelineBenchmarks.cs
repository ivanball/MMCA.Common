using BenchmarkDotNet.Attributes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Benchmarks;

/// <summary>
/// Allocation coverage for the write path every command in every consumer takes: a fresh scope, the
/// handler resolved through the default decorator pipeline (no opt-in caching), and (for the save) one transaction that loads
/// an aggregate, changes it, stamps its audit fields and writes it with its outbox row. The stack is
/// the one a host composes, <c>AddApplication</c> plus <c>AddInfrastructure</c> plus the decorators,
/// over an in-memory SQLite database, so the numbers hold the framework and EF Core, not a server.
/// </summary>
[MemoryDiagnoser]
public class CommandPipelineBenchmarks : IAsyncDisposable
{
    private const string ConnectionString = "Data Source=mmca-bench;Mode=Memory;Cache=Shared";

    private SqliteConnection? _keepAlive;
    private ServiceProvider? _services;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        // A shared in-memory database lives only as long as one connection to it is open.
        _keepAlive = new SqliteConnection(ConnectionString);
        await _keepAlive.OpenAsync();

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:SqliteConnectionString"] = ConnectionString,
                ["Outbox:DataSource"] = nameof(DataSource.Sqlite),
                ["MessageBus:EnableOutbox"] = "true",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddFeatureManagement();
        services.AddInfrastructure(configuration);
        services.AddEntityConfigurationAssembly(typeof(CommandPipelineBenchmarks).Assembly);
        services.AddMmcaApplicationPipeline(pipeline => pipeline.Register(static s =>
        {
            s.AddScoped<ICommandHandler<PingCommand, Result>, PingHandler>();
            s.AddScoped<ICommandHandler<RepriceCommand, Result>, RepriceHandler>();
        }));
        _services = services.BuildServiceProvider();

        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDbContextFactory>().EnsureCreatedAsync(CancellationToken.None);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.GetRepository<BenchItem, int>().AddAsync(new BenchItem { Id = 1, Price = 1 });
        await unitOfWork.SaveChangesAsync();

        // Prove the measured command writes both rows; one that silently wrote less would pass any ceiling.
        await SendAsync(new RepriceCommand(1));
        await using var check = _keepAlive.CreateCommand();
        check.CommandText = """SELECT (SELECT "Price" FROM "BenchItem") * 10 + (SELECT COUNT(*) FROM "OutboxMessages")""";
        if (await check.ExecuteScalarAsync() is var written and not 21L)
        {
            throw new InvalidOperationException($"The save command did not write the aggregate and its outbox row (read {written}, expected 21).");
        }
    }

    [GlobalCleanup]
    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        if (_keepAlive is not null)
        {
            await _keepAlive.DisposeAsync();
        }
    }

    /// <summary>The pipeline alone: scope, resolution and every default decorator around a handler that does nothing.</summary>
    [Benchmark]
    public Task<Result> CommandPipeline_NoOpHandler() => SendAsync(new PingCommand());

    /// <summary>The save path: one aggregate loaded, changed and saved in a transaction with its outbox row.</summary>
    [Benchmark]
    public Task<Result> CommandPipeline_SavesOneAggregate() => SendAsync(new RepriceCommand(1));

    private async Task<Result> SendAsync<TCommand>(TCommand command)
    {
        await using var scope = _services!.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, Result>>().HandleAsync(command);

        // A command that failed did less work than the one being measured.
        return result.IsSuccess ? result : throw new InvalidOperationException($"{typeof(TCommand).Name} failed.");
    }

    public sealed record PingCommand;

    public sealed record RepriceCommand(int Id) : ITransactional;

    public sealed record BenchItemRepriced(int ItemId, int Price) : BaseIntegrationEvent;

    public sealed class BenchItem : AuditableAggregateRootEntity<int>
    {
        public int Price { get; set; }

        public void Reprice()
        {
            Price++;
            // An integration event always gets an outbox row; a domain event nobody handles does not.
            AddDomainEvent(new BenchItemRepriced(Id, Price));
        }
    }

    private sealed class PingHandler : ICommandHandler<PingCommand, Result>
    {
        public Task<Result> HandleAsync(PingCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class RepriceHandler(IUnitOfWork unitOfWork) : ICommandHandler<RepriceCommand, Result>
    {
        public async Task<Result> HandleAsync(RepriceCommand command, CancellationToken cancellationToken = default)
        {
            var item = await unitOfWork.GetRepository<BenchItem, int>().GetByIdAsync(command.Id, cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("The seeded row is missing.");
            item.Reprice();
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }
    }
}

/// <summary>Maps the benchmark's aggregate to SQLite; found by the assembly scan.</summary>
internal sealed class BenchItemConfiguration : EntityTypeConfigurationSqlite<CommandPipelineBenchmarks.BenchItem, int>;
