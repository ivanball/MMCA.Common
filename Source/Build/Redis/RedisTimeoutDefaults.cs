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
    /// Sets the synchronous timeout to <see cref="CommandTimeoutMilliseconds"/>, unless the connection
    /// string names it or another configuration source already changed it. The library lets the
    /// asynchronous timeout follow the synchronous one until something sets it, so one value covers
    /// both and an <c>asyncTimeout</c> of the host's own stays.
    /// </summary>
    /// <param name="options">The options parsed from <paramref name="connectionString"/>.</param>
    /// <param name="connectionString">The connection string the options were parsed from.</param>
    internal static void Apply(ConfigurationOptions options, string? connectionString)
    {
        if (options.SyncTimeout == LibraryDefaultMilliseconds && !NamesSyncTimeout(connectionString))
        {
            options.SyncTimeout = CommandTimeoutMilliseconds;
        }
    }

    // The parsed value alone cannot tell "asked for five seconds" from "asked for nothing".
    private static bool NamesSyncTimeout(string? connectionString) =>
        (connectionString ?? string.Empty)
            .Split(',')
            .Any(part => part.TrimStart().StartsWith("syncTimeout", StringComparison.OrdinalIgnoreCase));
}
