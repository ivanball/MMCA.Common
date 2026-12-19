using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// Names the tenant on the server-side API calls a Blazor Server host makes for a visitor, from the
/// host name the visitor's browser used: the request's host name is looked up in
/// <see cref="BrowserHostTenantSettings.Hosts"/> and the mapped tenant identifier is sent in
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
/// When the host name is not mapped, or no request is in scope (a background call with no visitor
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
/// <param name="options">The bound host-to-tenant map and header name.</param>
internal sealed class BrowserHostTenantHandler(
    IHttpContextAccessor httpContextAccessor,
    IOptions<BrowserHostTenantSettings> options) : DelegatingHandler
{
    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var settings = options.Value;

        // Always, whatever the lookup below finds: a tenant named anywhere else on this client is
        // never forwarded.
        request.Headers.Remove(settings.HeaderName);

        // HostString.Host is the host name without the port; the map's comparer ignores case.
        var host = httpContextAccessor.HttpContext?.Request.Host.Host;
        if (!string.IsNullOrEmpty(host) && settings.Hosts.TryGetValue(host, out var tenant) && !string.IsNullOrWhiteSpace(tenant))
        {
            request.Headers.TryAddWithoutValidation(settings.HeaderName, tenant);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
