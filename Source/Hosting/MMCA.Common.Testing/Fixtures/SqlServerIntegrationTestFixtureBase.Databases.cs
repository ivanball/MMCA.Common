using System.Data;
using Microsoft.Data.SqlClient;
using Respawn;

namespace MMCA.Common.Testing.Fixtures;

// The per-database helpers of the fixture: the tenants' own connections, the per-source database name, the Respawn checkpoint and
// reset of one database, and the existence check behind the per-source skip.
public abstract partial class SqlServerIntegrationTestFixtureBase<TEntryPoint>
{
    /// <summary>
    /// Points every SQL Server connection a tenant of the host declares for itself at the throwaway
    /// database its source uses: the source's own one in <paramref name="dataSourceConnectionStrings"/>
    /// (the <see cref="UseDatabasePerDataSource"/> mode), otherwise <paramref name="connectionString"/>.
    /// Internal so the discovery can be exercised against a scratch content root without booting a host.
    /// </summary>
    internal static void PushTenantDataSourceOverrides(
        Action<string, string?> setEnvironmentVariable,
        string connectionString,
        IReadOnlyDictionary<string, string> dataSourceConnectionStrings,
        string baseDirectory)
    {
        var entries = HostDataSourceDiscovery.ReadSqlServerTenantDataSources(ResolveContentRoot(baseDirectory), TestEnvironmentName);
        foreach (var (tenant, source) in entries)
        {
            setEnvironmentVariable(
                $"Tenancy__Tenants__{tenant}__DataSources__{source}__SQLServerConnectionString",
                dataSourceConnectionStrings.GetValueOrDefault(source, connectionString));
        }
    }

    private static string DataSourceDatabaseName(string databaseName, string source) => $"{databaseName}_{source}";

    private static async Task<Respawner> CreateRespawnerAsync(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            return await Respawner.CreateAsync(connection, new RespawnerOptions
            {
                DbAdapter = DbAdapter.SqlServer,
                TablesToIgnore = ["__EFMigrationsHistory"],
            }).ConfigureAwait(false);
        }
    }

    private static Task ResetAsync(string connectionString, Respawner respawner) =>
        TestDatabaseCleanup.ResetAsync(() => ResetOnceAsync(connectionString, respawner), Task.Delay);

    private static async Task ResetOnceAsync(string connectionString, Respawner respawner)
    {
        var connection = new SqlConnection(connectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await respawner.ResetAsync(connection).ConfigureAwait(false);
        }
    }

    private async Task<bool> DatabaseExistsAsync(string databaseName)
    {
        var connection = new SqlConnection(CrossServiceFixtureBase.ComposeConnectionString(_serverBase, "master"));
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT DB_ID(@databaseName)";
                command.Parameters.Add(new SqlParameter("@databaseName", SqlDbType.NVarChar, 128) { Value = databaseName });
                var id = await command.ExecuteScalarAsync().ConfigureAwait(false);
                return id is not null and not DBNull;
            }
        }
    }
}
