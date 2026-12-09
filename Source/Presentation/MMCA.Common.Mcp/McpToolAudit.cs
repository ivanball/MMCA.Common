using System.Diagnostics.Metrics;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Mcp;

/// <summary>
/// The audit trail for <c>tools/call</c>: one log line and one <c>mmca.mcp.tool.calls</c> count per
/// call, whether the tool ran, returned an error, threw, or was refused by the governance filter, so
/// an operator can answer who called which tool, when, and what came of it.
/// </summary>
/// <remarks>
/// <para>
/// The caller is the subject claim, or <c>anonymous</c>: never a name, an email or a client IP. Tool
/// arguments are never logged or tagged, since a model passes whatever the conversation held. A name
/// the endpoint does not serve is recorded as <see cref="UnregisteredTool"/>, so a caller cannot
/// write free text into the log or grow the counter's tag set.
/// </para>
/// <para>
/// Log category <see cref="LogCategory"/>: completed calls at Information, a tool error result, an
/// exception or a refusal at Warning. The counter is on the <see cref="MeterName"/> meter, tagged by
/// <c>tool</c> and <c>outcome</c>; the Aspire service defaults export it.
/// </para>
/// </remarks>
internal static partial class McpToolAudit
{
    /// <summary>OpenTelemetry meter name for the MCP instruments.</summary>
    internal const string MeterName = "MMCA.Common.Mcp";

    /// <summary>The log category the audit lines are written under.</summary>
    internal const string LogCategory = "MMCA.Common.Mcp.ToolCalls";

    /// <summary>The tool tag value for a name the endpoint does not serve.</summary>
    internal const string UnregisteredTool = "(unregistered)";

    /// <summary>The tool ran and returned a result.</summary>
    internal const string Completed = "completed";

    /// <summary>The tool ran and returned an error result.</summary>
    internal const string ToolError = "tool_error";

    /// <summary>The tool threw.</summary>
    internal const string Exception = "exception";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> ToolCalls = Meter.CreateCounter<long>(
        "mmca.mcp.tool.calls",
        unit: "{call}",
        description: "Count of MCP tools/call requests, tagged by tool and outcome (completed, tool_error, exception, or the refusal code).");

    /// <summary>The caller as the audit records it: the subject claim, or <c>anonymous</c>.</summary>
    /// <param name="user">The request's user.</param>
    /// <returns>The recorded caller.</returns>
    internal static string Caller(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true && user.FindUserIdValue() is { Length: > 0 } subject
            ? subject
            : "anonymous";

    /// <summary>Records a call that reached the tool.</summary>
    /// <param name="services">The request services the logger resolves from.</param>
    /// <param name="tool">The recorded tool name (a served name or <see cref="UnregisteredTool"/>).</param>
    /// <param name="caller">The recorded caller.</param>
    /// <param name="outcome"><see cref="Completed"/>, <see cref="ToolError"/> or <see cref="Exception"/>.</param>
    /// <param name="elapsed">How long the call took.</param>
    internal static void RecordCall(IServiceProvider services, string tool, string caller, string outcome, TimeSpan elapsed)
    {
        Count(tool, outcome);
        var logger = Logger(services);
        if (string.Equals(outcome, Completed, StringComparison.Ordinal))
        {
            LogCompleted(logger, tool, caller, elapsed.TotalMilliseconds);
        }
        else
        {
            LogFailed(logger, tool, caller, outcome, elapsed.TotalMilliseconds);
        }
    }

    /// <summary>Records a call the governance filter refused before it reached the tool.</summary>
    /// <param name="services">The request services the logger resolves from.</param>
    /// <param name="tool">The recorded tool name (a served name or <see cref="UnregisteredTool"/>).</param>
    /// <param name="caller">The recorded caller.</param>
    /// <param name="code">The refusal code, such as <c>Mcp.Forbidden</c>.</param>
    internal static void RecordRefusal(IServiceProvider services, string tool, string caller, string code)
    {
        Count(tool, code);
        LogRefused(Logger(services), tool, caller, code);
    }

    private static void Count(string tool, string outcome) =>
        ToolCalls.Add(
            1,
            new KeyValuePair<string, object?>("tool", tool),
            new KeyValuePair<string, object?>("outcome", outcome));

    private static ILogger Logger(IServiceProvider services) =>
        services.GetService<ILoggerFactory>()?.CreateLogger(LogCategory) ?? NullLogger.Instance;

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP tool {Tool} called by {Caller}: completed in {ElapsedMs:F0} ms")]
    private static partial void LogCompleted(ILogger logger, string tool, string caller, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP tool {Tool} called by {Caller}: {Outcome} after {ElapsedMs:F0} ms")]
    private static partial void LogFailed(ILogger logger, string tool, string caller, string outcome, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP tool {Tool} refused for {Caller}: {Code}")]
    private static partial void LogRefused(ILogger logger, string tool, string caller, string code);
}
