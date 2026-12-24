using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Startup;
using MMCA.Common.API.Tests.Identifiers;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Settings;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.API.Tests.Controllers.StoredColumns;

/// <summary>
/// <see cref="ColumnOrdersController"/> over the real MVC pipeline, with the services a host registers
/// (<c>AddInfrastructure</c> and <c>AddMmcaApplicationPipeline</c>) and an in-memory SQLite database.
/// Nothing between the query string and the SQL is a test double, so the tests do not depend on where
/// the framework asks whether a member is stored.
/// </summary>
/// <remarks>
/// Three orders. By title, reference, quantity, parent, contact, city or label each order is
/// 2, 3, 1; by id it is 1, 2, 3, so a sort that was ignored shows.
/// </remarks>
public sealed class ColumnOrderHost : IAsyncLifetime
{
    private readonly string _connectionString = $"Data Source=stored-columns-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private SqliteConnection? _keepAlive;
    private ServiceProvider? _services;
    private AsyncServiceScope _scope;
    private WebApplication? _app;
    private HttpClient? _client;

    /// <summary>Gets a client bound to the in-memory server.</summary>
    public HttpClient Client => _client ?? throw new InvalidOperationException("The host has not started.");

    /// <summary>Gets the registered query service, for a read no action exposes (a sort with no paging).</summary>
    public IEntityQueryService<ColumnOrder, ColumnOrderDTO, int> QueryService =>
        _scope.ServiceProvider.GetRequiredService<IEntityQueryService<ColumnOrder, ColumnOrderDTO, int>>();

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();

        _services = BuildServices(_connectionString);
        await SeedAsync(_services);
        _scope = _services.CreateAsyncScope();

        _app = BuildApp(QueryService);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        if (_services is not null)
        {
            await _scope.DisposeAsync();
            await _services.DisposeAsync();
        }

        if (_keepAlive is not null)
        {
            await _keepAlive.DisposeAsync();
        }
    }

    private static ServiceProvider BuildServices(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:SqliteConnectionString"] = connectionString,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IEntityConfigurationAssemblyProvider, ThisAssembly>();
        services.AddInfrastructure(configuration);
        services.AddStronglyTypedIds(typeof(ProbeOrderId).Assembly);
        services.AddMmcaApplicationPipeline(pipeline => pipeline.Register(static s =>
        {
            s.AddScoped<IEntityDTOMapper<ColumnOrder, ColumnOrderDTO, int>, ColumnOrderMapper>();
            s.AddScoped<IEntityQueryService<ColumnOrder, ColumnOrderDTO, int>, ColumnOrderQueryService>();
        }));

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task SeedAsync(ServiceProvider services)
    {
        await using (var context = services.GetRequiredService<IPhysicalDbContextFactory>().Create(
            services.GetRequiredService<IDataSourceResolver>().ResolveLogical(DataSource.Sqlite, DataSourceKey.DefaultName)))
        {
            await context.Database.EnsureCreatedAsync();
        }

        await using var scope = services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.GetRepository<ColumnOrder, int>().AddRangeAsync(
        [
            Order(1, "charlie", 30, customerId: null),
            Order(2, "alpha", 10, customerId: 7),
            Order(3, "bravo", 20, customerId: null),
        ]);
        await unitOfWork.SaveChangesAsync();
    }

    private static ColumnOrder Order(int id, string name, int quantity, int? customerId)
    {
        var order = new ColumnOrder
        {
            Id = id,
            Title = name,
            Code = "x",
            Quantity = quantity,
            UnitPrice = 2,
            CustomerId = customerId,
            ParentId = ProbeOrderId.From(quantity),
            Contact = Email.Create($"{name}@example.com").Value!,
            ShipTo = Address.Create("1 Main St", null, name, "GA", "30301", "US").Value!,
        };
        order.SetReference(name);
        order.AddLine(new ColumnOrderLine { Id = id });
        return order;
    }

    private static WebApplication BuildApp(IEntityQueryService<ColumnOrder, ColumnOrderDTO, int> queryService)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        // One scope serves the whole fixture: the tests of a class run one at a time.
        builder.Services.AddSingleton(queryService);
        builder.Services.AddSingleton(Options.Create(new ApplicationSettings { MaxPageSize = 50 }));
        builder.Services.AddControllers();
        builder.Services.AddCommonApiVersioning();

        // Restricted after the framework registrations, as CursorFilterHost explains.
        builder.Services.AddControllers().ConfigureApplicationPartManager(manager =>
        {
            for (int i = manager.FeatureProviders.Count - 1; i >= 0; i--)
            {
                if (manager.FeatureProviders[i] is IApplicationFeatureProvider<ControllerFeature>)
                {
                    manager.FeatureProviders.RemoveAt(i);
                }
            }

            manager.FeatureProviders.Add(new OnlyColumnOrders());
        });

        WebApplication app = builder.Build();
        app.MapControllers();
        return app;
    }

    private sealed class ThisAssembly : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [typeof(ColumnOrderHost).Assembly];
    }

    private sealed class OnlyColumnOrders : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(ColumnOrdersController).GetTypeInfo());
    }
}
