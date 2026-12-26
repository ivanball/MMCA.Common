using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.MachineClients;
using MMCA.Common.Application.Auth.Passkeys;
using MMCA.Common.Application.Auth.Permissions;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Application.FeatureFlags;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Webhooks;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.FeatureFlags;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.MachineClients;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Persistence.Webhooks;
using MMCA.Common.Infrastructure.Scheduling;
using MMCA.Common.Shared.Identifiers;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Design;

/// <summary>
/// Builds <see cref="SQLServerDbContext"/> instances for <c>dotnet ef</c> design-time commands
/// without the application's DI container. A downstream migrations project implements EF's
/// <c>IDesignTimeDbContextFactory&lt;SQLServerDbContext&gt;</c> in a few lines:
/// <code language="csharp">
/// public sealed class ConferenceDbContextFactory : IDesignTimeDbContextFactory&lt;SQLServerDbContext&gt;
/// {
///     public SQLServerDbContext CreateDbContext(string[] args) =>
///         DesignTimeDbContextHelper.CreateSqlServer(args, options =>
///         {
///             options.ConnectionStrings = new ConnectionStringSettings { SQLServerConnectionString = "...", SQLServerMigrationsAssembly = "..." };
///             options.AddConfigurationAssembly(typeof(ConferenceAssemblyReference).Assembly);
///         });
/// }
/// </code>
/// Invoked as <c>dotnet ef migrations add X --project ... -- --datasource Conference</c>
/// (EF forwards the arguments after <c>--</c> to the factory).
/// <para>
/// <see cref="CreatePostgreSQL"/> and <see cref="CreateSqlite"/> are the symmetric entry points for a
/// PostgreSQL- or SQLite-backed application: the same code path with
/// <c>PostgreSQLConnectionString</c> / <c>PostgreSQLMigrationsAssembly</c> (or their SQLite
/// equivalents) in place of the SQL Server settings.
/// </para>
/// </summary>
public static class DesignTimeDbContextHelper
{
    /// <summary>
    /// Creates a <see cref="SQLServerDbContext"/> for the data source selected by
    /// <see cref="DesignTimeDbContextOptions.DataSourceName"/> or the <c>--datasource</c> argument.
    /// </summary>
    /// <param name="args">The design-time arguments forwarded by <c>dotnet ef</c> (after <c>--</c>).</param>
    /// <param name="configure">Callback configuring connection settings and configuration assemblies.</param>
    /// <returns>A context whose model contains only the selected data source's entities.</returns>
    public static SQLServerDbContext CreateSqlServer(string[] args, Action<DesignTimeDbContextOptions> configure)
    {
        var (services, assemblyProvider, physical) = BuildDesignTimeServices(DataSource.SQLServer, args, configure);

        return new SQLServerDbContext(
            new DbContextOptionsBuilder<SQLServerDbContext>().Options,
            services.BuildServiceProvider(),
            assemblyProvider,
            physical);
    }

    /// <summary>
    /// Creates a <see cref="PostgreSQLDbContext"/> for the data source selected by
    /// <see cref="DesignTimeDbContextOptions.DataSourceName"/> or the <c>--datasource</c> argument,
    /// the PostgreSQL counterpart of <see cref="CreateSqlServer"/>. A migrations project declares
    /// its connection through <c>PostgreSQLConnectionString</c> and its own assembly through
    /// <c>PostgreSQLMigrationsAssembly</c>, on the top-level <c>ConnectionStrings</c> section or on
    /// the matching <c>DataSources</c> entry.
    /// </summary>
    /// <param name="args">The design-time arguments forwarded by <c>dotnet ef</c> (after <c>--</c>).</param>
    /// <param name="configure">Callback configuring connection settings and configuration assemblies.</param>
    /// <returns>A context whose model contains only the selected data source's entities.</returns>
    public static PostgreSQLDbContext CreatePostgreSQL(string[] args, Action<DesignTimeDbContextOptions> configure)
    {
        var (services, assemblyProvider, physical) = BuildDesignTimeServices(DataSource.PostgreSQL, args, configure);

        return new PostgreSQLDbContext(
            new DbContextOptionsBuilder<PostgreSQLDbContext>().Options,
            services.BuildServiceProvider(),
            assemblyProvider,
            physical);
    }

