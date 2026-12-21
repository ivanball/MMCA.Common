using System.Data;
using Microsoft.Data.SqlClient;
using Respawn;

namespace MMCA.Common.Testing.Fixtures;

// The per-database helpers of the fixture: the per-source database name, the Respawn checkpoint and
// reset of one database, and the existence check behind the per-source skip.
public abstract partial class SqlServerIntegrationTestFixtureBase<TEntryPoint>
{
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

    private static async Task ResetAsync(string connectionString, Respawner respawner)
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
