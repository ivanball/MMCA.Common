using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Controllers;
using MMCA.Common.API.Pagination;
using MMCA.Common.API.Startup;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Application.Settings;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.CursorFilters;

/// <summary>An enumeration stored as the provider's default (an integer column).</summary>
public enum CursorFilterLevel
{
    /// <summary>The lowest level.</summary>
    Low,

    /// <summary>The middle level.</summary>
    Medium,

    /// <summary>The highest level.</summary>
    High,
}

/// <summary>An enumeration stored as its member name (a text column, through a value conversion).</summary>
public enum CursorFilterStage
{
    /// <summary>Not yet submitted.</summary>
    Draft,

    /// <summary>Submitted and under review.</summary>
    Review,

    /// <summary>Finished.</summary>
    Done,
}

/// <summary>A row with a non-unique sort key, a filterable category and three enumeration columns.</summary>
public sealed class CursorFilterEntity : AuditableBaseEntity<int>
{
    /// <summary>Gets or sets the non-unique name (the sort key).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the category the filter narrows on.</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Gets or sets the priority, stored as an integer.</summary>
    public CursorFilterLevel Priority { get; set; }

    /// <summary>Gets or sets the stage, stored as text.</summary>
    public CursorFilterStage Stage { get; set; }

    /// <summary>Gets or sets the optional severity, stored as a nullable integer.</summary>
    public CursorFilterLevel? Severity { get; set; }
}

/// <summary>The DTO of <see cref="CursorFilterEntity"/>; its properties are the response contract.</summary>
public sealed record CursorFilterDTO : IBaseDTO<int>
{
    /// <inheritdoc />
    public required int Id { get; init; }

    /// <summary>Gets the name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Gets the category.</summary>
    public string Category { get; init; } = string.Empty;

    /// <summary>Gets the priority.</summary>
    public CursorFilterLevel Priority { get; init; }

    /// <summary>Gets the stage.</summary>
    public CursorFilterStage Stage { get; init; }

    /// <summary>Gets the optional severity.</summary>
    public CursorFilterLevel? Severity { get; init; }
}

/// <summary>An opted-in controller over the real query service and the real keyset read.</summary>
[SupportsCursorPaging]
public sealed class CursorFilterItemsController(
    IEntityQueryService<CursorFilterEntity, CursorFilterDTO, int> queryService,
    ILogger<EntityControllerBase<CursorFilterEntity, CursorFilterDTO, int>> logger)
    : EntityControllerBase<CursorFilterEntity, CursorFilterDTO, int>(queryService, logger);

/// <summary>Maps the entity to its DTO field by field.</summary>
internal sealed class CursorFilterMapper : IEntityDTOMapper<CursorFilterEntity, CursorFilterDTO, int>
{
    public CursorFilterDTO MapToDTO(CursorFilterEntity entity) =>
        new()
        {
            Id = entity.Id,
            Name = entity.Name,
            Category = entity.Category,
            Priority = entity.Priority,
            Stage = entity.Stage,
            Severity = entity.Severity,
        };

    public IReadOnlyCollection<CursorFilterDTO> MapToDTOs(IReadOnlyCollection<CursorFilterEntity> entityCollection) =>
        [.. entityCollection.Select(MapToDTO)];
}

/// <summary>A SQLite-mappable context holding the one test entity.</summary>
internal sealed class CursorFilterDbContext(DbContextOptions options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<CursorFilterEntity>(b =>
        {
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).ValueGeneratedNever();
            b.Property(e => e.Name);
            b.Property(e => e.Category);
            b.Property(e => e.Priority);
            b.Property(e => e.Stage).HasConversion<string>();
            b.Property(e => e.Severity);
            b.Ignore(e => e.RowVersion);
        });
}

/// <summary>
/// A started in-memory host serving <see cref="CursorFilterItemsController"/> alone over the real MVC
/// pipeline (so the query string binds exactly as a service host binds it), the real
/// <see cref="EntityQueryService{TEntity, TEntityDTO, TIdentifierType}"/> and the real EF keyset read
/// over an in-memory SQLite database. Nothing between the query string and the SQL is a test double,
/// so a test written against this host does not depend on which layer the filter dictionary is
/// threaded through.
/// </summary>
internal sealed class CursorFilterHost : IAsyncDisposable
{
    /// <summary>
    /// Eight rows. Ordered by (Name, Id): 1 alpha red, 2 alpha blue, 3 bravo blue, 4 bravo red,
    /// 5 charlie red, 6 delta blue, 7 delta red, 8 echo blue. The red rows are 1, 4, 5 and 7, and a
    /// blue row sits between every pair of them in either order. The enumeration columns are spread
    /// so that every equality, inequality and IN filter the tests send has its own answer:
    /// Priority Low = 1, 4, 7 / Medium = 2, 5, 8 / High = 3, 6; Stage Draft = 1, 6, 8 /
    /// Review = 2, 4 / Done = 3, 5, 7; Severity null = 1, 5 / Low = 2, 6 / Medium = 3, 7 / High = 4, 8.
    /// </summary>
    public static readonly (int Id, string Name, string Category, CursorFilterLevel Priority, CursorFilterStage Stage, CursorFilterLevel? Severity)[] Rows =
    [
        (1, "alpha", "red", CursorFilterLevel.Low, CursorFilterStage.Draft, null),
        (2, "alpha", "blue", CursorFilterLevel.Medium, CursorFilterStage.Review, CursorFilterLevel.Low),
        (3, "bravo", "blue", CursorFilterLevel.High, CursorFilterStage.Done, CursorFilterLevel.Medium),
        (4, "bravo", "red", CursorFilterLevel.Low, CursorFilterStage.Review, CursorFilterLevel.High),
        (5, "charlie", "red", CursorFilterLevel.Medium, CursorFilterStage.Done, null),
        (6, "delta", "blue", CursorFilterLevel.High, CursorFilterStage.Draft, CursorFilterLevel.Low),
        (7, "delta", "red", CursorFilterLevel.Low, CursorFilterStage.Done, CursorFilterLevel.Medium),
        (8, "echo", "blue", CursorFilterLevel.Medium, CursorFilterStage.Draft, CursorFilterLevel.High),
    ];

