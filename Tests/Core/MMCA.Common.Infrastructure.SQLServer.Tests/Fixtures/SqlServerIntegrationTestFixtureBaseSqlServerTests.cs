using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using MMCA.Common.Testing.Fixtures;
using Testcontainers.MsSql;

namespace MMCA.Common.Infrastructure.SQLServer.Tests.Fixtures;

/// <summary>
/// Proves the database paths of <see cref="SqlServerIntegrationTestFixtureBase{TEntryPoint}"/> against a
/// REAL SQL Server, in both modes: the throwaway databases a host creates are the ones the fixture exposes,
/// resets and drops. The host is <see cref="FixtureProofHostFactory"/>, the smallest one that creates its
/// databases at start-up. Every test declares the same two SQL Server sources (see
/// <see cref="FixtureProofSqlServer"/>). The fixture is driven by hand so each phase can be asserted.
/// </summary>
public sealed class SqlServerIntegrationTestFixtureBaseSqlServerTests(FixtureProofSqlServer server)
    : IClassFixture<FixtureProofSqlServer>
{
    // Default mode: every declared source shares the fixture's one database, which is created by the
    // host, reset by the fixture and dropped on disposal; no per-source database ever appears.
    [Fact]
    public Task DefaultMode_TheOneDatabaseIsResetAndDropped() =>
        RunAsync(new FixtureProofFixture(perSource: false, sourcesToCreate: null), async fixture =>
        {
            var own = Catalog(fixture.ConnectionString);
            (await server.DatabaseExistsAsync(own)).Should().BeTrue("the host created the fixture's database");
            fixture.DataSourceConnectionStrings.Should().BeEmpty("the default mode exposes no per-source database");
            foreach (var source in FixtureProofSqlServer.DeclaredSources)
            {
                (await server.DatabaseExistsAsync($"{own}_{source}")).Should().BeFalse(
                    "in the default mode the declared sources share the fixture's database");
            }

            await server.InsertRowAsync(fixture.ConnectionString);
            (await server.CountRowsAsync(fixture.ConnectionString)).Should().Be(1);

            await fixture.ResetDatabaseAsync();

            (await server.CountRowsAsync(fixture.ConnectionString)).Should().Be(0, "the reset empties the database");
            return [own];
        });

    // A host's background work can write between two of the reset's deletes, and SQL Server then refuses the
    // second one (error 547). Here the first two resets are refused that way, and the third one empties the table.
    [Fact]
    public Task AResetRefusedByAForeignKey_IsTriedAgain_AndEmptiesTheDatabase() =>
        RunAsync(new FixtureProofFixture(perSource: false, sourcesToCreate: null), async fixture =>
        {
            await server.InsertRowAsync(fixture.ConnectionString);
            await server.RefuseTheFirstTwoDeletesAsync(fixture.ConnectionString);

            await fixture.ResetDatabaseAsync();

            (await server.CountRowsAsync(fixture.ConnectionString)).Should().Be(0);
            (await server.CountDeletesAsync(fixture.ConnectionString)).Should().Be(3, "two were refused and the third went through");
            return [Catalog(fixture.ConnectionString)];
        });

    // Per-source mode: the fixture's own database and one per declared source, under the documented
    // names, each reachable through DataSourceConnectionStrings, each reset and each dropped.
    [Fact]
    public Task DatabasePerDataSource_EverySourceHasItsOwnDatabase_ResetAndDropped() =>
        RunAsync(new FixtureProofFixture(perSource: true, sourcesToCreate: null), async fixture =>
        {
            var own = Catalog(fixture.ConnectionString);
            fixture.DataSourceConnectionStrings.Keys.Should().BeEquivalentTo(FixtureProofSqlServer.DeclaredSources);
            foreach (var source in FixtureProofSqlServer.DeclaredSources)
            {
                Catalog(fixture.DataSourceConnectionStrings[source]).Should().Be(
                    $"{own}_{source}",
                    "a per-source database is the fixture's database name, an underscore and the source name");
            }

            string[] connectionStrings = [fixture.ConnectionString, .. fixture.DataSourceConnectionStrings.Values];
            foreach (var connectionString in connectionStrings)
            {
                (await server.DatabaseExistsAsync(Catalog(connectionString))).Should().BeTrue(
                    "the host created {0}",
                    Catalog(connectionString));
                await server.InsertRowAsync(connectionString);
                (await server.CountRowsAsync(connectionString)).Should().Be(1);
            }

            await fixture.ResetDatabaseAsync();

            foreach (var connectionString in connectionStrings)
            {
                (await server.CountRowsAsync(connectionString)).Should().Be(
                    0,
                    "the reset covers every database, {0} included",
                    Catalog(connectionString));
            }

            return [.. connectionStrings.Select(Catalog)];
        });

    // Per-source mode where the host creates only one of the two declared sources: the absent database
    // is skipped by the reset and by the drop, and nothing fails.
    [Fact]
    public Task DatabasePerDataSource_ASourceTheHostNeverCreated_IsSkipped()
    {
        const string created = "Conference";
        const string absent = "Engagement";

        return RunAsync(new FixtureProofFixture(perSource: true, sourcesToCreate: [created]), async fixture =>
        {
            var own = Catalog(fixture.ConnectionString);
            fixture.DataSourceConnectionStrings.Keys.Should().BeEquivalentTo(
                FixtureProofSqlServer.DeclaredSources,
                "both sources are declared, so both are pointed at a database of their own");
            (await server.DatabaseExistsAsync(own)).Should().BeTrue();
            (await server.DatabaseExistsAsync($"{own}_{created}")).Should().BeTrue();
            (await server.DatabaseExistsAsync($"{own}_{absent}")).Should().BeFalse("the host never created it");

            string[] connectionStrings = [fixture.ConnectionString, fixture.DataSourceConnectionStrings[created]];
            foreach (var connectionString in connectionStrings)
            {
                await server.InsertRowAsync(connectionString);
            }

            var reset = fixture.ResetDatabaseAsync;
            await reset.Should().NotThrowAsync("an absent per-source database has nothing to reset");

            foreach (var connectionString in connectionStrings)
            {
                (await server.CountRowsAsync(connectionString)).Should().Be(0);
            }

            return [own, $"{own}_{created}", $"{own}_{absent}"];
        });
    }

    private static string Catalog(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString).InitialCatalog;

    // Points the fixture at the container, initialises it, runs the body (which returns every database
    // name the fixture must drop), disposes it and asserts those databases are gone.
    private async Task RunAsync(FixtureProofFixture fixture, Func<FixtureProofFixture, Task<string[]>> body)
    {
        Environment.SetEnvironmentVariable(FixtureProofFixture.SqlBaseVariable, server.ServerBase);
        var disposed = false;
        try
        {
            await fixture.InitializeAsync();
            new SqlConnectionStringBuilder(fixture.ConnectionString).DataSource.Should().Be(
                new SqlConnectionStringBuilder(server.ServerBase).DataSource,
                "the fixture takes its server from SqlBaseEnvironmentVariable");

            var databases = await body(fixture);

            disposed = true;
            var dispose = async () => await fixture.DisposeAsync();
            await dispose.Should().NotThrowAsync();

            foreach (var database in databases)
            {
                (await server.DatabaseExistsAsync(database)).Should().BeFalse("disposal drops {0}", database);
            }
        }
        finally
        {
            if (!disposed)
            {
                await fixture.DisposeAsync();
            }

            Environment.SetEnvironmentVariable(FixtureProofFixture.SqlBaseVariable, null);
        }
    }
}

