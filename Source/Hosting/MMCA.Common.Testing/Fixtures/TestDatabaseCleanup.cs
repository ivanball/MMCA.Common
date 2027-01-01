using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace MMCA.Common.Testing.Fixtures;

/// <summary>
/// Empties and drops the throwaway databases of a fixture, and tries again when something else using the
/// server got in the way. Several test programs drop databases on one server at the same time, and SQL Server
/// then sometimes picks a drop as the victim of a deadlock. A reset runs while the host is up, so a background
/// write can also add a row to a table the reset has already emptied, and the delete of the row it refers to
/// is then refused. A database that stays does not keep the others from being dropped; it is reported at the end.
/// </summary>
internal static class TestDatabaseCleanup
{
    private const int MaxAttempts = 5;
    private const int DeadlockVictim = 1205;
    private const int ConstraintConflict = 547;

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
                await RetryAsync(() => drop(databaseName), wait, DeadlockVictim).ConfigureAwait(false);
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

    /// <summary>
    /// Empties one database. A reset that meets a background write starts again from the first table; one
    /// that fails every time, or for any other reason, throws the failure of its last attempt.
    /// </summary>
    /// <param name="reset">Empties every table, as one unit.</param>
    /// <param name="wait">Waits before the reset is tried again.</param>
    /// <returns>A task representing the reset.</returns>
    internal static Task ResetAsync(Func<Task> reset, Func<TimeSpan, Task> wait) =>
        RetryAsync(reset, wait, DeadlockVictim, ConstraintConflict);

    private static async Task RetryAsync(Func<Task> action, Func<TimeSpan, Task> wait, params int[] passingErrors)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (SqlException ex) when (attempt < MaxAttempts && passingErrors.Contains(ex.Number))
            {
                await wait(TimeSpan.FromMilliseconds(200 * attempt)).ConfigureAwait(false);
            }
        }
    }
}
