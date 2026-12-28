using System.Collections.ObjectModel;
using System.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Respawn;
using Xunit;

namespace MMCA.Common.Testing.Fixtures;

/// <summary>
/// Shared scaffolding for the per-service integration-test fixtures: boots a service host in-process
/// via the subclass-supplied <see cref="CreateFactory"/> backed by a <b>throwaway SQL Server
/// database</b> — LocalDB by default; override the server portion via the
/// <see cref="SqlBaseEnvironmentVariable"/> environment variable for CI (e.g. a SQL service
/// container). The schema is applied on first start (the host's <c>DatabaseInitStrategy=Migrate</c>
/// runs the module's migrations against the fresh database), data is reset between tests with Respawn
/// (<see cref="ResetDatabaseAsync"/>), and the database is dropped on disposal.
/// <para>
/// Overrides are pushed through <b>process environment variables</b> set before the host is built,
/// because the host reads its connection string / settings at configure-time. The environment is
/// forced to <c>Testing</c> so <c>appsettings.Development.json</c> does not load, and the top-level
/// <c>ConnectionStrings:SQLServerConnectionString</c> points at the throwaway database.
/// </para>
/// <para>
/// A host's <c>appsettings.json</c> normally names its own database under a <c>DataSources</c> entry
/// too (<c>DataSources:Identity:SQLServerConnectionString</c> pointing at a <c>localhost</c> database
/// for standalone runs), and a named entry wins over the top-level string for that module. So the base
/// also reads the host's <c>appsettings.json</c> and <c>appsettings.Testing.json</c> (from the content
/// root <c>WebApplicationFactory</c> uses: the project directory in the Mvc.Testing manifest next to
/// the test assembly, otherwise the test output folder) and re-points every <c>DataSources</c> entry
/// that declares a <c>SQLServerConnectionString</c> at the same throwaway database. Identical strings
/// collapse onto one physical source, so migrations, Respawn and the raw-SQL reads through
/// <see cref="ConnectionString"/> all see one database. A host with no <c>DataSources</c> section gets
/// nothing extra and the resolver collapses onto the top-level string. A subclass that overrides
/// <see cref="UseDatabasePerDataSource"/> to <see langword="true"/> gives each of those entries a throwaway
/// database of its own on the same server instead (<see cref="DataSourceConnectionStrings"/>); the
/// top-level string still names <see cref="ConnectionString"/>, and reset and drop cover every database.
/// </para>
/// <para>
/// A tenant's own connection (<c>Tenancy:Tenants:{tenant}:DataSources:{source}</c> with a
/// <c>SQLServerConnectionString</c>) is re-pointed too, at the throwaway database its source uses in this
/// fixture. The host migrates it there a second time (a no-op), reset and drop already cover it, and every
/// tenant shares one set of tables, so only the framework's tenant filter separates their rows. A fixture
/// that wants a database per tenant sets those values in <see cref="ConfigureTestEnvironment"/>.
/// </para>
/// <para>
/// <b>One fixture at a time.</b> These settings live in the process environment for the fixture's whole
/// life, so two fixtures alive at once would overwrite each other's. Every fixture of this base and of
/// <see cref="CrossServiceFixtureBase"/> therefore takes one process-wide gate in
/// <see cref="InitializeAsync"/> and lets it go in <see cref="DisposeAsync"/>: such fixtures run one after
/// the other in a process, and a second one alive on the same test class or collection waits until
/// <see cref="EnvironmentGateTimeout"/> and throws.
/// </para>
/// <para>
/// Subclasses push their host-specific settings (test JWT keys, throttle lifts, faked gRPC edges) via
/// <see cref="ConfigureTestEnvironment"/>, which runs after the base's own variables and so can
/// replace any of them; every pushed variable is restored on disposal.
/// </para>
/// </summary>
/// <typeparam name="TEntryPoint">The service host's entry-point type (its <c>Program</c> class).</typeparam>
public abstract partial class SqlServerIntegrationTestFixtureBase<TEntryPoint> : IAsyncLifetime, IIntegrationTestFixture
    where TEntryPoint : class
{
    private const string TestEnvironmentName = "Testing";

    private readonly Dictionary<string, string?> _originalEnvironment = [];

    private string _serverBase = string.Empty;
    private string _databaseName = string.Empty;
    private WebApplicationFactory<TEntryPoint>? _factory;
    private Respawner? _respawner;
    private bool _databaseCreated;
    private bool _holdsEnvironmentGate;

    // One per per-source database the host created (database-per-source mode only).
    private readonly List<(string ConnectionString, Respawner Respawner)> _dataSourceRespawners = [];

    /// <summary>The HTTP client created when the host first started (used for fixture setup).</summary>
    public HttpClient? Client { get; private set; }

    /// <summary>
    /// Connection string for the throwaway test database — exposed so SQL-fidelity tests can read the
    /// raw tables directly (e.g. to assert an integration event landed in the outbox).
    /// </summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>
    /// With <see cref="UseDatabasePerDataSource"/> on, the connection string of each SQL Server
    /// <c>DataSources</c> entry's own throwaway database, keyed by source name (case-insensitive); empty in
    /// the default mode. Filled before <see cref="CreateFactory"/> is called.
    /// </summary>
    public IReadOnlyDictionary<string, string> DataSourceConnectionStrings { get; private set; } =
        ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// The booted host's root service provider — exposed so cross-service tests can resolve a
    /// consumer-side <c>IIntegrationEventHandler&lt;T&gt;</c> (or a repository) and drive / assert the
    /// integration-event flow directly against the real database.
    /// </summary>
    public IServiceProvider Services => _factory!.Services;

    /// <summary>
    /// Name of the environment variable holding the SQL Server base connection string for CI (e.g.
    /// <c>ADC_TEST_SQL_BASE</c>). When unset, LocalDB is used.
    /// </summary>
    protected abstract string SqlBaseEnvironmentVariable { get; }

    /// <summary>Prefix for the throwaway database name (e.g. <c>ADC_IdentityIntegrationTest</c>).</summary>
    protected abstract string DatabaseNamePrefix { get; }

    /// <summary>
    /// When <see langword="true"/>, each SQL Server <c>DataSources</c> entry the host declares gets its own
    /// throwaway database, named <c>{database}_{source}</c> on the same server, instead of sharing the
    /// fixture's database (see <see cref="DataSourceConnectionStrings"/>). Default <see langword="false"/>.
    /// </summary>
    protected virtual bool UseDatabasePerDataSource => false;

    /// <summary>
    /// How long <see cref="InitializeAsync"/> waits for another fixture that pushes process environment
    /// to end before it throws a <see cref="TimeoutException"/> (see the class remarks). Default 30 minutes.
    /// </summary>
    protected virtual TimeSpan EnvironmentGateTimeout => TimeSpan.FromMinutes(30);

    /// <inheritdoc />
    public HttpClient CreateClient() => _factory!.CreateClient();

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        await ProcessEnvironmentGate.EnterAsync(GetType(), EnvironmentGateTimeout, TestContext.Current.CancellationToken).ConfigureAwait(false);
        _holdsEnvironmentGate = true;

        try
        {
            await InitializeHoldingEnvironmentGateAsync().ConfigureAwait(false);
        }
        catch
        {
            // Put the environment back and let the next fixture in before the exception leaves; the factory
            // and any database the host may have created are still cleaned up by a later DisposeAsync.
            LeaveEnvironmentGate();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task ResetDatabaseAsync()
    {
        if (_respawner is not null)
        {
            await ResetAsync(ConnectionString, _respawner).ConfigureAwait(false);
        }

        foreach (var (connectionString, respawner) in _dataSourceRespawners)
        {
            await ResetAsync(connectionString, respawner).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        try
        {
            Client?.Dispose();
            if (_factory is not null)
            {
                await _factory.DisposeAsync().ConfigureAwait(false);
            }

            if (_databaseCreated)
            {
                await DropDatabasesAsync().ConfigureAwait(false);
                _databaseCreated = false;
            }
        }
        finally
        {
            // Without the gate (the initialisation threw, or this is a second dispose) the values this
            // fixture recorded were already put back, so this restores nothing and releases nothing.
            LeaveEnvironmentGate();
        }
    }

    /// <summary>Creates the <c>WebApplicationFactory</c> that boots the service host in-process.</summary>
    protected abstract WebApplicationFactory<TEntryPoint> CreateFactory();

    /// <summary>
    /// Pushes additional host settings as process environment variables before the host is built
    /// (test JWT key material, rate-limit lifts, faked cross-service edges, ...). The base has already
    /// set <c>ASPNETCORE_ENVIRONMENT=Testing</c>, the top-level SQL connection string and the host's
    /// named SQL Server <c>DataSources</c> entries, its tenants' own ones included, so a subclass no
    /// longer re-points its own entry;
    /// every variable pushed through <paramref name="setEnvironmentVariable"/> is restored on disposal.
    /// </summary>
    protected virtual void ConfigureTestEnvironment(Action<string, string?> setEnvironmentVariable)
    {
    }

    /// <summary>
    /// Points every SQL Server <c>DataSources</c> entry the host declares at
    /// <paramref name="connectionString"/> (see the class remarks). Internal so the discovery can be
    /// exercised against a scratch content root without booting a host.
    /// </summary>
    internal static void PushDataSourceOverrides(
        Action<string, string?> setEnvironmentVariable,
        string connectionString,
        string baseDirectory)
    {
        foreach (var name in ReadDeclaredSqlServerDataSourceNames(baseDirectory))
        {
            setEnvironmentVariable($"DataSources__{name}__SQLServerConnectionString", connectionString);
        }
    }

    /// <summary>
    /// Points every SQL Server <c>DataSources</c> entry the host declares at a database of its own,
    /// <c>{databaseName}_{source}</c> on <paramref name="serverBase"/>, and returns those connection
    /// strings keyed by source name (the <see cref="UseDatabasePerDataSource"/> mode). Internal so the
    /// discovery can be exercised against a scratch content root without booting a host.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> PushDataSourceDatabaseOverrides(
        Action<string, string?> setEnvironmentVariable,
        string serverBase,
        string databaseName,
        string baseDirectory)
    {
        var connectionStrings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ReadDeclaredSqlServerDataSourceNames(baseDirectory))
        {
            var connectionString = CrossServiceFixtureBase.ComposeConnectionString(
                serverBase,
                DataSourceDatabaseName(databaseName, name));
            setEnvironmentVariable($"DataSources__{name}__SQLServerConnectionString", connectionString);
            connectionStrings[name] = connectionString;
        }

        return connectionStrings.AsReadOnly();
    }

    private static IReadOnlyList<string> ReadDeclaredSqlServerDataSourceNames(string baseDirectory) =>
        HostDataSourceDiscovery.ReadSqlServerDataSourceNames(ResolveContentRoot(baseDirectory), TestEnvironmentName);

    private static string ResolveContentRoot(string baseDirectory) =>
        HostDataSourceDiscovery.ResolveContentRoot(typeof(TEntryPoint).Assembly.FullName ?? string.Empty, baseDirectory);

    private async Task InitializeHoldingEnvironmentGateAsync()
    {
        _serverBase = Environment.GetEnvironmentVariable(SqlBaseEnvironmentVariable)
            ?? @"Server=(localdb)\MSSQLLocalDB;Trusted_Connection=True;TrustServerCertificate=True;";
        _databaseName = $"{DatabaseNamePrefix}_{Guid.NewGuid():N}";
        ConnectionString = CrossServiceFixtureBase.ComposeConnectionString(_serverBase, _databaseName);

        // ASPNETCORE_ENVIRONMENT=Testing so appsettings.Development.json (localhost DataSources) is skipped.
        SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", TestEnvironmentName);
        SetEnvironmentVariable("ConnectionStrings__SQLServerConnectionString", ConnectionString);
        if (UseDatabasePerDataSource)
        {
            DataSourceConnectionStrings = PushDataSourceDatabaseOverrides(
                SetEnvironmentVariable,
                _serverBase,
                _databaseName,
                AppContext.BaseDirectory);
        }
        else
        {
            PushDataSourceOverrides(SetEnvironmentVariable, ConnectionString, AppContext.BaseDirectory);
        }

        PushTenantDataSourceOverrides(
            SetEnvironmentVariable,
            ConnectionString,
            DataSourceConnectionStrings,
            AppContext.BaseDirectory);

        ConfigureTestEnvironment(SetEnvironmentVariable);

        _factory = CreateFactory();

        // Set BEFORE the host builds: the flag means "may exist", not "exists". The drop in
        // DisposeAsync is IF DB_ID(...) guarded, so dropping a database that was never created is a
        // no-op, while a host that fails AFTER its migration created the database still gets it
        // dropped instead of leaking it on the shared server.
        _databaseCreated = true;

        // Creating the client forces the host to build and run Program.cs's
        // InitializeDatabaseAsync (Migrate creates the database + applies the module's migrations).
        Client = _factory.CreateClient();

        // The fixture's own database. In the default mode it must exist (a missing one is a failed
        // migration, and failing here says so). In database-per-source mode it exists only when the host
        // maps something to its Default source, so there it is skipped like any other absent database.
        if (!UseDatabasePerDataSource || await DatabaseExistsAsync(_databaseName).ConfigureAwait(false))
        {
            _respawner = await CreateRespawnerAsync(ConnectionString).ConfigureAwait(false);
        }

        // A per-source database the host never created (no entity of the host maps to that source) has
        // nothing to reset; the guarded drop skips it as well.
        foreach (var (source, connectionString) in DataSourceConnectionStrings)
        {
            if (await DatabaseExistsAsync(DataSourceDatabaseName(_databaseName, source)).ConfigureAwait(false))
            {
                _dataSourceRespawners.Add((connectionString, await CreateRespawnerAsync(connectionString).ConfigureAwait(false)));
            }
        }
    }

    private void SetEnvironmentVariable(string key, string? value)
    {
        // Record only the FIRST original value so re-pushing a key cannot clobber the restore point.
        if (!_originalEnvironment.ContainsKey(key))
        {
            _originalEnvironment[key] = Environment.GetEnvironmentVariable(key);
        }

        Environment.SetEnvironmentVariable(key, value);
    }

    private void RestoreEnvironment()
    {
        foreach (var (key, value) in _originalEnvironment)
        {
            Environment.SetEnvironmentVariable(key, value);
        }

        _originalEnvironment.Clear();
    }

    // Restores what this fixture recorded and lets the gate go if it holds it. Every value is recorded
    // while the gate is held, and a thrown initialisation runs this before the exception leaves, so a
    // later dispose finds nothing recorded and no gate held, and touches neither the environment nor the
    // gate (a second dispose likewise).
    private void LeaveEnvironmentGate()
    {
        RestoreEnvironment();
        if (_holdsEnvironmentGate)
        {
            _holdsEnvironmentGate = false;
            ProcessEnvironmentGate.Exit();
        }
    }

    // The fixture's own database plus, in database-per-source mode, each per-source one. Every name is
    // _databaseName (a Guid.NewGuid name) or that name plus a DataSources key from the host's own
    // settings file, so none is user input.
    private async Task DropDatabasesAsync()
    {
        // Release pooled connections so the database is free to drop.
        SqlConnection.ClearAllPools();

        string[] databaseNames =
        [
            _databaseName,
            .. DataSourceConnectionStrings.Keys.Select(source => DataSourceDatabaseName(_databaseName, source)),
        ];

        var connection = new SqlConnection(CrossServiceFixtureBase.ComposeConnectionString(_serverBase, "master"));
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await TestDatabaseCleanup.DropAllAsync(databaseNames, name => DropDatabaseAsync(connection, name), Task.Delay).ConfigureAwait(false);
        }
    }

    private static async Task DropDatabaseAsync(SqlConnection connection, string databaseName)
    {
        // A failure on the database before this one may have ended the connection.
        if (connection.State != ConnectionState.Open)
        {
            await connection.CloseAsync().ConfigureAwait(false);
            await connection.OpenAsync().ConfigureAwait(false);
        }

        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
#pragma warning disable CA2100 // databaseName starts with a server-generated GUID (Guid.NewGuid), never user input; DB names can't be parameterized.
            command.CommandText =
                $"IF DB_ID(N'{databaseName}') IS NOT NULL BEGIN " +
                $"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
                $"DROP DATABASE [{databaseName}]; END";
#pragma warning restore CA2100
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }
}
