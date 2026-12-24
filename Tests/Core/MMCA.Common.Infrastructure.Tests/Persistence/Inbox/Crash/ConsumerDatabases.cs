using Microsoft.Data.Sqlite;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Inbox.Crash;

/// <summary>The SQLite files of one consumer service: which file each logical source lives in.</summary>
/// <param name="Orders">The file the handler writes to.</param>
/// <param name="Customers">The file the domain event handler writes to.</param>
/// <param name="Inbox">The file the inbox is configured on.</param>
internal sealed record ConsumerDatabases(string Orders, string Customers, string Inbox)
{
    /// <summary>Three files, so the inbox shares its file with nothing a handler writes.</summary>
    public static ConsumerDatabases Separate() => new(NewPath(), NewPath(), NewPath());

    /// <summary>
    /// The inbox in the database the handler writes to: a single database, unless the domain event
    /// handler writes a customer, which has its own.
    /// </summary>
    public static ConsumerDatabases InboxWithOrders()
    {
        var orders = NewPath();
        return new(orders, NewPath(), orders);
    }

    // Pooling off: closing the last connection releases the file, so the test can delete it.
    public static string ConnectionString(string path) => $"Data Source={path};Pooling=False";

    /// <summary>
    /// Copies the committed state of every file through the SQLite online backup, which is what a
    /// restart would find: nothing of a transaction that is still open.
    /// </summary>
    public ConsumerDatabases Copy()
    {
        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in new[] { Orders, Customers, Inbox }.Distinct(StringComparer.Ordinal))
        {
            var copy = NewPath();
            using var source = new SqliteConnection(ConnectionString(path));
            using var destination = new SqliteConnection(ConnectionString(copy));
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
            copies.Add(path, copy);
        }

        return new(copies[Orders], copies[Customers], copies[Inbox]);
    }

    public void Delete()
    {
        foreach (var path in new[] { Orders, Customers, Inbox }.Distinct(StringComparer.Ordinal))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Best-effort temp file cleanup.
            }
        }
    }

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"mmca-inbox-crash-{Guid.NewGuid():N}.db");
}