    /// <summary>
    /// Creates a <see cref="SqliteDbContext"/> for the data source selected by
    /// <see cref="DesignTimeDbContextOptions.DataSourceName"/> or the <c>--datasource</c> argument,
    /// the SQLite counterpart of <see cref="CreateSqlServer"/>. A migrations project declares its
    /// connection through <c>SqliteConnectionString</c> and its own assembly through
    /// <c>SqliteMigrationsAssembly</c> on the matching <c>DataSources</c> entry.
    /// </summary>
    /// <param name="args">The design-time arguments forwarded by <c>dotnet ef</c> (after <c>--</c>).</param>
    /// <param name="configure">Callback configuring connection settings and configuration assemblies.</param>
    /// <returns>A context whose model contains only the selected data source's entities.</returns>
    public static SqliteDbContext CreateSqlite(string[] args, Action<DesignTimeDbContextOptions> configure)
    {
        var (services, assemblyProvider, physical) = BuildDesignTimeServices(DataSource.Sqlite, args, configure);

        return new SqliteDbContext(
            new DbContextOptionsBuilder<SqliteDbContext>().Options,
            services.BuildServiceProvider(),
            assemblyProvider,
            physical);
    }

    /// <summary>
    /// Builds the container, assembly provider and resolved physical source every design-time
    /// context needs. Shared by the per-engine factories so all three scaffold against exactly the same
    /// interceptor and options pipeline: a difference between them would show up as a migration that
    /// differs by engine for reasons that have nothing to do with the engine.
    /// </summary>
    /// <param name="engine">The engine whose physical source is resolved.</param>
    /// <param name="args">The design-time arguments forwarded by <c>dotnet ef</c>.</param>
    /// <param name="configure">Callback configuring connection settings and configuration assemblies.</param>
    /// <returns>The populated service collection, the assembly provider, and the resolved source.</returns>
    /// <remarks>
    /// Internal rather than private so the model snapshot tests can build each engine's context over
    /// exactly this wiring with EF's service-provider caching off: the process-wide model cache does
    /// not key on configuration assemblies, so a cached model from another test could otherwise stand
    /// in for the one under test.
    /// </remarks>
    internal static (ServiceCollection Services, IEntityConfigurationAssemblyProvider AssemblyProvider, PhysicalDataSource Physical)
        BuildDesignTimeServices(DataSource engine, string[] args, Action<DesignTimeDbContextOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(configure);

        var designOptions = new DesignTimeDbContextOptions();
        configure(designOptions);

        var logicalName = designOptions.DataSourceName
            ?? ParseDataSourceName(args)
            ?? DataSourceKey.DefaultName;

        var assemblyProvider = new ExplicitAssemblyProvider([.. designOptions.ConfigurationAssemblies]);
        var resolver = new DataSourceResolver(
            Options.Create(designOptions.ConnectionStrings),
            new DataSourcesSettings(designOptions.DataSources),
            NullLogger<DataSourceResolver>.Instance);
        var registry = new EntityDataSourceRegistry(assemblyProvider, resolver);

        // Resolved before the registrations because the model contributors below gate on the
        // PHYSICAL source name, which is not always the logical one asked for: a logical name whose
        // connection matches the top-level one collapses onto Default, and names sharing a
        // connection collapse onto the alphabetically-first of them.
        var physical = resolver.GetPhysical(resolver.ResolveLogical(engine, logicalName));

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IDomainEventDispatcher, NullDomainEventDispatcher>();
        services.AddSingleton<IOutboxSignal, OutboxSignal>();
        services.AddSingleton<AuditSaveChangesInterceptor>();
        services.AddSingleton<DomainEventSaveChangesInterceptor>();
        // The tenant interceptor and the tenancy options are registered unconditionally (the
        // options defaulting to disabled), so `dotnet ef` builds the runtime tenant pipeline for
        // consumers with and without tenancy. Design time never resolves a tenant, so the
        // interceptor is inert and the Tenant query filter short-circuits: the scaffolded migration
        // is identical either way, apart from the TenantId column and index the model declares.
        services.AddSingleton<TenantSaveChangesInterceptor>();
        services.AddSingleton<IOptions<TenancySettings>>(Options.Create(new TenancySettings()));
        // The change-history interceptor and its settings, registered so the design-time save
        // pipeline matches the runtime one here too: the context resolves the interceptor with
        // GetService, so omitting it would still build, but the pipeline would differ by host. The one
        // runtime interceptor left out is OriginSigningSaveChangesInterceptor, which only signs rows
        // a save adds and never touches the model.
        services.AddSingleton<IOptions<AuditTrailSettings>>(
            Options.Create(new AuditTrailSettings { Enabled = designOptions.EnableAuditTrail }));
        services.AddSingleton<AuditTrailSaveChangesInterceptor>();

        // The optional tables (ADR-148). Each Enable* flag adds the SAME contributor the feature's
        // AddX call (or AddInfrastructure) registers at runtime, over settings that say "on, here", and the contributor
        // still decides through its own AppliesTo (so the job table still lands on Default only). A
        // flag left off adds nothing, which is exactly a host that never opted in. The source name
        // is the PHYSICAL one THIS context resolved to, never the logical one asked for: a consumer
        // whose Identity source shares the default connection resolves to "Default", and settings
        // naming the logical source would make the contributor decline, so the scaffold would keep
        // omitting a table the runtime model has. Registered in one fixed order; the context runs
        // them by phase, then in this order.
        var source = physical.Key.Name;
        AddContributorWhen(services, designOptions.EnableScheduler, () => new ScheduledJobModelContributor(
            Options.Create(new SchedulerSettings { Enabled = true })));
        AddContributorWhen(services, designOptions.EnableAuditTrail, () => new AuditTrailModelContributor(
            Options.Create(new AuditTrailSettings { Enabled = true })));
        AddContributorWhen(services, designOptions.EnableRefreshSessions, () => new RefreshSessionModelContributor(
            Options.Create(new RefreshSessionSettings { Enabled = true, DataSourceName = source })));
        AddContributorWhen(services, designOptions.EnableStoredPermissionGrants, () => new PermissionGrantModelContributor(
            Options.Create(new PermissionGrantSettings { DataSourceName = source })));
        AddContributorWhen(services, designOptions.EnableViewAsGrants, () => new ViewAsGrantModelContributor(
            Options.Create(new ViewAsSettings { Enabled = true, DataSourceName = source })));
        AddContributorWhen(services, designOptions.EnableFeatureFlagOverrides, () => new FeatureFlagOverrideModelContributor(
            Options.Create(new FeatureFlagOverrideSettings { DataSourceName = source })));
        AddContributorWhen(services, designOptions.EnablePasskeys, () => new PasskeyCredentialModelContributor(
            Options.Create(new PasskeySettings { Enabled = true, DataSourceName = source })));
        AddContributorWhen(services, designOptions.EnableMachineClients, () => new MachineClientModelContributor(
            Options.Create(new MachineClientSettings { Enabled = true, DataSourceName = source })));
        AddContributorWhen(services, designOptions.EnableWebhooks, () => new WebhookSubscriptionModelContributor(
            Options.Create(new WebhookSettings { Enabled = true, DataSourceName = source })));

        // The host's own contributors, after the framework's, as the host registers them at runtime.
        foreach (var contributor in designOptions.ModelContributors)
        {
            services.AddSingleton(contributor);
        }

        services.AddSingleton<IEntityConfigurationAssemblyProvider>(assemblyProvider);
        services.AddSingleton<IDataSourceResolver>(resolver);
        services.AddSingleton<IEntityDataSourceRegistry>(registry);

        // Strongly typed identifiers (ADR-115): the context reads the registry from its provider to
        // give each wrapped key its value converter, as AddStronglyTypedIds does at runtime. Only
        // registered when the migrations project lists an identifier assembly, so a model without
        // wrappers is built exactly as before.
        if (designOptions.StronglyTypedIdAssemblies.Count > 0)
        {
            services.AddSingleton(new StronglyTypedIdRegistry(designOptions.StronglyTypedIdAssemblies.ToArray()));
        }

        return (services, assemblyProvider, physical);
    }

