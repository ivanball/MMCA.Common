using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MMCA.Common.Gateway.Configuration;
using MMCA.Common.Gateway.Forwarding;
using MMCA.Common.Gateway.RateLimiting;
using MMCA.Common.Gateway.Transforms;
using Yarp.ReverseProxy.Forwarder;

namespace MMCA.Common.Gateway;

/// <summary>
/// The single composition entry point for the MMCA gateway building blocks: shared cluster request
/// profiles resolved by <see cref="GatewayClusterProfileConfigFilter"/> (per property: the cluster's
/// own <c>HttpRequest</c>, then its <c>ClusterRequestOverrides</c> entry, then
/// <c>ClusterRequestDefaults</c>, forwarded exactly as resolved: no global switch rewrites the HTTP
/// version, so a cluster drops to HTTP/1.1 only through its own settings), destination health-check
/// defaults, route/cluster trace headers, removal of the edge limiter's trusted-caller and
/// synthetic-traffic headers and of a client-supplied tenant header from every proxied request, and
/// the named per-route rate-limiter policies YARP routes reference by name.
/// <para>
/// It deliberately does NOT load the route table: <c>LoadFromConfig</c> (or any other
/// <c>IProxyConfigProvider</c>) stays the host's call, because which section owns the routes, and
/// whether they come from configuration at all, is a host decision. This adds behavior ON TOP of
/// whatever config source the host chose.
/// </para>
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with extension(T) blocks, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class GatewayReverseProxyExtensions
{
    extension(IReverseProxyBuilder builder)
    {
        /// <summary>
        /// Binds <see cref="GatewaySettings"/> from the <c>MmcaGateway</c> configuration section and
        /// wires every building block onto the proxy.
        /// </summary>
        /// <param name="configuration">The application configuration.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <remarks>
        /// <para>
        /// The two config filters are independent: the profile filter owns <c>HttpRequest</c>, the
        /// health-check filter owns <c>HealthCheck</c>, and neither reads what the other wrote, so
        /// their relative order carries no meaning.
        /// </para>
        /// <para>
        /// This registers services; it maps nothing. The host still calls <c>MapReverseProxy()</c>,
        /// and <c>UseRateLimiter()</c> if it declared any named policies.
        /// </para>
        /// </remarks>
        public IReverseProxyBuilder AddMmcaGateway(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(configuration);

            var section = configuration.GetSection(GatewaySettings.SectionName);

            builder.Services.AddOptions<GatewaySettings>()
                .Bind(section)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // ValidateDataAnnotations does not recurse into the nested trace-header and health-check
            // objects, so their [Required] values are validated on start by this one.
            builder.Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<GatewaySettings>, GatewaySettingsValidator>());

            return Wire(builder, section.Get<GatewaySettings>() ?? new GatewaySettings());
        }

        /// <summary>
        /// Wires every building block onto the proxy from already-built settings, for a host that
        /// composes its gateway settings in code rather than in configuration.
        /// </summary>
        /// <param name="settings">The gateway settings.</param>
        /// <returns>The same builder for chaining.</returns>
        public IReverseProxyBuilder AddMmcaGateway(GatewaySettings settings)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(settings);

            // An explicit IOptions<> instance rather than a Configure<> callback: GatewaySettings is
            // init-only by design (the filters close over it for the process lifetime), so the value
            // has to be supplied whole rather than mutated into place.
            builder.Services.AddSingleton<IOptions<GatewaySettings>>(Options.Create(settings));

            return Wire(builder, settings);
        }
    }

    /// <summary>The registration body shared by both public overloads.</summary>
    /// <param name="builder">The reverse-proxy builder.</param>
    /// <param name="settings">The resolved settings, needed eagerly for the named policies.</param>
    /// <returns>The same builder for chaining.</returns>
    private static IReverseProxyBuilder Wire(IReverseProxyBuilder builder, GatewaySettings settings)
    {
        // Fail-fast at registration for BOTH overloads, as AddGatewayRoutePolicies does for the route
        // policies: a blank trace-header name would otherwise pass startup and throw from
        // Headers.Remove("") on every proxied request.
        GatewaySettingsValidator.ThrowIfInvalid(settings);
        builder.Services.AddGatewayRoutePolicies(settings);

        if (settings.Retry.Enabled)
        {
            AddConnectRetry(builder.Services);
        }

        // Post-configured, so it wraps whatever selector the host's own ConfigureKestrel set.
        builder.Services.AddOptions<KestrelServerOptions>().PostConfigure(GatewayHeaderEncoding.Apply);

        builder
            .AddConfigFilter<GatewayClusterProfileConfigFilter>()
            .AddConfigFilter<GatewayHealthCheckDefaultsConfigFilter>()
            .AddTransforms<GatewayTraceHeaderTransformProvider>()
            .AddTransforms<GatewayBypassHeaderTransformProvider>();

        // A client-supplied tenant header ends here unless a trusted edge in front owns it.
        if (!settings.ForwardTenantHeader)
        {
            builder.AddTransforms<GatewayTenantHeaderTransformProvider>();
        }

        return builder;
    }

    /// <summary>
    /// Replaces YARP's forwarder client factory with the retrying one. Registered after
    /// <c>AddReverseProxy</c>'s own <c>TryAdd</c>, so the last registration wins. A factory the host
    /// composed itself is never silently replaced: that fails registration, naming it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <exception cref="InvalidOperationException">The host already registered its own forwarder factory.</exception>
    private static void AddConnectRetry(IServiceCollection services)
    {
        var registered = services
            .Where(static descriptor => descriptor.ServiceType == typeof(IForwarderHttpClientFactory) && !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType())
            .ToList();

        var foreign = registered.Find(static implementation =>
            implementation != typeof(ForwarderHttpClientFactory)
            && implementation != typeof(GatewayRetryForwarderHttpClientFactory));
        if (foreign is not null || registered.Contains(null))
        {
            throw new InvalidOperationException(
                $"{GatewaySettings.SectionName}:Retry:Enabled is true, but an IForwarderHttpClientFactory is already "
                + $"registered ({foreign?.FullName ?? "a factory delegate"}), which the connect retry would replace. "
                + $"Keep that factory and set {GatewaySettings.SectionName}:Retry:Enabled to false, or remove it.");
        }

        if (registered.Contains(typeof(GatewayRetryForwarderHttpClientFactory)))
        {
            return;
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IForwarderHttpClientFactory, GatewayRetryForwarderHttpClientFactory>();
    }
}
