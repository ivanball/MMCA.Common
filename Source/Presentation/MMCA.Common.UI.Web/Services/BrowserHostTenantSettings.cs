namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// Strongly-typed options bound to the <c>"BrowserHostTenants"</c> configuration section, read by
/// <c>AddTenantFromBrowserHost(configuration)</c>: which tenant each browser host name of a Blazor
/// Server host stands for, and the header that names it on this host's server-side API calls.
/// </summary>
/// <remarks>
/// <para>
/// Example (<c>appsettings.json</c>):
/// </para>
/// <code>
/// "BrowserHostTenants": {
///   "HeaderName": "X-Tenant-Id",
///   "Hosts": { "acme.example.com": "acme", "globex.example.com": "globex" }
/// }
/// </code>
/// <para>
/// Validated at startup (<c>ValidateOnStart</c>): the host fails to start, naming the configuration
/// key, when <see cref="Hosts"/> is empty, when a host name or a tenant identifier in it is blank, or
/// when <see cref="HeaderName"/> is blank.
/// </para>
/// <para>
/// <b>Trust model.</b> The host name is the one the browser used, as this host sees it after its own
/// forwarded-headers middleware. Mapping it to a tenant separates tenants by address; it is not
/// authentication, and it is only safe when the API is reachable only from this host, so that no
/// other caller can present the tenant header the API trusts.
/// </para>
/// </remarks>
public sealed class BrowserHostTenantSettings
{
    /// <summary>Configuration section name used for binding.</summary>
    public const string SectionName = "BrowserHostTenants";

    /// <summary>The header named when the section sets none.</summary>
    public const string DefaultHeaderName = "X-Tenant-Id";

    /// <summary>
    /// Gets or sets the request header that names the tenant on this host's API calls (default
    /// <c>X-Tenant-Id</c>). It must be the header the API's tenant resolution reads
    /// (<c>Tenancy:ResolutionOrder</c> listing <c>Header</c>, with <c>Tenancy:TrustTenantHeader</c> true).
    /// </summary>
    public string HeaderName { get; set; } = DefaultHeaderName;

    /// <summary>
    /// Gets the browser host names this host serves, each mapped to the tenant identifier it stands
    /// for. Host names are compared without regard to case and without the port.
    /// </summary>
    public IDictionary<string, string> Hosts { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