/// <summary>
/// One SQL Server container for the proof class, and the host declaration every proof shares: an
/// <c>appsettings.Testing.json</c> in the test output folder (the content root the fixture resolves for an
/// entry point the Mvc.Testing manifest does not list) naming two SQL Server sources.
/// </summary>
public sealed class FixtureProofSqlServer : IAsyncLifetime
{
    /// <summary>The two SQL Server sources the proof host declares.</summary>
    public static readonly string[] DeclaredSources = ["Conference", "Engagement"];

    // Same pinned image as SQLServerPersistenceTests, so the tier moves as one when the pin is bumped.
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04").Build();

    private readonly string _settingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.Testing.json");
    private bool _settingsWritten;

    /// <summary>The container's server connection string, with no database.</summary>
    public string ServerBase { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        // CreateNew: never overwrite a settings file this class did not write.
        await using (var stream = new FileStream(_settingsPath, FileMode.CreateNew, FileAccess.Write))
        await using (var writer = new StreamWriter(stream))
        {
            await writer.WriteAsync("""
                { "DataSources": {
                """ + """
                "Conference": { "SQLServerConnectionString": "Server=localhost;Database=Proof_Conference" },
                """ + """
                "Engagement": { "SQLServerConnectionString": "Server=localhost;Database=Proof_Engagement" } } }
                """);
        }

        _settingsWritten = true;

        await _container.StartAsync(TestContext.Current.CancellationToken);
        var builder = new SqlConnectionStringBuilder(_container.GetConnectionString());
        builder.Remove("Initial Catalog");
        ServerBase = builder.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        if (_settingsWritten)
        {
            File.Delete(_settingsPath);
        }

        await _container.DisposeAsync();
    }

