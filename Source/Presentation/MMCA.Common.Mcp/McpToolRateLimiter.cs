using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.API.Startup;

namespace MMCA.Common.Mcp;

/// <summary>
/// The per-tool limit (<c>Mcp:Tools:&lt;name&gt;:PermitsPerMinute</c>): a one-minute window per tool
/// and caller. It sits under the endpoint-wide <c>mcp</c> rate-limit policy, which bounds a caller's
/// total requests; this one bounds an expensive tool on its own.
/// </summary>
/// <remarks>
/// Each partition is built by the same factory as the <c>mcp</c> policy, from the settings
/// <c>AddCommonRateLimiting</c> registered, so the two count in the same place: with
/// <c>RateLimiting:Distributed</c> and a registered Redis client every replica counts against one
/// shared allowance (the limit is the configured value, not that value times the replica count),
/// otherwise each instance counts in memory with the configured algorithm. A Redis fault counts in
/// this process for the outage rather than failing open, as the <c>mcp</c> policy does: the limit
/// exists because the tool is expensive, so it must not lapse while Redis is down. A host that never called <c>AddCommonRateLimiting</c>
/// counts in memory with the default settings.
/// </remarks>
internal sealed class McpToolRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<ToolCall> _limiter;

    /// <summary>Initializes a new instance of the <see cref="McpToolRateLimiter"/> class.</summary>
    /// <param name="services">The root service provider the settings, Redis client, logger and key namespace resolve from.</param>
    public McpToolRateLimiter(IServiceProvider services)
    {
        var settings = services.GetService<WebApplicationBuilderExtensions.RegisteredRateLimitingSettings>()?.Settings
            ?? new RateLimitingSettings();

        // The partitioned limiter drops partitions that sit idle, so a stream of distinct callers does
        // not grow the set without bound. The permit count is part of the key, so a configuration
        // reload that changes it starts a fresh window rather than keeping the old count.
        _limiter = PartitionedRateLimiter.Create<ToolCall, string>(
            call => WebApplicationBuilderExtensions.CreateLimitedPartition(
                services,
                string.Create(CultureInfo.InvariantCulture, $"{call.Tool}\n{call.PermitsPerMinute}\n{call.Caller}"),
                redisScope: "mcp-tool",
                permitLimit: call.PermitsPerMinute,
                queueLimit: 0,
                settings,
                countLocallyOnRedisFault: true));
    }

    /// <summary>Takes one permit for <paramref name="caller"/> on <paramref name="tool"/>.</summary>
    /// <param name="tool">The tool name.</param>
    /// <param name="caller">The caller key, from <c>McpCallerKey</c> (the endpoint policys key).</param>
    /// <param name="permitsPerMinute">The tool's configured limit.</param>
    /// <param name="cancellationToken">Cancels the wait on the shared counter.</param>
    /// <returns><see langword="true"/> when the call may proceed.</returns>
    /// <remarks>
    /// Asynchronous because the shared counter decides only on the asynchronous path: its
    /// synchronous acquisition always answers "not acquired" so a request thread never blocks on Redis.
    /// </remarks>
    public async ValueTask<bool> TryAcquireAsync(string tool, string caller, int permitsPerMinute, CancellationToken cancellationToken)
    {
        using var lease = await _limiter
            .AcquireAsync(new ToolCall(tool, caller, permitsPerMinute), permitCount: 1, cancellationToken)
            .ConfigureAwait(false);
        return lease.IsAcquired;
    }

    /// <inheritdoc />
    public void Dispose() => _limiter.Dispose();

    private readonly record struct ToolCall(string Tool, string Caller, int PermitsPerMinute);
}
