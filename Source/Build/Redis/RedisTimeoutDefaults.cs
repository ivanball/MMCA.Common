using StackExchange.Redis;

namespace MMCA.Common.Redis;

/// <summary>
/// The command timeouts of every Redis connection the framework opens: the Redis client, the SignalR
/// backplane and the PING health check's own connection. A linked source, so the packages that open a
/// connection apply the same values without referencing each other.
/// </summary>
/// <remarks>
/// The client library waits five seconds for a command, which is also the deadline of an internal
/// call, so a service whose cache is unreachable would answer its caller too late. Two seconds leaves
/// that caller room and is far above what a healthy server needs.
/// </remarks>
internal static class RedisTimeoutDefaults
{
    /// <summary>The synchronous and asynchronous command timeout, in milliseconds.</summary>
    internal const int CommandTimeoutMilliseconds = 2000;

    /// <summary>The value the client library uses when nothing sets one.</summary>
    private const int LibraryDefaultMilliseconds = 5000;

    /// <summary>
    /// Sets both command timeouts to <see cref="CommandTimeoutMilliseconds"/>, except one the
    /// connection string names or another configuration source already changed. A connection string
    /// naming only <c>syncTimeout</c> keeps it for both, because the library lets the asynchronous
    /// timeout follow it.
    /// </summary>
    /// <param name="options">The options parsed from <paramref name="connectionString"/>.</param>
    /// <param name="connectionString">The connection string the options were parsed from.</param>
    internal static void Apply(ConfigurationOptions options, string? connectionString)
    {
        // The parsed value alone cannot tell "asked for five seconds" from "asked for nothing".
        var namesSync = Names(connectionString, "syncTimeout");
        var setsSync = !namesSync && options.SyncTimeout == LibraryDefaultMilliseconds;
        var setsAsync = !namesSync
            && !Names(connectionString, "asyncTimeout")
            && options.AsyncTimeout == LibraryDefaultMilliseconds;

        if (setsSync)
        {
            options.SyncTimeout = CommandTimeoutMilliseconds;
        }

        if (setsAsync)
        {
            options.AsyncTimeout = CommandTimeoutMilliseconds;
        }
    }

    /// <summary>Whether a comma-separated connection string carries <c>option=</c>.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="option">The option name, matched ignoring case as the library does.</param>
    /// <returns><see langword="true"/> when the option is present.</returns>
    private static bool Names(string? connectionString, string option)
    {
        foreach (var part in (connectionString ?? string.Empty).Split(','))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0 && part.AsSpan(0, separator).Trim().Equals(option, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
