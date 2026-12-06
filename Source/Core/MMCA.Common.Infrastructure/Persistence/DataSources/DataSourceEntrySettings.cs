namespace MMCA.Common.Infrastructure.Persistence.DataSources;

/// <summary>
/// Connection settings for one named (logical) data source under the <c>DataSources</c>
/// configuration section. All properties are optional: any connection string left empty falls back to the
/// corresponding top-level <c>ConnectionStrings</c> value, which collapses the logical name onto
/// the <c>Default</c> physical source (preserving single-database behavior).
/// </summary>
/// <example>
/// <code language="json">
/// "DataSources": {
///   "Conference": {
///     "SQLServerConnectionString": "Server=localhost;Database=ADC_Conference;...",
///     "SQLServerMigrationsAssembly": "MMCA.ADC.Migrations.SqlServer.Conference"
///   }
/// }
/// </code>
/// </example>
public sealed class DataSourceEntrySettings
{
    /// <summary>Gets the Azure Cosmos DB connection string for this source.</summary>
    public string CosmosConnectionString { get; init; } = string.Empty;

    /// <summary>Gets the Cosmos DB database name for this source. Falls back to the top-level name.</summary>
    public string CosmosDatabaseName { get; init; } = string.Empty;

    /// <summary>Gets the PostgreSQL connection string for this source.</summary>
    public string PostgreSQLConnectionString { get; init; } = string.Empty;

    /// <summary>
    /// Gets the assembly containing EF Core migrations for this source's PostgreSQL database.
    /// When empty, a source that collapses onto <c>Default</c> takes the top-level
    /// <c>PostgreSQLMigrationsAssembly</c>. A separate named PostgreSQL source does not fall back the
    /// way <see cref="SQLServerMigrationsAssembly"/> does (to the Default value, with a warning): it
    /// gets no migrations assembly unless its entry declares one here.
    /// </summary>
    public string PostgreSQLMigrationsAssembly { get; init; } = string.Empty;

    /// <summary>Gets the SQLite connection string for this source.</summary>
    public string SqliteConnectionString { get; init; } = string.Empty;

    /// <summary>
    /// Gets the assembly containing EF Core migrations for this source's SQLite database. Empty
    /// leaves EF defaulting to the context assembly, which is <c>MMCA.Common.Infrastructure</c> and
    /// holds no migrations, so a host that migrates its SQLite database declares this the same way
    /// a SQL Server host declares <see cref="SQLServerMigrationsAssembly"/>.
    /// <para>
    /// There is deliberately no top-level fallback: <c>ConnectionStrings</c> carries SQL Server and
    /// PostgreSQL migrations assemblies but no SQLite one, so a SQLite <c>Default</c> source declares
    /// its own here through a <c>DataSources</c> entry that collapses onto Default (an entry whose
    /// connection string equals the top-level one). That keeps a mixed-engine host from silently applying its SQL Server
    /// migrations assembly to a SQLite database.
    /// </para>
    /// </summary>
    public string SqliteMigrationsAssembly { get; init; } = string.Empty;

    /// <summary>Gets the SQL Server connection string for this source.</summary>
    public string SQLServerConnectionString { get; init; } = string.Empty;

    /// <summary>
    /// Gets the assembly containing EF Core migrations for this source's SQL Server database.
    /// Falls back to the top-level <c>SQLServerMigrationsAssembly</c> when empty.
    /// </summary>
    public string SQLServerMigrationsAssembly { get; init; } = string.Empty;
}