    /// <summary>Registers a framework model contributor when its <c>Enable*</c> flag is on.</summary>
    /// <param name="services">The design-time service collection.</param>
    /// <param name="enabled">The flag the migrations project set.</param>
    /// <param name="create">Builds the contributor over its "on, here" settings.</param>
    private static void AddContributorWhen(ServiceCollection services, bool enabled, Func<IModelContributor> create)
    {
        if (enabled)
        {
            services.AddSingleton(create());
        }
    }

    /// <summary>
    /// Parses <c>--datasource &lt;Name&gt;</c> or <c>--datasource=Name</c> from the design-time arguments.
    /// </summary>
    /// <returns>The name, or <see langword="null"/> when the argument is absent.</returns>
    /// <exception cref="InvalidOperationException">The argument is present with a missing or blank value.</exception>
    internal static string? ParseDataSourceName(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--datasource", StringComparison.OrdinalIgnoreCase))
            {
                return RequireDataSourceName(i + 1 < args.Length ? args[i + 1] : null);
            }

            if (args[i].StartsWith("--datasource=", StringComparison.OrdinalIgnoreCase))
            {
                return RequireDataSourceName(args[i]["--datasource=".Length..]);
            }
        }

        return null;
    }

    private static string RequireDataSourceName(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException("--datasource requires a value (e.g. -- --datasource Conference).")
            : value;

    private sealed class ExplicitAssemblyProvider(IReadOnlyList<Assembly> assemblies) : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => assemblies;
    }

    private sealed class NullDomainEventDispatcher : IDomainEventDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
