using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// Names the tenant on the server-side API calls a Blazor Server host makes for a visitor, from the
/// host name the visitor's browser used: the request's host name is looked up in
/// <see cref="BrowserHostTenantSettings.Hosts"/> and the matching entry's tenant identifier is sent in
/// <see cref="BrowserHostTenantSettings.HeaderName"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Same source as <see cref="BrowserOriginHandler"/>.</b> The host name comes from the HTTP
/// request that carries this work: the page request during prerender, the connection the circuit was
/// established on afterwards. It is compared without regard to case and without the port.
/// </para>
/// <para>
/// <b>Only this handler names the tenant.</b> Any header named
/// <see cref="BrowserHostTenantSettings.HeaderName"/> already on the outgoing request (default request
/// headers included) is always removed first, so no other code can name a tenant on this client.
/// When no entry lists the host name, or no request is in scope (a background call with no visitor
/// behind it), no tenant header is sent and the API's <c>Tenancy:RequireTenant</c> refuses the call;
/// there is no fallback to a default tenant.
/// </para>
/// <para>
/// <b>Trust model.</b> The host name is the one the browser used, as this host sees it after its own
/// forwarded-headers middleware, so it is only as far back as this host trusts its own proxies. Naming
/// the tenant from it separates tenants by address; it is not authentication (the API still
/// authenticates and authorizes the caller). It is only safe when the API is reachable only from this
/// host: the API trusts the tenant header (<c>Tenancy:TrustTenantHeader</c>), so any other caller that
/// could reach it could name any tenant.
/// </para>
/// </remarks>
/// <param name="httpContextAccessor">Reads the request in scope; an async-local, so it crosses the
/// handler's own DI scope.</param>
/// <param name="options">The bound host list and header name, read once when the handler is built.</param>
internal sealed class BrowserHostTenantHandler(
    IHttpContextAccessor httpContextAccessor,
    IOptions<BrowserHostTenantSettings> options) : DelegatingHandler
{
    private readonly string _headerName = options.Value.HeaderName;

    // Built once per handler instance, never per call. IHttpClientFactory builds a client's handler
    // chain once per handler lifetime (two minutes by default) and shares it across every request in
    // that window, so this lookup is rebuilt at most that often.
    private readonly Dictionary<string, string> _tenantByHost = BuildLookup(options.Value.Hosts);

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Always, whatever the lookup below finds: a tenant named anywhere else on this client is
        // never forwarded.
        request.Headers.Remove(_headerName);

        // HostString.Host is the host name without the port; the lookup's comparer ignores case.
        var host = httpContextAccessor.HttpContext?.Request.Host.Host;
        if (!string.IsNullOrEmpty(host) && _tenantByHost.TryGetValue(host, out var tenant))
        {
            request.Headers.TryAddWithoutValidation(_headerName, tenant);
        }

        return base.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Maps each listed host to its tenant, ignoring case. Startup validation refuses blank values
    /// and repeated hosts; should an unvalidated list reach here, a blank entry is skipped and the
    /// first entry for a host wins, so the handler never throws for its configuration.
    /// </summary>
    private static Dictionary<string, string> BuildLookup(IList<BrowserHostTenantEntry> entries)
    {
        var lookup = new Dictionary<string, string>(entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Where(e => !string.IsNullOrWhiteSpace(e?.Host) && !string.IsNullOrWhiteSpace(e.Tenant)))
        {
            lookup.TryAdd(entry.Host, entry.Tenant);
        }

        return lookup;
    }
}
