using Microsoft.Extensions.Options;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// Startup validation for <see cref="BrowserHostTenantSettings"/>, registered by
/// <c>AddTenantFromBrowserHost(configuration)</c> with <c>ValidateOnStart</c>. A host that opted into
/// naming the tenant from the browser host but maps no host would send every API call without a
/// tenant, and a blank host name, tenant identifier or header name can never name one, so each fails
/// the boot with a message naming the configuration key.
/// </summary>
internal sealed class BrowserHostTenantSettingsValidator : IValidateOptions<BrowserHostTenantSettings>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, BrowserHostTenantSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        const string section = BrowserHostTenantSettings.SectionName;

        if (string.IsNullOrWhiteSpace(options.HeaderName))
        {
            failures.Add($"{section}:HeaderName must not be blank; it names the header that carries the tenant to the API.");
        }

        if (options.Hosts.Count == 0)
        {
            failures.Add(
                $"{section}:Hosts must map at least one browser host name to its tenant identifier, " +
                $"for example \"{section}\": {{ \"Hosts\": {{ \"acme.example.com\": \"acme\" }} }}.");
        }

        foreach (var (host, tenant) in options.Hosts)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                failures.Add($"{section}:Hosts has a blank host name; every key must be a host name such as 'acme.example.com'.");
            }

            if (string.IsNullOrWhiteSpace(tenant))
            {
                failures.Add($"{section}:Hosts:{host} has a blank tenant identifier; every host name must map to a tenant.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
