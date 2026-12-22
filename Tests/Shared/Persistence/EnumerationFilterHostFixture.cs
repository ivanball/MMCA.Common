using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.Tests.Shared.Persistence;

/// <summary>An enumeration stored as the provider's default, an integer column. The values are not the ordinals, and zero is a member, so it must not read as empty.</summary>
public enum FilterTicketPriority
{
    Low = 0,
    Medium = 20,
    High = 30,
}

/// <summary>An enumeration stored as its member name, a text column through a value conversion.</summary>
public enum FilterTicketStage
{
    Draft = 0,
    Review = 1,
    Done = 2,
}

/// <summary>A row with one enumeration column per storage form, each with its nullable twin.</summary>
public sealed class FilterTicket : AuditableAggregateRootEntity<int>
{
    public FilterTicketPriority Priority { get; set; }

    public FilterTicketStage Stage { get; set; }

    public FilterTicketPriority? Severity { get; set; }

    public FilterTicketStage? Outcome { get; set; }

    /// <summary>The mapping both engines share; each tier applies it from its own engine's configuration class.</summary>
    public static void Map(EntityTypeBuilder<FilterTicket> builder)
    {
        builder.Property(t => t.Stage).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.Outcome).HasConversion<string>().HasMaxLength(20);
    }
}

/// <summary>The response shape of <see cref="FilterTicket"/>, and so the list of keys a client may filter on.</summary>
public sealed record FilterTicketDTO : IBaseDTO<int>
{
    public required int Id { get; init; }

    public FilterTicketPriority Priority { get; init; }

    public FilterTicketStage Stage { get; init; }

    public FilterTicketPriority? Severity { get; init; }

    public FilterTicketStage? Outcome { get; init; }
}

/// <summary>Maps a <see cref="FilterTicket"/> to its response shape.</summary>
public sealed class FilterTicketMapper : IEntityDTOMapper<FilterTicket, FilterTicketDTO, int>
{
    public FilterTicketDTO MapToDTO(FilterTicket entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return new()
        {
            Id = entity.Id,
            Priority = entity.Priority,
            Stage = entity.Stage,
            Severity = entity.Severity,
            Outcome = entity.Outcome,
        };
    }
}

/// <summary>
/// One database server per test class with the <see cref="FilterTicket"/> rows in it, behind the container
/// a host builds: <c>AddInfrastructure</c> and <c>AddMmcaApplicationPipeline</c>, so the query service, the
/// list pipeline, the repositories and the engine's context are all the registered ones.
/// </summary>
public abstract class EnumerationFilterHostFixture : IAsyncLifetime
{
    private ServiceProvider? _services;

    /// <summary>Gets the engine under test.</summary>
    protected abstract DataSource Engine { get; }

    /// <summary>Gets the host's services.</summary>
    public ServiceProvider Services => _services ?? throw new InvalidOperationException("The fixture has not started.");

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await StartServerAsync(ct);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{Engine}ConnectionString"] = connectionString,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IEntityConfigurationAssemblyProvider, FixedAssemblyProvider>();
        services.AddInfrastructure(configuration);
        services.AddMmcaApplicationPipeline(pipeline => pipeline.Register(static s =>
        {
            s.AddScoped<IEntityDTOMapper<FilterTicket, FilterTicketDTO, int>, FilterTicketMapper>();
            s.AddScoped<IEntityQueryService<FilterTicket, FilterTicketDTO, int>, EntityQueryService<FilterTicket, FilterTicketDTO, int>>();
        }));
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using (var context = CreateContext())
        {
            await context.Database.EnsureCreatedAsync(ct);
        }

        await using var scope = Services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.GetRepository<FilterTicket, int>().AddRangeAsync(Rows(), ct);
        await unitOfWork.SaveChangesAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await StopServerAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>The type the server itself reports for a column of the ticket table.</summary>
    public async Task<string> ReadColumnTypeAsync(string column, CancellationToken cancellationToken)
    {
        await using var context = CreateContext();
        return await context.Database
            .SqlQuery<string>(
                $"SELECT data_type AS \"Value\" FROM information_schema.columns WHERE table_name = {nameof(FilterTicket)} AND column_name = {column}")
            .SingleAsync(cancellationToken);
    }

    /// <summary>Starts the server and returns the connection string of the database to create.</summary>
    protected abstract Task<string> StartServerAsync(CancellationToken cancellationToken);

    /// <summary>Stops the server.</summary>
    protected abstract ValueTask StopServerAsync();

    private static List<FilterTicket> Rows() =>
    [
        new() { Id = 1, Priority = FilterTicketPriority.Low, Stage = FilterTicketStage.Draft, Severity = null, Outcome = null },
        new() { Id = 2, Priority = FilterTicketPriority.Medium, Stage = FilterTicketStage.Review, Severity = FilterTicketPriority.Low, Outcome = null },
        new() { Id = 3, Priority = FilterTicketPriority.High, Stage = FilterTicketStage.Done, Severity = FilterTicketPriority.Medium, Outcome = FilterTicketStage.Done },
        new() { Id = 4, Priority = FilterTicketPriority.Low, Stage = FilterTicketStage.Review, Severity = FilterTicketPriority.High, Outcome = FilterTicketStage.Draft },
        new() { Id = 5, Priority = FilterTicketPriority.Medium, Stage = FilterTicketStage.Done, Severity = null, Outcome = FilterTicketStage.Review },
        new() { Id = 6, Priority = FilterTicketPriority.High, Stage = FilterTicketStage.Draft, Severity = FilterTicketPriority.Low, Outcome = FilterTicketStage.Done },
        new() { Id = 7, Priority = FilterTicketPriority.Low, Stage = FilterTicketStage.Done, Severity = FilterTicketPriority.Medium, Outcome = null },
        new() { Id = 8, Priority = FilterTicketPriority.Medium, Stage = FilterTicketStage.Draft, Severity = FilterTicketPriority.High, Outcome = FilterTicketStage.Draft },
    ];

    private Infrastructure.Persistence.DbContexts.ApplicationDbContext CreateContext() =>
        Services.GetRequiredService<IPhysicalDbContextFactory>().Create(
            Services.GetRequiredService<IDataSourceResolver>().ResolveLogical(Engine, DataSourceKey.DefaultName));
}
