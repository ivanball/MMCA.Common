using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Shared.Abstractions;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>
/// A host as an app composes it: <c>AddInfrastructure</c>, <c>AddMultiTenancy</c> and
/// <c>AddMmcaApplicationPipeline</c> over in-memory SQLite, with tenancy on unless a test turns it
/// off. The interceptors, the dispatcher, the in-process event bus, the scoped context factory and
/// the ambient carriers are the registered ones; no hosted service runs, so nothing but the
/// in-process dispatch can call a handler.
/// </summary>
internal sealed class HandlerScopeHost : IAsyncDisposable
{
    private static int _lastId;

    private readonly List<SqliteConnection> _keepAlive = [];
    private ServiceProvider _services = null!;

    private HandlerScopeHost()
    {
    }

    public IServiceProvider Services => _services;

    public HandlerWork Work => _services.GetRequiredService<HandlerWork>();

    /// <summary>Starts a host.</summary>
    /// <param name="outbox">Whether events are backed by outbox rows (both dispatch loops exist).</param>
    /// <param name="tenancy">Whether tenancy is enabled.</param>
    /// <param name="tenantWithOwnDatabase">A tenant the Default source is overridden for, or null.</param>
    /// <param name="configure">Adds the registrations of an opt-in capability.</param>
    public static async Task<HandlerScopeHost> StartAsync(
        bool outbox = false,
        bool tenancy = true,
        string? tenantWithOwnDatabase = null,
        Action<IServiceCollection, IConfiguration>? configure = null)
    {
        var host = new HandlerScopeHost();
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:SqliteConnectionString"] = await host.NewDatabaseAsync(),
            ["MessageBus:EnableOutbox"] = outbox ? "true" : "false",
            ["Tenancy:Enabled"] = tenancy ? "true" : "false",
        };
        if (tenantWithOwnDatabase is not null)
        {
            values[$"Tenancy:Tenants:{tenantWithOwnDatabase}:DataSources:Default:SqliteConnectionString"] = await host.NewDatabaseAsync();
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IModelContributor, HandlerScopeModelContributor>();
        services.AddSingleton<HandlerWork>();
        services.AddInfrastructure(configuration);
        services.AddMultiTenancy(configuration);
        configure?.Invoke(services, configuration);
        services.AddMmcaApplicationPipeline(pipeline => pipeline.Register(static s =>
        {
            s.AddSingleton<IDomainEventHandler<TicketOpened>, TicketOpenedHandler>();
            s.AddSingleton<IIntegrationEventHandler<TicketPublished>, TicketPublishedHandler>();
        }));
        host._services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await host.CreateSchemaAsync(tenantId: null);
        if (tenantWithOwnDatabase is not null)
        {
            await host.CreateSchemaAsync(tenantWithOwnDatabase);
        }

        return host;
    }

    /// <summary>A scope resolved the way the request middleware resolves one.</summary>
    public AsyncServiceScope NewScope(string? tenantId, string? correlationId = null)
    {
        var scope = _services.CreateAsyncScope();
        if (tenantId is not null)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
        }

        if (correlationId is not null)
        {
            scope.ServiceProvider.GetRequiredService<ICorrelationContext>().SetCorrelationId(correlationId);
        }

        return scope;
    }

    /// <summary>Restores a background hop onto <paramref name="scope"/>, as the outbox and broker hops do.</summary>
    public static IDisposable EnterHop(AsyncServiceScope scope, int? userId, string? tenantId, string correlationId = "corr-hop") =>
        AmbientOrigin.Restore(scope.ServiceProvider, userId, userId is null ? null : "HopRole", null, tenantId, correlationId, "Test");

    /// <summary>Publishes a principal the way ASP.NET Core does for the length of a request.</summary>
    public void SetHttpUser(ClaimsPrincipal? user) =>
        _services.GetRequiredService<IHttpContextAccessor>().HttpContext = user is null ? null : new DefaultHttpContext { User = user };

    public static ApplicationDbContext Context(IServiceProvider scope) =>
        scope.GetRequiredService<IDbContextFactory>().GetDbContext(DataSourceKey.Default(DataSource.Sqlite));

    /// <summary>Saves one aggregate per step in <paramref name="scope"/>, each raising a <see cref="TicketOpened"/>.</summary>
    public static async Task RaiseAsync(IServiceProvider scope, CancellationToken cancellationToken, params string[] steps)
    {
        var ticket = new Ticket { Id = NextId() };
        foreach (var step in steps)
        {
            ticket.Record(new TicketOpened(step));
        }

        Context(scope).Set<Ticket>().Add(ticket);
        await scope.GetRequiredService<IDbContextFactory>().SaveChangesAsync(cancellationToken);
    }

    /// <summary>Runs <paramref name="unit"/> in one committed transaction of <paramref name="scope"/>, as an <c>ITransactional</c> command does.</summary>
    public static async Task InTransactionAsync(IServiceProvider scope, Func<CancellationToken, Task> unit)
    {
        var factory = scope.GetRequiredService<IDbContextFactory>();
        await factory.ExecuteInTransactionAsync(
            async ct =>
            {
                _ = Context(scope);
                await unit(ct);
                return Result.Success();
            },
            TestContext.Current.CancellationToken);
    }

    /// <summary>Adds a note in <paramref name="scope"/>; the save interceptor stamps the scope's tenant.</summary>
    public static async Task AddNoteAsync(IServiceProvider scope, string text, CancellationToken cancellationToken)
    {
        Context(scope).Set<TenantNote>().Add(new TenantNote { Id = NextId(), Text = text });
        await scope.GetRequiredService<IDbContextFactory>().SaveChangesAsync(cancellationToken);
    }

    /// <summary>The notes the tenant filter lets <paramref name="scope"/> read.</summary>
    public static Task<List<string>> ReadNotesAsync(IServiceProvider scope, CancellationToken cancellationToken) =>
        Context(scope).Set<TenantNote>().AsNoTracking().OrderBy(n => n.Id).Select(n => n.Text).ToListAsync(cancellationToken);

    /// <summary>The notes of one tenant, read in a scope of its own.</summary>
    public async Task<List<string>> NotesOfAsync(string tenantId)
    {
        await using var scope = NewScope(tenantId);
        return await ReadNotesAsync(scope.ServiceProvider, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        SetHttpUser(null);
        await _services.DisposeAsync();
        foreach (var connection in _keepAlive)
        {
            await connection.DisposeAsync();
        }
    }

    private static int NextId() => Interlocked.Increment(ref _lastId);

    private async Task CreateSchemaAsync(string? tenantId)
    {
        await using var scope = NewScope(tenantId);
        await Context(scope.ServiceProvider).Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
    }

    private async Task<string> NewDatabaseAsync()
    {
        var connectionString = $"Data Source=handler-scopes-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        _keepAlive.Add(connection);
        return connectionString;
    }
}
