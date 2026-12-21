using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using MMCA.Common.Aspire.Gateway;
using MMCA.Common.Aspire.Security;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Web.Security;
using MMCA.Common.UI.Web.Services;

namespace MMCA.Common.UI.Web;

/// <summary>
/// Registration extensions for the server-side Blazor Web host pieces this package ships. Hosts call
/// these from <c>Program.cs</c> instead of registering app-local copies of the implementations.
/// </summary>
public static class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the cookie-backed Blazor Server token storage
        /// (<see cref="ServerTokenStorageService"/> behind the scoped <c>ITokenStorageService</c>): the
        /// HttpOnly session cookie during SSR prerender, an in-memory token hydrated via the
        /// same-origin refresh endpoint on the interactive circuit (ADR-022). Pair with the session
        /// cookie plumbing from MMCA.Common.API (<c>AddServerAuthSessionCookie</c> /
        /// <c>UseCookieSessionRefresh</c>) and a registered <c>ITokenRefresher</c>. A storage resolved in
        /// another DI scope (the <c>IHttpClientFactory</c> handler scope the <c>"APIClient"</c> auth
        /// handler lives in) answers with the calling circuit's own storage, so a call that leaves the
        /// bearer to that handler carries the circuit's current token.
        /// <para>
        /// Also forwards the visitor's origin on this host's server-side <c>"APIClient"</c> calls:
        /// each request carries <c>X-Forwarded-For</c> set to the remote IP, and <c>User-Agent</c> set
        /// to the browser's user-agent, of the HTTP request behind the render (the page request during
        /// prerender, the circuit's connection afterwards), the same values the cookie-session refresh
        /// already forwards, so per-client limits such as the registration rate limit key on the
        /// visitor instead of on this host and a sign-in records the visitor's device. Nothing is sent
        /// when no request is in scope. A host with its own server-side client adds the same
        /// forwarding to it with <c>AddBrowserOriginForwarding()</c>.
        /// </para>
        /// </summary>
        public IServiceCollection AddCommonServerTokenStorage()
        {
            services.AddHttpContextAccessor();

            // The UI services' named client (AddUIShared); a second AddHttpClient call with the same
            // name appends to that client's pipeline, whichever of the two registrations runs first.
            services.AddHttpClient("APIClient").AddBrowserOriginForwarding();

            // The "APIClient" handlers live in an IHttpClientFactory handler scope shared by every circuit,
            // so the storage the auth handler resolves there forwards each call to the calling circuit's
            // own storage (published per inbound activity by the circuit handler below).
            services.TryAddEnumerable(ServiceDescriptor.Scoped<CircuitHandler, CircuitServicesAccessorHandler>());
            services.AddScoped<ServerTokenStorageService>();
            return services.AddScoped<ITokenStorageService, CircuitRoutedTokenStorage>();
        }

        /// <summary>
        /// Registers the Blazor host's dynamic Content-Security-Policy provider
        /// (<c>connect-src</c> pinned to the configured API/Gateway origin from <c>ApiSettings</c>,
        /// enforced <c>connect-src 'self'</c> fallback on misconfiguration). Call BEFORE
        /// <c>AddCommonSecurityHeaders</c> so it wins over the default static provider (which is
        /// registered with <c>TryAdd</c>).
        /// <para>
        /// Also binds <see cref="BlazorCspSettings"/> from the <c>"BlazorCsp"</c> configuration
        /// section (resolved from the container's <see cref="IConfiguration"/>) and validates it on
        /// start: <c>BlazorCsp:FrameSources</c> lists the https origins the host's pages may frame,
        /// emitted as <c>frame-src 'self' &lt;origins&gt;</c>. An absent or empty list leaves the
        /// policy unchanged; an invalid entry fails the boot.
        /// </para>
        /// </summary>
        public IServiceCollection AddCommonBlazorCsp()
        {
            services.AddOptions<BlazorCspSettings>()
                .BindConfiguration(BlazorCspSettings.SectionName)
                .ValidateOnStart();

            // TryAddEnumerable: calling this twice must not run the same validation twice.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<BlazorCspSettings>, BlazorCspSettingsValidator>());

            return services.AddSingleton<ICspPolicyProvider, BlazorCspPolicyProvider>();
        }

        /// <summary>
        /// Presents the deployment's trusted-internal-caller secret on this host's server-to-server
        /// calls to the gateway, so they take the gateway's no-limiter partition instead of
        /// collapsing every visitor into one client-IP window. Composes
        /// <see cref="TrustedCallerHandler"/> onto every <c>HttpClient</c> the host creates; the
        /// handler stamps only requests whose origin is the gateway.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Opt in.</b> The whole feature is off unless
        /// <c>GatewayRateLimiting:TrustedCallerSecret</c> is set: with no secret (the local and CI
        /// default) this registers nothing at all and every call stays rate limited exactly as it is
        /// today. The gateway must be configured from the SAME
        /// <c>GatewayRateLimiting</c> section, so one section configures both ends
        /// (<see cref="GatewayRateLimitingSettings"/>).
        /// </para>
        /// <para>
        /// <b>Server only.</b> The secret exempts a component this deployment ships, never a
        /// visitor's browser, so it must never reach client-side code: supply it from a secret store
        /// or the environment (<c>GatewayRateLimiting__TrustedCallerSecret</c>) to the SSR host
        /// alone, never to the WebAssembly client or a rendered page.
        /// </para>
        /// <para>
        /// <b>Why every client.</b> The call that suffers most from the per-IP collapse is the
        /// cookie-session token refresh, whose client the framework creates under a name a host has
        /// no supported way to reach, so there is no single name to configure. The gateway origin
        /// comes from <c>Api:ApiEndpoint</c> (<see cref="ApiSettings"/>), the endpoint this host's
        /// server-side calls already target; a host whose endpoint is missing or not an absolute URI
        /// registers nothing.
        /// </para>
        /// </remarks>
        /// <param name="configuration">The host's configuration.</param>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddTrustedCallerHeader(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var settings = configuration.GetSection(GatewayRateLimitingSettings.SectionName)
                .Get<GatewayRateLimitingSettings>() ?? new GatewayRateLimitingSettings();

            // ApiEndpoint, not WasmApiEndpoint: this stamps SERVER-side calls, and the browser-facing
            // endpoint the CSP pins is a different question.
            var apiEndpoint = configuration.GetSection(ApiSettings.SectionName)
                .Get<ApiSettings>()?.ApiEndpoint;

            if (string.IsNullOrWhiteSpace(settings.TrustedCallerSecret)
                || string.IsNullOrWhiteSpace(settings.TrustedCallerHeaderName)
                || !Uri.TryCreate(apiEndpoint, UriKind.Absolute, out var gatewayOrigin))
            {
                return services;
            }

            var headerName = settings.TrustedCallerHeaderName;
            var secret = settings.TrustedCallerSecret;

            // Insert(0), not Add: index 0 is the OUTERMOST handler, so the origin gate judges the
            // authority the caller wrote, which is the authority this host configured. Appending
            // would put the gate inside whatever AddServiceDefaults registered, and Aspire's
            // service-discovery handler REWRITES the authority mid-pipeline: a host whose
            // Api:ApiEndpoint is a discovery name (https+http://gateway) would present the resolved
            // authority (https://gateway.local) to a gate configured with the unresolved one, never
            // match, and silently lose the rate-limit exemption. Inserting at the front also makes
            // the answer independent of whether a host calls AddServiceDefaults before or after
            // this, which is not something a host should have to know.
            services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(builder =>
                    builder.AdditionalHandlers.Insert(
                        0,
                        new TrustedCallerHandler(headerName, secret, gatewayOrigin))));

            return services;
        }
    }

    extension(IHttpClientBuilder builder)
    {
        /// <summary>
        /// Forwards the visitor's origin on this client's calls: each request carries
        /// <c>X-Forwarded-For</c> set to the remote IP, and <c>User-Agent</c> set to the browser's
        /// user-agent, of the HTTP request behind the render (the page request during prerender, the
        /// circuit's connection afterwards). Chain it onto the typed or named client a Blazor Server
        /// host calls its API with when that client is not the framework's <c>"APIClient"</c>, which
        /// <c>AddCommonServerTokenStorage()</c> already forwards on; the values and their semantics
        /// are the same.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Pair it with the trusted-caller secret.</b> Forwarding alone changes nothing at the API,
        /// which never reads <c>X-Forwarded-For</c> from an ordinary sender beyond its
        /// forwarded-headers step, so every anonymous call this host makes still counts against this
        /// host's one address. For the API to count those calls per visitor, this host also calls
        /// <c>AddTrustedCallerHeader</c> (with <c>GatewayRateLimiting:TrustedCallerSecret</c>), and the
        /// API takes the same value as <c>RateLimiting:TrustedCallerSecret</c>; the API then keys its
        /// anonymous window on the visitor this handler forwards.
        /// </para>
        /// <para>
        /// <b>Server only.</b> The handler reads the request in scope through
        /// <c>IHttpContextAccessor</c>, which only a server host has. A WebAssembly client's calls
        /// leave the browser itself and carry the browser's own headers, so never add this there.
        /// When no request is in scope (a background call with no visitor behind it) nothing is sent.
        /// </para>
        /// </remarks>
        /// <returns>The same builder, for further chaining.</returns>
        public IHttpClientBuilder AddBrowserOriginForwarding()
        {
            ArgumentNullException.ThrowIfNull(builder);

            builder.Services.AddHttpContextAccessor();
            builder.Services.TryAddTransient<BrowserOriginHandler>();
            return builder.AddHttpMessageHandler<BrowserOriginHandler>();
        }

        /// <summary>
        /// Names the tenant on this client's calls from the host name of the visitor's request: binds
        /// <see cref="BrowserHostTenantSettings"/> from the <c>"BrowserHostTenants"</c> section,
        /// validates it at startup, registers <c>IHttpContextAccessor</c> and adds
        /// <see cref="BrowserHostTenantHandler"/> to the client's pipeline. Each request carries the
        /// header named by <c>BrowserHostTenants:HeaderName</c> (default <c>X-Tenant-Id</c>) set to the
        /// <c>Tenant</c> of the <c>BrowserHostTenants:Hosts</c> entry whose <c>Host</c> is the visitor's
        /// host name (the page request during prerender, the circuit's connection afterwards; compared
        /// without regard to case and without the port).
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Not a tenant resolution strategy.</b> The API keeps resolving the tenant from the header
        /// it already trusts (<c>Tenancy:ResolutionOrder</c> listing <c>Header</c>, with
        /// <c>Tenancy:TrustTenantHeader</c> true); this host is the one caller that sets that header,
        /// from the address the visitor typed, which only this host sees.
        /// </para>
        /// <para>
        /// <b>Trust model.</b> The host name is the one the browser used, as this host sees it after
        /// its own forwarded-headers middleware. This separates tenants by address; it is not
        /// authentication, and it is only safe when the API is reachable only from this host.
        /// </para>
        /// <para>
        /// <b>No fallback.</b> Any tenant header already on a request (default request headers
        /// included) is always removed. A host name that no entry lists, or a call with no request in
        /// scope (a background call), carries no tenant header, so the API's
        /// <c>Tenancy:RequireTenant</c> refuses it; no default tenant is ever sent.
        /// </para>
        /// <para>
        /// <b>Fails the boot</b>, naming the configuration key, when <c>BrowserHostTenants:Hosts</c> is
        /// empty, when an entry's <c>Host</c> or <c>Tenant</c> is blank, when a <c>Host</c> is not a
        /// bare host name (it contains <c>:</c>, <c>/</c> or white space), when two entries name the
        /// same host (ignoring case), or when <c>BrowserHostTenants:HeaderName</c> is blank. <b>Server only</b>, like
        /// <c>AddBrowserOriginForwarding()</c>.
        /// </para>
        /// </remarks>
        /// <param name="configuration">The host's configuration.</param>
        /// <returns>The same builder, for further chaining.</returns>
        public IHttpClientBuilder AddTenantFromBrowserHost(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(configuration);

            // Bound once, like the validator below: chaining this onto a second client must not bind
            // the section again, which would append every Hosts entry a second time.
            if (!builder.Services.Any(static descriptor =>
                descriptor.ServiceType == typeof(IValidateOptions<BrowserHostTenantSettings>)
                && descriptor.ImplementationType == typeof(BrowserHostTenantSettingsValidator)))
            {
                builder.Services.AddOptions<BrowserHostTenantSettings>()
                    .Bind(configuration.GetSection(BrowserHostTenantSettings.SectionName))
                    .ValidateOnStart();
            }

            // TryAddEnumerable: chaining this onto two clients must not run the same validation twice.
            builder.Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<BrowserHostTenantSettings>, BrowserHostTenantSettingsValidator>());

            builder.Services.AddHttpContextAccessor();
            builder.Services.TryAddTransient<BrowserHostTenantHandler>();
            return builder.AddHttpMessageHandler<BrowserHostTenantHandler>();
        }
    }
}
