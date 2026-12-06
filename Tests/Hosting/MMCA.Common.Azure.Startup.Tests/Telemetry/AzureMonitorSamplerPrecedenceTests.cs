using System.Diagnostics;
using System.Reflection;
using AwesomeAssertions;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Aspire;
using OpenTelemetry.Trace;

namespace MMCA.Common.Azure.Startup.Tests.Telemetry;

/// <summary>
/// ASP-107 (check C2): <c>Telemetry:TracesSampleRatio</c> is the trace-cost knob, and the deployed
/// configuration is the only one where it matters, which is exactly the one that also runs
/// <c>AddAzureMonitorExporter()</c>. The Azure Monitor distro sets a sampler of its own, so this test
/// resolves the real <see cref="TracerProvider"/> with both registrations in place and asserts what
/// the provider actually samples with, rather than what the configuration says. Run first as the
/// check, it failed: the distro's RateLimitedSampler replaced the host's ratio sampler and kept every
/// trace. The adapter now passes the ratio to the distro as <c>AzureMonitorOptions.SamplingRatio</c>.
/// </summary>
public sealed class AzureMonitorSamplerPrecedenceTests
{
    private const string ConnectionString =
        "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://localhost/";

    [Fact]
    public void TheHostsTraceSampleRatio_SurvivesTheAzureMonitorExporter()
    {
        var sampler = ResolveSampler(new() { ["Telemetry:TracesSampleRatio"] = "0.25" });

        SampledShare(sampler).Should().BeInRange(
            0.20,
            0.30,
            $"a ratio of 0.25 keeps about a quarter of root traces, whatever sampler the distro installs (resolved: {sampler.GetType().Name} {sampler.Description})");
    }

    /// <summary>
    /// Logs are not sampled by their trace's decision. The distro's trace-based log sampler is on by
    /// default, so with a 0.25 ratio about three in four logs written inside a request never reach
    /// the workspace, and an alert that reads those logs undercounts or never fires.
    /// Asserted with and without a configured ratio, since the adapter takes a different path for each.
    /// </summary>
    [Theory]
    [InlineData("0.25")]
    [InlineData(null)]
    public void LogsAreNotSampledByTheirTrace(string? ratio)
    {
        var settings = new Dictionary<string, string?>();
        if (ratio is not null)
        {
            settings["Telemetry:TracesSampleRatio"] = ratio;
        }

        using var host = BuildHost(settings);
        var options = host.Services
            .GetRequiredService<IOptionsMonitor<AzureMonitorOptions>>()
            .Get(Options.DefaultName);

        options.EnableTraceBasedLogsSampler.Should().BeFalse(
            "a log the logging filters let through is exported whatever the sampling decision of the trace it was written in");
    }

    /// <summary>
    /// The share of 4,000 fresh root traces the sampler keeps for export (RecordAndSample; a
    /// RecordOnly span is never exported).
    /// </summary>
    private static double SampledShare(Sampler sampler)
    {
        const int traces = 4_000;
        var kept = 0;
        for (var i = 0; i < traces; i++)
        {
            var parameters = new SamplingParameters(
                default,
                ActivityTraceId.CreateRandom(),
                "GET /orders",
                ActivityKind.Server);
            if (sampler.ShouldSample(in parameters).Decision == SamplingDecision.RecordAndSample)
            {
                kept++;
            }
        }

        return kept / (double)traces;
    }

    private static Sampler ResolveSampler(Dictionary<string, string?> settings)
    {
        using var host = BuildHost(settings);
        var provider = host.Services.GetRequiredService<TracerProvider>();
        var samplerProperty = provider.GetType().GetProperty(
            "Sampler", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        samplerProperty.Should().NotBeNull("the SDK provider exposes the sampler it resolved");
        return (Sampler)samplerProperty!.GetValue(provider)!;
    }

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        settings["OTEL_EXPORTER_OTLP_ENDPOINT"] = string.Empty;
        settings["APPLICATIONINSIGHTS_CONNECTION_STRING"] = ConnectionString;

        // Nothing leaves the machine: no Live Metrics session, no offline store, and the ingestion
        // endpoint is localhost (no span is ever exported by these tests anyway).
        settings["AzureMonitor:EnableLiveMetrics"] = "false";
        settings["AzureMonitor:DisableOfflineStorage"] = "true";

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.AddServiceDefaults();
        builder.AddAzureMonitorExporter();
        return builder.Build();
    }
}