    private readonly SqliteConnection _connection;
    private readonly CursorFilterDbContext _context;
    private readonly WebApplication _app;

    private CursorFilterHost(SqliteConnection connection, CursorFilterDbContext context, WebApplication app)
    {
        _connection = connection;
        _context = context;
        _app = app;
        Client = app.GetTestClient();
    }

    /// <summary>Gets a client bound to the in-memory server.</summary>
    public HttpClient Client { get; }

    /// <summary>Creates the database, seeds <see cref="Rows"/> and starts the host.</summary>
    /// <returns>The started host; the caller disposes it.</returns>
    public static async Task<CursorFilterHost> StartAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var context = new CursorFilterDbContext(new DbContextOptionsBuilder<CursorFilterDbContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        context.AddRange(Rows.Select(r => new CursorFilterEntity
        {
            Id = r.Id,
            Name = r.Name,
            Category = r.Category,
            Priority = r.Priority,
            Stage = r.Stage,
            Severity = r.Severity,
        }));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<CursorFilterEntity, int>()).Returns(CreateReadRepository(context));

        // The paged read runs the real list pipeline over the EF executor, so a filter reaches SQLite
        // exactly as it reaches the production provider. No navigation is declared, so no include.
        var navigation = new Mock<INavigationMetadataProvider>();
        navigation
            .Setup(n => n.BuildIncludes<CursorFilterEntity>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(() => new NavigationMetadata());

        var queryService = new EntityQueryService<CursorFilterEntity, CursorFilterDTO, int>(
            unitOfWork.Object,
            navigation.Object,
            new EntityQueryPipeline(CreateInfrastructure<IQueryableExecutor>("MMCA.Common.Infrastructure.Persistence.EFQueryableExecutor")),
            new CursorFilterMapper(),
            Mock.Of<INavigationPopulator<CursorFilterEntity>>());

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton<IEntityQueryService<CursorFilterEntity, CursorFilterDTO, int>>(queryService);
        builder.Services.AddSingleton(Options.Create(new ApplicationSettings { MaxPageSize = 50 }));
        builder.Services.AddControllers();
        builder.Services.AddCommonApiVersioning();

        // Restricted after the framework registrations, as OpenApiProbeHost explains: the versioning
        // builder puts MVC's default controller discovery back whenever it is absent.
        builder.Services.AddControllers().ConfigureApplicationPartManager(manager =>
        {
            for (int i = manager.FeatureProviders.Count - 1; i >= 0; i--)
            {
                if (manager.FeatureProviders[i] is IApplicationFeatureProvider<ControllerFeature>)
                {
                    manager.FeatureProviders.RemoveAt(i);
                }
            }

            manager.FeatureProviders.Add(new SingleControllerFeatureProvider());
        });

        WebApplication app = builder.Build();
        app.MapControllers();
        await app.StartAsync();

        return new CursorFilterHost(connection, context, app);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    /// <summary>
    /// The framework's EF read repository, which is internal to the Infrastructure assembly: built by
    /// name so the keyset read under test is the production one, whatever signature the filter
    /// dictionary reaches it through.
    /// </summary>
    private static IReadRepository<CursorFilterEntity, int> CreateReadRepository(DbContext context)
    {
        Type open = Type.GetType(
            "MMCA.Common.Infrastructure.Persistence.Repositories.EFReadRepository`2, MMCA.Common.Infrastructure",
            throwOnError: true)!;

        return (IReadRepository<CursorFilterEntity, int>)Activator.CreateInstance(
            open.MakeGenericType(typeof(CursorFilterEntity), typeof(int)),
            context)!;
    }

    /// <summary>Builds an internal Infrastructure type with no constructor arguments, by name.</summary>
    private static T CreateInfrastructure<T>(string typeName) =>
        (T)Activator.CreateInstance(Type.GetType($"{typeName}, MMCA.Common.Infrastructure", throwOnError: true)!)!;

    private sealed class SingleControllerFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(CursorFilterItemsController).GetTypeInfo());
    }
}
