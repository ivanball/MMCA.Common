using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Authorization;
using MMCA.Common.API.RateLimiting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MMCA.Common.Mcp;

/// <summary>
/// The per-tool governance, applied through the SDK's request filters: <c>tools/list</c> drops every
/// tool the caller could not call, and <c>tools/call</c> refuses a disabled tool, a tool whose
/// permission the caller lacks, and a call over the tool's per-minute limit, each as an error result
/// the model can read rather than an exception. Every call that is refused or reaches the tool, a
/// throwing tool included, is recorded by <see cref="McpToolAudit"/>; an exception raised while the
/// rules themselves are being checked is not.
/// </summary>
internal static class McpToolGovernance
{
    /// <summary>The <c>tools/list</c> filter.</summary>
    /// <param name="next">The SDK's list handler.</param>
    /// <returns>The filtered handler.</returns>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListTools(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken).ConfigureAwait(false);
            var services = context.Services ?? context.Server.Services
                ?? throw new InvalidOperationException("The MCP request carries no service provider.");
            var settings = services.GetRequiredService<IOptionsMonitor<McpSettings>>().CurrentValue;

            List<Tool> visible = [];
            foreach (var tool in result.Tools)
            {
                if (IsEnabled(settings, tool.Name)
                    && await IsPermittedAsync(services, context.User, FindPermission(context.Server, null, tool.Name)).ConfigureAwait(false))
                {
                    visible.Add(tool);
                }
            }

            result.Tools = visible;

            // The list now depends on who asked, so no client or intermediary may share it.
            result.CacheScope = CacheScope.Private;
            return result;
        };

    /// <summary>The <c>tools/call</c> filter.</summary>
    /// <param name="next">The SDK's call handler.</param>
    /// <returns>The filtered handler.</returns>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CallTool(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var name = context.Params?.Name ?? string.Empty;
            var services = context.Services ?? context.Server.Services
                ?? throw new InvalidOperationException("The MCP request carries no service provider.");
            var settings = services.GetRequiredService<IOptionsMonitor<McpSettings>>().CurrentValue;
            var auditedTool = IsServed(context.Server, context.MatchedPrimitive, name) ? name : McpToolAudit.UnregisteredTool;
            var caller = McpToolAudit.Caller(context.User);

            if (await RefusalAsync(context, services, settings, name, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                McpToolAudit.RecordRefusal(services, auditedTool, caller, refusal.Code);
                return Refused(refusal.Code, refusal.Message);
            }

            var started = Stopwatch.GetTimestamp();
            try
            {
                var result = await next(context, cancellationToken).ConfigureAwait(false);
                var outcome = result.IsError == true ? McpToolAudit.ToolError : McpToolAudit.Completed;
                McpToolAudit.RecordCall(services, auditedTool, caller, outcome, Stopwatch.GetElapsedTime(started));
                return result;
            }
            catch
            {
                McpToolAudit.RecordCall(services, auditedTool, caller, McpToolAudit.Exception, Stopwatch.GetElapsedTime(started));
                throw;
            }
        };

    // The first governance rule the call breaks, as a refusal code and message, or null when it may run.
    private static async Task<(string Code, string Message)?> RefusalAsync(
        RequestContext<CallToolRequestParams> context,
        IServiceProvider services,
        McpSettings settings,
        string name,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled(settings, name))
        {
            return ("Mcp.ToolUnavailable", $"The tool '{name}' is not available.");
        }

        var permission = FindPermission(context.Server, context.MatchedPrimitive, name);
        if (!await IsPermittedAsync(services, context.User, permission).ConfigureAwait(false))
        {
            return ("Mcp.Forbidden", $"The tool '{name}' needs a bearer token for a user who holds its permission.");
        }

        if (settings.Tools.TryGetValue(name, out var tool)
            && tool.PermitsPerMinute is int permitsPerMinute
            && !await services.GetRequiredService<McpToolRateLimiter>()
                .TryAcquireAsync(name, CallerKey(services, context.User), permitsPerMinute, cancellationToken)
                .ConfigureAwait(false))
        {
            return (
                "Mcp.RateLimited",
                $"The tool '{name}' allows {permitsPerMinute.ToString(CultureInfo.InvariantCulture)} calls per minute. Wait before calling it again.");
        }

        return null;
    }

    /// <summary>
    /// Throws when a registered tool declares neither <see cref="McpToolPermissionAttribute"/> nor
    /// <see cref="McpToolPublicAttribute"/>, so every tool the endpoint serves made its access choice
    /// on purpose. Runs before the endpoint is mapped, beside the hidden-text inspection.
    /// </summary>
    /// <param name="options">The configured server options, tool collection included.</param>
    /// <exception cref="InvalidOperationException">At least one tool declares no access attribute; the message names each.</exception>
    public static void ThrowIfAccessUndeclared(McpServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var undeclared = (options.ToolCollection ?? [])
            .Where(static tool => !tool.Metadata.OfType<McpToolPermissionAttribute>().Any()
                && !tool.Metadata.OfType<McpToolPublicAttribute>().Any())
            .Select(static tool => $"'{tool.ProtocolTool.Name}'")
            .Order(StringComparer.Ordinal)
            .ToList();

        if (undeclared.Count > 0)
        {
            throw new InvalidOperationException(
                "MCP endpoint refused to start: every tool must declare its access with [McpToolPermission(...)] "
                + "or [McpToolPublic]. Declare it on: " + string.Join(", ", undeclared) + ".");
        }
    }

    private static bool IsEnabled(McpSettings settings, string toolName) =>
        !settings.Tools.TryGetValue(toolName, out var tool) || tool.Enabled;

    // Whether the endpoint serves a tool of this name, so the audit never records a caller's free text.
    private static bool IsServed(McpServer server, IMcpServerPrimitive? matched, string toolName) =>
        matched is McpServerTool
        || (server.ServerOptions.ToolCollection?.TryGetPrimitive(toolName, out _) ?? false);

    private static string? FindPermission(McpServer server, IMcpServerPrimitive? matched, string toolName)
    {
        var tool = matched as McpServerTool;
        if (tool is null)
        {
            server.ServerOptions.ToolCollection?.TryGetPrimitive(toolName, out tool);
        }

        return tool?.Metadata.OfType<McpToolPermissionAttribute>().FirstOrDefault()?.Permission;
    }

    // The same "perm:" policy [HasPermission] resolves, so a role grant or a direct permission claim
    // admits the caller exactly as it would on the module's HTTP endpoint.
    private static async Task<bool> IsPermittedAsync(IServiceProvider services, ClaimsPrincipal? user, string? permission)
    {
        if (permission is null)
        {
            return true;
        }

        if (user?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var authorization = services.GetRequiredService<IAuthorizationService>();
        var result = await authorization.AuthorizeAsync(user, PermissionPolicy.NameFor(permission)).ConfigureAwait(false);
        return result.Succeeded;
    }

    // The endpoint-wide mcp policys key, so a caller is one partition at the endpoint and at the tool.
    private static string CallerKey(IServiceProvider services, ClaimsPrincipal? user) =>
        McpCallerKey.For(user, services.GetService<IHttpContextAccessor>()?.HttpContext?.Connection.RemoteIpAddress);

    // The starter-kit shape: a refusal is a tool error result carrying a code, so the model reads
    // it and stops instead of retrying blindly.
    private static CallToolResult Refused(string code, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"{code}: {message}" }],
    };
}
