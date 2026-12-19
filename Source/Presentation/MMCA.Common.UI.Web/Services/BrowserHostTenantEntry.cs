namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// One entry of <see cref="BrowserHostTenantSettings.Hosts"/>: a browser host name and the tenant
/// identifier it stands for, bound from <c>BrowserHostTenants:Hosts:{index}:Host</c> and
/// <c>BrowserHostTenants:Hosts:{index}:Tenant</c>.
/// </summary>
public sealed class BrowserHostTenantEntry
{
    /// <summary>
    /// Gets or sets the bare host name the browser uses, for example <c>acme.example.com</c>: no
    /// scheme, port, path or white space. Matched without regard to case.
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>Gets or sets the tenant identifier sent to the API for requests to <see cref="Host"/>.</summary>
    public string Tenant { get; set; } = string.Empty;
}
