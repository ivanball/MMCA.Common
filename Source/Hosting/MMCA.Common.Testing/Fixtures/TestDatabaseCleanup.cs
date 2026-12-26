using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace MMCA.Common.Testing.Fixtures;

/// <summary>
/// Drops the throwaway databases of a fixture. Several test programs drop databases on one server at the
/// same time, and SQL Server then sometimes picks a drop as the victim of a deadlock: such a drop is tried
/// again. A database that stays does not keep the others from being dropped; it is reported at the end.
/// </summary>
internal static class TestDatabaseCleanup
{
    private const int MaxAttempts = 5;
    private const int DeadlockVictim = 1205;

    /// <summary>Drops every database, then throws when some of them are still there.</summary>
    /// <param name="databaseNames">The databases, in the order they are dropped.</param>
    /// <param name="drop">Drops one database.</param>
    /// <param name="wait">Waits before a drop is tried again.</param>
    /// <returns>A task representing the cleanup.</returns>
    /// <exception cref="AggregateException">Names the databases that could not be dropped, with their failures.</exception>
    internal static async Task DropAllAsync(IEnumerable<string> databaseNames, Func<string, Task> drop, Func<TimeSpan, Task> wait)
    {
        List<string> left = [];
        List<Exception> failures = [];
        foreach (var databaseName in databaseNames)
        {
            try
            {
                await DropAsync(databaseName, drop, wait).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                left.Add(databaseName);
                failures.Add(ex);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException($"Test databases that could not be dropped: {string.Join(", ", left)}.", failures);
        }
    }

    private static async Task DropAsync(string databaseName, Func<string, Task> drop, Func<TimeSpan, Task> wait)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                await drop(databaseName).ConfigureAwait(false);
                return;
            }
            catch (SqlException ex) when (ex.Number == DeadlockVictim && attempt < MaxAttempts)
            {
                await wait(TimeSpan.FromMilliseconds(200 * attempt)).ConfigureAwait(false);
            }
        }
    }
}
