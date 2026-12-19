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
///   "Hosts": [
///     { "Host": "acme.example.com", "Tenant": "acme" },
///     { "Host": "globex.example.com", "Tenant": "globex" }
///   ]
/// }
/// </code>
/// <para>
/// A list rather than a map keyed by host name, so every configuration key stays a plain name: as
/// environment variables the entries above are <c>BrowserHostTenants__Hosts__0__Host=acme.example.com</c>
/// and <c>BrowserHostTenants__Hosts__0__Tenant=acme</c>, with no dot in any variable name.
/// </para>
/// <para>
/// Validated at startup (<c>ValidateOnStart</c>): the host fails to start, naming the configuration
/// key, when <see cref="Hosts"/> is empty, when an entry's <see cref="BrowserHostTenantEntry.Host"/>
/// or <see cref="BrowserHostTenantEntry.Tenant"/> is blank, when a host is not a bare host name
/// (it contains <c>:</c>, <c>/</c> or white space), when two entries name the same host (ignoring
/// case), or when <see cref="HeaderName"/> is blank.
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
    /// Gets the browser host names this host serves, each with the tenant identifier it stands for
    /// (configuration keys <c>BrowserHostTenants:Hosts:{index}:Host</c> and <c>:Tenant</c>). A
    /// request's host name is matched against <see cref="BrowserHostTenantEntry.Host"/> without regard
    /// to case and without the port. Empty by default, which fails startup validation.
    /// </summary>
    public IList<BrowserHostTenantEntry> Hosts { get; } = [];
}