    public async Task<bool> DatabaseExistsAsync(string database)
    {
        await using var connection = await OpenAsync("master");
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_ID(@database)";
        command.Parameters.AddWithValue("@database", database);
        var id = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return id is not null and not DBNull;
    }

    public async Task InsertRowAsync(string connectionString)
    {
        await using var connection = await OpenAsync(Catalog(connectionString));
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO " + FixtureProofDatabaseCreator.TableName + " (Note) VALUES (N'proof')";
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async Task<int> CountRowsAsync(string connectionString)
    {
        await using var connection = await OpenAsync(Catalog(connectionString));
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM " + FixtureProofDatabaseCreator.TableName;
        return (int)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>
    /// Makes the next two deletes of the table fail with a foreign key conflict. The count is a sequence,
    /// because a sequence keeps its value when the refused delete rolls back.
    /// </summary>
    public async Task RefuseTheFirstTwoDeletesAsync(string connectionString)
    {
        await using var connection = await OpenAsync(Catalog(connectionString));
        await using var tables = connection.CreateCommand();
        tables.CommandText =
            "CREATE SEQUENCE dbo.ProofDeletes AS int START WITH 1; " +
            "CREATE TABLE dbo.ProofChildRows (ParentId int NOT NULL REFERENCES " + FixtureProofDatabaseCreator.TableName + " (Id))";
        await tables.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        await using var trigger = connection.CreateCommand();
        trigger.CommandText =
            "CREATE TRIGGER dbo.ProofRefuseDelete ON " + FixtureProofDatabaseCreator.TableName + " AFTER DELETE AS BEGIN " +
            "DECLARE @delete int = NEXT VALUE FOR dbo.ProofDeletes; " +
            "IF @delete <= 2 INSERT INTO dbo.ProofChildRows (ParentId) VALUES (-1); END";
        await trigger.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>How many deletes of the table ran since <see cref="RefuseTheFirstTwoDeletesAsync"/>.</summary>
    public async Task<int> CountDeletesAsync(string connectionString)
    {
        await using var connection = await OpenAsync(Catalog(connectionString));
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(current_value AS int) FROM sys.sequences WHERE name = N'ProofDeletes'";
        return (int)await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    private static string Catalog(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString).InitialCatalog;

    // Opens on the container's server, not on the fixture's string, so a check never depends on the
    // code under test composing its strings correctly.
    private async Task<SqlConnection> OpenAsync(string database)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(ServerBase) { InitialCatalog = database }.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }
}
