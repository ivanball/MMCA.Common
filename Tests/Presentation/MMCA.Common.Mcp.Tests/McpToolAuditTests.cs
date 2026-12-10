using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MMCA.Common.Mcp.Tests;

/// <summary>
/// STRIDE-R-003: every <c>tools/call</c>, completed or refused, leaves an audit line naming the tool,
/// the caller's subject and the outcome, and never the arguments, plus one
/// <c>mmca.mcp.tool.calls</c> count.
/// </summary>
public sealed class McpToolAuditTests
{
    private const string SecretArgument = "the-quarterly-numbers-are-confidential";

    private static readonly Dictionary<string, object?> EchoArguments = new(StringComparer.Ordinal) { ["text"] = SecretArgument };

    [Fact]
    public async Task ACompletedCall_IsLoggedAtInformation_WithToolAndCaller_AndNoArguments()
    {
        var logs = new CapturingLoggerProvider();
        await using var app = await McpTestHost.StartAsync(McpTestHost.Enabled(), configureServices: services => services.AddSingleton<ILoggerProvider>(logs));
        await using var client = await McpTestHost.ConnectAsync(app, SampleTools.ReportPermission);

        await client.CallToolAsync("public_echo", EchoArguments, cancellationToken: TestContext.Current.CancellationToken);

        var audit = logs.Audit().Should().ContainSingle().Subject;
        audit.Level.Should().Be(LogLevel.Information);
        audit.Message.Should().Contain("public_echo").And.Contain("user-1").And.Contain("completed");
        logs.Audit().Should().NotContain(entry => entry.Message.Contains(SecretArgument, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusedCall_IsLoggedAtWarning_WithTheRefusalCode()
    {
        var logs = new CapturingLoggerProvider();
        await using var app = await McpTestHost.StartAsync(McpTestHost.Enabled(), configureServices: services => services.AddSingleton<ILoggerProvider>(logs));
        await using var client = await McpTestHost.ConnectAsync(app);

        await client.CallToolAsync("report_totals", cancellationToken: TestContext.Current.CancellationToken);

        var audit = logs.Audit().Should().ContainSingle().Subject;
        audit.Level.Should().Be(LogLevel.Warning);
        audit.Message.Should().Contain("report_totals").And.Contain("anonymous").And.Contain("Mcp.Forbidden");
    }

    [Fact]
    public async Task ACallToAToolTheEndpointDoesNotServe_RecordsNoCallerSuppliedName()
    {
        // The transport carries the name in a header, so it cannot hold a line break; any name the
        // endpoint does not serve is caller free text all the same.
        const string injected = "admin_wipe_everything";
        var logs = new CapturingLoggerProvider();
        await using var app = await McpTestHost.StartAsync(McpTestHost.Enabled(), configureServices: services => services.AddSingleton<ILoggerProvider>(logs));
        await using var client = await McpTestHost.ConnectAsync(app);

        try
        {
            await client.CallToolAsync(injected, cancellationToken: TestContext.Current.CancellationToken);
        }
        catch (ModelContextProtocol.McpException)
        {
            // The SDK answers an unknown tool as a protocol error; the audit line is what matters here.
        }

        logs.Audit().Should().NotBeEmpty()
            .And.OnlyContain(entry => entry.Message.Contains(McpToolAudit.UnregisteredTool, StringComparison.Ordinal)
                && !entry.Message.Contains(injected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EveryCall_IsCountedByToolAndOutcome()
    {
        var measurements = new ConcurrentBag<(string Tool, string Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == McpToolAudit.MeterName && instrument.Name == "mmca.mcp.tool.calls")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? tool = null;
            string? outcome = null;
            foreach (var tag in tags)
            {
                tool = tag.Key == "tool" ? tag.Value as string : tool;
                outcome = tag.Key == "outcome" ? tag.Value as string : outcome;
            }

            // Other tests in the assembly share the static meter; keep only this test's tools.
            if (string.Equals(tool, "public_ping", StringComparison.Ordinal) || string.Equals(tool, "report_totals", StringComparison.Ordinal))
            {
                measurements.Add((tool!, outcome!));
            }
        });
        listener.Start();

        await using var app = await McpTestHost.StartAsync(McpTestHost.Enabled());
        await using var client = await McpTestHost.ConnectAsync(app);
        await client.CallToolAsync("public_ping", cancellationToken: TestContext.Current.CancellationToken);
        await client.CallToolAsync("report_totals", cancellationToken: TestContext.Current.CancellationToken);

        measurements.Should().Contain(("public_ping", McpToolAudit.Completed))
            .And.Contain(("report_totals", "Mcp.Forbidden"));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<(string Category, LogLevel Level, string Message)> Audit() =>
            [.. _entries.Where(entry => entry.Category == McpToolAudit.LogCategory)];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, logLevel, formatter(state, exception)));
        }
    }
}
