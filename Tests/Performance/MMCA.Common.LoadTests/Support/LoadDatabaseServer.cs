using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace MMCA.Common.LoadTests.Support;

/// <summary>
/// The one database server a SQL Server or PostgreSQL run measures against: a Testcontainers
/// container on the same images as the <c>sqlserver-integration</c> and <c>postgresql-integration</c>
/// tiers, started on first use and shared by every scenario of the process. Each <see cref="LoadStack"/>
/// gets its own database on it, created by the framework's <c>EnsureCreatedAsync</c>, so the outbox
/// scenario and the paging fixture never read each other's rows. A SQLite run never starts one.
/// </summary>
internal static class LoadDatabaseServer
{
    // The image pins of the two Testcontainers tiers (ci.yml sqlserver-integration and
    // postgresql-integration): move them together when those pins move.
    private const string SqlServerImage = "mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04";
    private const string PostgreSqlImage = "postgres:17-alpine";

    private static readonly SemaphoreSlim StartGate = new(1, 1);
    private static DockerContainer? _container;
    private static string? _serverConnectionString;

    /// <summary>
    /// Returns a connection string for a NEW database named after <paramref name="databaseName"/> on
    /// the shared server, starting the container on the first call.
    /// </summary>
    /// <param name="databaseName">A database name unique to the calling stack.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The connection string; the database itself is created by the framework.</returns>
    public static async Task<string> GetDatabaseConnectionStringAsync(string databaseName, CancellationToken cancellationToken)
    {
        var server = await GetServerConnectionStringAsync(cancellationToken);
        return LoadEngine.Current == DataSource.SQLServer
            ? new SqlConnectionStringBuilder(server) { InitialCatalog = databaseName }.ConnectionString
            : new NpgsqlConnectionStringBuilder(server) { Database = databaseName }.ConnectionString;
    }

    /// <summary>Stops and removes the container, if one was started.</summary>
    /// <returns>A task that completes when the container is gone.</returns>
    public static async ValueTask StopAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
            _container = null;
            _serverConnectionString = null;
        }
    }

    private static async Task<string> GetServerConnectionStringAsync(CancellationToken cancellationToken)
    {
        await StartGate.WaitAsync(cancellationToken);
        try
        {
            if (_serverConnectionString is not null)
            {
                return _serverConnectionString;
            }

            if (LoadEngine.Current == DataSource.SQLServer)
            {
                var sqlServer = new MsSqlBuilder(SqlServerImage).Build();
                _container = sqlServer;
                await sqlServer.StartAsync(cancellationToken);
                _serverConnectionString = sqlServer.GetConnectionString();
            }
            else if (LoadEngine.Current == DataSource.PostgreSQL)
            {
                var postgres = new PostgreSqlBuilder(PostgreSqlImage).Build();
                _container = postgres;
                await postgres.StartAsync(cancellationToken);
                _serverConnectionString = postgres.GetConnectionString();
            }
            else
            {
                throw new InvalidOperationException($"{LoadEngine.Current} runs without a database server.");
            }

            return _serverConnectionString;
        }
        finally
        {
            StartGate.Release();
        }
    }
}

/// <summary>
/// Assembly fixture whose only job is to remove the shared database container once every scenario
/// has run (a SQLite run never started one, so disposing is a no-op).
/// </summary>
public sealed class LoadDatabaseServerLifetime : IAsyncDisposable
{
    public ValueTask DisposeAsync() => LoadDatabaseServer.StopAsync();
}
