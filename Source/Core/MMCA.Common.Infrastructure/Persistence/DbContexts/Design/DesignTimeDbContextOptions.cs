using System.Reflection;
using MMCA.Common.Infrastructure.Persistence.DataSources;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Design;

/// <summary>
/// Options for <see cref="DesignTimeDbContextHelper"/>. A downstream migrations project supplies
/// its module's configuration assemblies and connection settings; the data source name normally
/// comes from the <c>dotnet ef ... -- --datasource &lt;Name&gt;</c> argument.
/// </summary>
public sealed class DesignTimeDbContextOptions
{
    /// <summary>
    /// Gets or sets the logical data source name to build the context for. When
    /// <see langword="null"/>, the name is parsed from the <c>--datasource</c> design-time
    /// argument, falling back to <c>Default</c>.
    /// </summary>
    public string? DataSourceName { get; set; }

    /// <summary>
    /// Gets or sets the top-level connection strings (the <c>Default</c> source), including
    /// <c>SQLServerMigrationsAssembly</c>.
    /// </summary>
    public ConnectionStringSettings ConnectionStrings { get; set; } = new();

    /// <summary>Gets the named data source entries (mirrors the <c>DataSources</c> configuration section).</summary>
    public Dictionary<string, DataSourceEntrySettings> DataSources { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the recurring job table (<c>ScheduledJobs</c>) is part
    /// of the design-time model, mirroring <c>Scheduler:Enabled</c> at runtime. Defaults to
    /// <see langword="false"/>, so <c>dotnet ef</c> keeps producing exactly the migrations it
    /// produced before the scheduler shipped.
    /// </summary>
    /// <remarks>
    /// Set it to <see langword="true"/> in the migrations project for the <c>Default</c> data source
    /// of a host that calls <c>AddScheduledJobs</c>, and only there: the table is host-scoped, so a
    /// second migrations project that also enabled it would create a second copy. The flag must
    /// match the host's configuration, or the scaffolded migrations and the running model disagree.
    /// </remarks>
    public bool EnableScheduler { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the change-history table (<c>AuditTrailEntries</c>) is
    /// part of the design-time model, mirroring <c>AuditTrail:Enabled</c> at runtime. Defaults to
    /// <see langword="false"/>, so <c>dotnet ef</c> keeps producing exactly the migrations it
    /// produced before the audit trail shipped.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="EnableScheduler"/>, set it in the migrations project of <b>every</b> data
    /// source whose entities are audited: a trail row is written to the database holding the entity
    /// that changed, so each of those databases needs the table. The flag must match the host's
    /// configuration, or the scaffolded migrations and the running model disagree.
    /// </remarks>
    public bool EnableAuditTrail { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the refresh-session table (<c>RefreshSessions</c>) is
    /// part of the design-time model, mirroring <c>RefreshSessions:Enabled</c> at runtime. Defaults
    /// to <see langword="false"/>, so <c>dotnet ef</c> keeps producing exactly the migrations it
    /// produced before multi-device sessions shipped.
    /// </summary>
    /// <remarks>
    /// Set it in the migrations project of the <b>Identity</b> database only, like
    /// <see cref="EnableScheduler"/> and unlike <see cref="EnableAuditTrail"/>: sessions are one
    /// module's data, so a second migrations project that also enabled it would scaffold a second
    /// copy of the table in another database. There is no data-source setting to match here: the
    /// helper registers the source this context actually resolved to, so the flag opens the gate for
    /// exactly the context <c>--datasource</c> selected. The flag must match the host's
    /// <c>RefreshSessions:Enabled</c>, or the scaffolded migrations and the running model disagree
    /// (which is what <c>has-pending-model-changes</c> reports).
    /// </remarks>
    public bool EnableRefreshSessions { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the design-time model maps the stored permission-grants
    /// table (<c>PermissionGrants</c>, ADR-116). Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Set it in the migrations project of the database that <c>AddStoredPermissionGrants</c> targets
    /// (the Identity database, like <see cref="EnableRefreshSessions"/>). The helper registers the
    /// framework's model contributor and points <c>Authentication:PermissionGrants:DataSourceName</c> at the
    /// source this context resolved to, so the flag opens the gate for exactly the context
    /// <c>--datasource</c> selected. The flag must match whether the host calls
    /// <c>AddStoredPermissionGrants</c>, or the scaffolded migrations and the running model disagree.
    /// </remarks>
    public bool EnableStoredPermissionGrants { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the design-time model maps the view-as grant table
    /// (<c>ViewAsGrants</c>, ADR-137), mirroring <c>ViewAs:Enabled</c> AND <c>ViewAs:HostsGrantStore</c>
    /// at runtime. Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Set it in the Identity database's migrations project (like <see cref="EnableRefreshSessions"/>)
    /// when the host enables view-as, and only there: in a multi-service host the other services run
    /// with <c>ViewAs:HostsGrantStore</c> false and map no grant table, so their migrations projects
    /// leave it off. The flag must match what the service's runtime model maps, or the scaffolded
    /// migrations and the running model disagree.
    /// </remarks>
    public bool EnableViewAsGrants { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the design-time model maps the stored feature-flag
    /// override table (<c>FeatureFlagOverrides</c>, ADR-031). Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Set it in the migrations project of each database whose service calls
    /// <c>AddReloadableFeatureFlags</c> (the owning service's own database). The helper registers the
    /// framework's model contributor and points <c>FeatureFlags:DataSourceName</c> at the source this context
    /// resolved to, so the flag opens the gate for exactly the context <c>--datasource</c> selected.
    /// The flag must match whether the service calls <c>AddReloadableFeatureFlags</c>, or the scaffolded
    /// migrations and the running model disagree.
    /// </remarks>
    public bool EnableFeatureFlagOverrides { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the design-time model maps the passkey table
    /// (<c>PasskeyCredentials</c>, ADR-139), mirroring <c>Passkeys:Enabled</c> at runtime. Defaults to
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Set it in the Identity database's migrations project (like <see cref="EnableViewAsGrants"/>)
    /// when the host calls <c>AddPasskeys</c> with <c>Passkeys:Enabled</c> true, and only there. The
    /// helper points <c>Passkeys:DataSourceName</c> at the source this context resolved to, so the flag
    /// opens the gate for exactly the context <c>--datasource</c> selected. The flag must match the
    /// runtime setting, or the scaffolded migrations and the running model disagree.
    /// </remarks>
    public bool EnablePasskeys { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the design-time model maps the machine-client table
    /// (<c>MachineClients</c>, ADR-140), mirroring <c>MachineClients:Enabled</c> at runtime. Defaults to
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Set it in the Identity database's migrations project (like <see cref="EnablePasskeys"/>) when the
    /// host calls <c>AddMachineClients</c> with <c>MachineClients:Enabled</c> true, and only there. The
    /// helper points <c>MachineClients:DataSourceName</c> at the source this context resolved to, so the
    /// flag opens the gate for exactly the context <c>--datasource</c> selected. The flag must match the
    /// runtime setting, or the scaffolded migrations and the running model disagree.
    /// </remarks>
    public bool EnableMachineClients { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the design-time model maps the outbound webhook table
    /// (<c>WebhookSubscriptions</c>), mirroring <c>Webhooks:Enabled</c> at runtime. Defaults to
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Set it in the migrations project of the database <c>Webhooks:DataSourceName</c> names when the host
    /// calls <c>AddWebhooks</c> with <c>Webhooks:Enabled</c> true, and only there. The helper points
    /// <c>Webhooks:DataSourceName</c> at the source this context resolved to, so the flag opens the gate for
    /// exactly the context <c>--datasource</c> selected. The flag must match the runtime setting, or the
    /// scaffolded migrations and the running model disagree.
    /// </remarks>
    public bool EnableWebhooks { get; set; }

    /// <summary>
    /// Gets the assemblies containing the entity type configurations to include in the model.
    /// Must be listed explicitly — the AppDomain scan used at runtime sees nothing at design time.
    /// </summary>
    public IList<Assembly> ConfigurationAssemblies { get; } = [];

    /// <summary>Adds an assembly containing entity type configurations.</summary>
    /// <param name="assembly">The configuration assembly.</param>
    /// <returns>These options, for chaining.</returns>
    public DesignTimeDbContextOptions AddConfigurationAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (!ConfigurationAssemblies.Contains(assembly))
        {
            ConfigurationAssemblies.Add(assembly);
        }

        return this;
    }

    /// <summary>
    /// Points the design-time context at one service's own SQL Server database (database per service,
    /// ADR-006): sets <see cref="DataSourceName"/> to <paramref name="dataSourceName"/> and declares the
    /// ONE named <see cref="DataSources"/> entry for it, with the connection string read from the
    /// <paramref name="connectionStringVariable"/> environment variable (falling back to a trusted
    /// local connection to <paramref name="localDatabaseName"/> when the variable is unset) and the
    /// migrations assembly set to <paramref name="migrationsAssembly"/>.
    /// </summary>
    /// <remarks>
    /// The one named entry is also the <c>Default</c> seed: with no top-level connection string,
    /// <c>DataSourceResolver</c> promotes the single named source to <c>Default</c> exactly as it does
    /// in the running service host (whose configuration declares the same single entry), so the
    /// host-scoped tables gated on the <c>Default</c> source (<c>ScheduledJobs</c>,
    /// <c>RefreshSessions</c> and the like) stay in the scaffolded model. The migrations assembly rides
    /// on the entry, where the collapsed <c>Default</c> source picks it up. Only an unset variable
    /// falls back to the local database; a variable set to an empty string is used as-is.
    /// </remarks>
    /// <param name="dataSourceName">The module's logical data source name (for example <c>"Catalog"</c>).</param>
    /// <param name="connectionStringVariable">The environment variable that may carry the connection string.</param>
    /// <param name="localDatabaseName">The local database to connect to when the variable is unset.</param>
    /// <param name="migrationsAssembly">The assembly holding this database's migrations.</param>
    /// <returns>These options, for chaining.</returns>
    public DesignTimeDbContextOptions UseSqlServerServiceDatabase(
        string dataSourceName,
        string connectionStringVariable,
        string localDatabaseName,
        Assembly migrationsAssembly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataSourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringVariable);
        ArgumentException.ThrowIfNullOrWhiteSpace(localDatabaseName);
        ArgumentNullException.ThrowIfNull(migrationsAssembly);

        var migrationsAssemblyName = migrationsAssembly.GetName().Name
            ?? throw new ArgumentException("The migrations assembly has no name.", nameof(migrationsAssembly));

        DataSourceName = dataSourceName;
        DataSources[dataSourceName] = new DataSourceEntrySettings
        {
            SQLServerConnectionString = Environment.GetEnvironmentVariable(connectionStringVariable)
                ?? $"Server=localhost;Database={localDatabaseName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True",
            SQLServerMigrationsAssembly = migrationsAssemblyName,
        };

        return this;
    }

    /// <summary>
    /// Gets the assemblies whose strongly typed identifiers (ADR-115) the design-time model maps,
    /// mirroring the host's <c>AddStronglyTypedIds(assembly)</c> calls. Empty by default, which
    /// registers no identifier registry and leaves the model exactly as before.
    /// </summary>
    /// <remarks>
    /// List every assembly the host passes to <c>AddStronglyTypedIds</c> whose identifiers this data
    /// source's entities use: without it the design-time model has no value converter for a wrapped
    /// key, and building the model fails naming the property.
    /// </remarks>
    public IList<Assembly> StronglyTypedIdAssemblies { get; } = [];

    /// <summary>Adds an assembly declaring strongly typed identifiers; adding the same assembly twice keeps one entry.</summary>
    /// <param name="assembly">The identifier assembly.</param>
    /// <returns>These options, for chaining.</returns>
    public DesignTimeDbContextOptions AddStronglyTypedIdAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (!StronglyTypedIdAssemblies.Contains(assembly))
        {
            StronglyTypedIdAssemblies.Add(assembly);
        }

        return this;
    }

    /// <summary>
    /// Gets the host's own model contributors (ADR-148) the design-time model applies, after the
    /// framework's (the <c>Enable*</c> flags above), mirroring the contributors the host registers at
    /// runtime. Empty by default, which leaves the model exactly as before.
    /// </summary>
    /// <remarks>
    /// Construct each over the same settings the runtime host binds, with the data source name it gates
    /// on set to the source this migrations project scaffolds: each contributor still decides through
    /// its own <see cref="IModelContributor.AppliesTo"/>, exactly as it does at runtime. A contributor
    /// the host registers but this list omits makes the scaffolded migrations and the running model
    /// disagree.
    /// </remarks>
    public IList<IModelContributor> ModelContributors { get; } = [];

    /// <summary>Adds a host model contributor; adding the same instance twice keeps one entry.</summary>
    /// <param name="contributor">The contributor the host also registers at runtime.</param>
    /// <returns>These options, for chaining.</returns>
    public DesignTimeDbContextOptions AddModelContributor(IModelContributor contributor)
    {
        ArgumentNullException.ThrowIfNull(contributor);
        if (!ModelContributors.Contains(contributor))
        {
            ModelContributors.Add(contributor);
        }

        return this;
    }
}
