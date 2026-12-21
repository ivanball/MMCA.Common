using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.Testing.Fixtures;

namespace MMCA.Common.Infrastructure.SQLServer.Tests.Fixtures;

/// <summary>The proof host's entry-point marker: the host is built by <see cref="FixtureProofHostFactory"/>.</summary>
public sealed class FixtureProofHostEntryPoint;

/// <summary>
/// The fixture under proof, as a consumer would derive it: its server comes from
/// <see cref="SqlBaseVariable"/>, which the test sets to the container's server connection string.
/// </summary>
/// <param name="perSource">The value of <c>UseDatabasePerDataSource</c>.</param>
/// <param name="sourcesToCreate">The declared sources the host creates a database for; null for all.</param>
public sealed class FixtureProofFixture(bool perSource, IReadOnlyCollection<string>? sourcesToCreate)
    : SqlServerIntegrationTestFixtureBase<FixtureProofHostEntryPoint>
{
    /// <summary>The variable the test sets to the server connection string (no database).</summary>
    public const string SqlBaseVariable = "MMCA_FIXTURE_PROOF_SQL_BASE";

    protected override string SqlBaseEnvironmentVariable => SqlBaseVariable;

    protected override string DatabaseNamePrefix => "MmcaFixtureProof";

    protected override bool UseDatabasePerDataSource => perSource;

    protected override WebApplicationFactory<FixtureProofHostEntryPoint> CreateFactory() =>
        new FixtureProofHostFactory(sourcesToCreate);
}

/// <summary>
/// The smallest host the fixture can drive: a generic host with an empty web application whose one
/// start-up step creates, for the top-level connection string and each
/// <c>DataSources:{name}:SQLServerConnectionString</c> it reads from configuration, the database and one
/// small table, the way a real host's migration would. No EF, no endpoints.
/// </summary>
internal sealed class FixtureProofHostFactory(IReadOnlyCollection<string>? sourcesToCreate)
    : WebApplicationFactory<FixtureProofHostEntryPoint>
{
    protected override IHostBuilder CreateHostBuilder() =>
        new HostBuilder()
            .ConfigureAppConfiguration(static configuration => configuration.AddEnvironmentVariables())
            .ConfigureServices(services => services.AddHostedService(provider =>
                new FixtureProofDatabaseCreator(provider.GetRequiredService<IConfiguration>(), sourcesToCreate)))
            .ConfigureWebHost(static web => web.Configure(static _ => { }));

    // The test assembly is not in the Mvc.Testing manifest, so the factory would otherwise look for a
    // content root next to a solution file; the fixture reads the host's settings from the test output
    // folder, and so does the host.
    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseContentRoot(AppContext.BaseDirectory);
}

/// <summary>Creates the host's databases at start-up, each with one table of rows to reset.</summary>
internal sealed class FixtureProofDatabaseCreator(IConfiguration configuration, IReadOnlyCollection<string>? sourcesToCreate)
    : IHostedService
{
    /// <summary>The one table every proof database holds.</summary>
    public const string TableName = "dbo.ProofRows";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var targets = new List<string>();
        var topLevel = configuration.GetConnectionString("SQLServerConnectionString");
        if (!string.IsNullOrWhiteSpace(topLevel))
        {
            targets.Add(topLevel);
        }

        foreach (var source in configuration.GetSection("DataSources").GetChildren())
        {
            var connectionString = source["SQLServerConnectionString"];
            if (!string.IsNullOrWhiteSpace(connectionString)
                && (sourcesToCreate is null || sourcesToCreate.Contains(source.Key, StringComparer.OrdinalIgnoreCase)))
            {
                targets.Add(connectionString);
            }
        }

        foreach (var connectionString in targets.Distinct(StringComparer.Ordinal))
        {
            await CreateDatabaseWithTableAsync(connectionString, cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task CreateDatabaseWithTableAsync(string connectionString, CancellationToken cancellationToken)
    {
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;

        await using (var connection = new SqlConnection(master))
        {
            await connection.OpenAsync(cancellationToken);
            await using var create = connection.CreateCommand();
            // EXEC(...) takes string literals and variables only, never a function call, so the
            // quoted statement is built into a variable first.
            create.CommandText =
                "DECLARE @statement nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@database); " +
                "IF DB_ID(@database) IS NULL EXEC(@statement)";
            create.Parameters.AddWithValue("@database", database);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var table = connection.CreateCommand();
            table.CommandText =
                "IF OBJECT_ID(N'" + TableName + "', N'U') IS NULL " +
                "CREATE TABLE " + TableName + " (Id int IDENTITY(1,1) NOT NULL PRIMARY KEY, Note nvarchar(50) NOT NULL)";
            await table.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
