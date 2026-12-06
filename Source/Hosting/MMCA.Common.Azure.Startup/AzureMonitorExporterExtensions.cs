using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.Aspire.Integrations;

namespace MMCA.Common.Azure;

/// <summary>
/// Registration extension that adds the Azure Monitor (Application Insights) OpenTelemetry exporter
/// beside the vendor-neutral OTLP exporter <c>AddServiceDefaults()</c> configures.
/// </summary>
public static class AzureMonitorExporterExtensions
{
    /// <summary>
    /// The environment variable the Azure Monitor distro reads its connection string from, and the
    /// gate for <see cref="AddAzureMonitorExporter{TBuilder}(TBuilder)"/>.
    /// </summary>
    public const string ConnectionStringKey = "APPLICATIONINSIGHTS_CONNECTION_STRING";

    extension<TBuilder>(TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        /// <summary>
        /// Exports logs, metrics and traces to Azure Monitor when
        /// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> is present, which the cloud deployment sets
        /// (e.g. Container Apps Bicep) so the telemetry flows to the workspace-based Application
        /// Insights resource. When absent or whitespace this method does nothing, so local
        /// development and tests take no Azure dependency at startup.
        /// <para>
        /// Call it AFTER <c>AddServiceDefaults()</c>: the outbox-poll and probe filter processors
        /// that service defaults register must run before this exporter's batch processor, or the
        /// spans they un-record are exported anyway. Both exporters can be active simultaneously;
        /// each ships its own copy.
        /// </para>
        /// <para>
        /// The distro replaces the host's trace sampler with its own, so a configured
        /// <c>Telemetry:TracesSampleRatio</c> is passed to it as <c>AzureMonitorOptions.SamplingRatio</c>
        /// (fixed-percentage sampling instead of the distro's rate-limited default); without the key the
        /// distro's default sampling applies.
        /// </para>
        /// <para>
        /// The distro's trace-based log sampler is switched off, so every log record the logging
        /// filters let through is exported whether or not the trace it was written in was sampled.
        /// With it on (the distro default), a ratio of 0.25 silently drops about three in four logs
        /// written inside a request, Critical and Error included, and any alert that reads them
        /// undercounts or never fires. Log volume is governed by the log-level floor instead.
        /// </para>
        /// </summary>
        /// <returns>The same builder instance for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// <c>AddServiceDefaults()</c> (or <c>ConfigureOpenTelemetry()</c>) has not run yet. Enforced
        /// whether or not the connection string is set, so a misordered host fails on a developer
        /// machine rather than only in the deployment that sets it.
        /// </exception>
        public TBuilder AddAzureMonitorExporter()
        {
            if (!builder.Services.Any(descriptor =>
                    descriptor.ServiceType == typeof(HostIntegrationMarker)
                    && !descriptor.IsKeyedService
                    && descriptor.ImplementationInstance is HostIntegrationMarker marker
                    && string.Equals(marker.Name, HostIntegrationNames.ServiceDefaultsTelemetry, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    "AddAzureMonitorExporter() must run after AddServiceDefaults() (or ConfigureOpenTelemetry()): the outbox-poll and probe filter processors service defaults register have to run before the Azure Monitor exporter's batch processor, or the spans they drop are exported anyway. Move the call below builder.AddServiceDefaults().");
            }

            // The gate. Absent means "do nothing": no exporter, and no receipt either, so a connection
            // string that only appears in a source added after this call still trips the startup check.
            if (string.IsNullOrWhiteSpace(builder.Configuration[ConnectionStringKey]))
            {
                return builder;
            }

            // The receipt the core startup tripwire checks: APPLICATIONINSIGHTS_CONNECTION_STRING set
            // without this call fails the host instead of starting it with no telemetry export.
            builder.Services.AddSingleton(new HostIntegrationMarker(HostIntegrationNames.AzureMonitorExporter));

            // The distro installs its own trace sampler (rate-limited by default), which replaces the
            // ParentBased ratio sampler AddServiceDefaults set from Telemetry:TracesSampleRatio, so the
            // host's cost knob would be silently ignored in the one configuration where it matters.
            // Hand the ratio to the distro instead; with no ratio its own default stands.
            // The parameterless overload is the one that binds the distro's own AzureMonitor section
            // (AzureMonitor__EnableLiveMetrics=false and the rest); the overload taking a delegate
            // does not. The adapter's own settings are applied with PostConfigure, after that binding.
            var hasTraceSampleRatio = MMCA.Common.Aspire.Extensions.TryGetTraceSampleRatio(builder.Configuration, out var traceSampleRatio);
            builder.Services.AddOpenTelemetry().UseAzureMonitor();
            builder.Services.PostConfigure<AzureMonitorOptions>(options =>
            {
                // Logs are never sampled by their trace's decision: the distro default would drop
                // every log written inside a sampled-out trace, security and error records included.
                options.EnableTraceBasedLogsSampler = false;
                if (hasTraceSampleRatio)
                {
                    options.SamplingRatio = (float)traceSampleRatio;
                    options.TracesPerSecond = null;
                }
            });

            return builder;
        }
    }
}
