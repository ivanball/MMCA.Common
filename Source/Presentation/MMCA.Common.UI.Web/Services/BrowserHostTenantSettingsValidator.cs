using System.Globalization;
using Microsoft.Extensions.Options;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// Startup validation for <see cref="BrowserHostTenantSettings"/>, registered by
/// <c>AddTenantFromBrowserHost(configuration)</c> with <c>ValidateOnStart</c>. A host that opted into
/// naming the tenant from the browser host but lists no host would send every API call without a
/// tenant; a blank host, tenant or header name can never name one; a host carrying a scheme, port,
/// path or white space can never equal a request's host name; and two entries for the same host
/// would leave the tenant to list order. Each fails the boot with a message naming the
/// configuration key.
/// </summary>
internal sealed class BrowserHostTenantSettingsValidator : IValidateOptions<BrowserHostTenantSettings>
{
    private const string Section = BrowserHostTenantSettings.SectionName;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, BrowserHostTenantSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.HeaderName))
        {
            failures.Add($"{Section}:HeaderName must not be blank; it names the header that carries the tenant to the API.");
        }

        if (options.Hosts.Count == 0)
        {
            failures.Add(
                $"{Section}:Hosts must list at least one entry with a Host and the Tenant it stands for, for example " +
                $"\"{Section}\": {{ \"Hosts\": [ {{ \"Host\": \"acme.example.com\", \"Tenant\": \"acme\" }} ] }}.");
        }

        // First index of each host, ignoring case, so a repeat names both entries.
        var firstIndexByHost = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < options.Hosts.Count; index++)
        {
            ValidateEntry(options.Hosts[index], index, firstIndexByHost, failures);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateEntry(
        BrowserHostTenantEntry? entry,
        int index,
        Dictionary<string, int> firstIndexByHost,
        List<string> failures)
    {
        var key = EntryKey(index);

        if (string.IsNullOrWhiteSpace(entry?.Host))
        {
            failures.Add($"{key}:Host must not be blank; it must be a host name such as 'acme.example.com'.");
        }
        else if (!IsBareHostName(entry.Host))
        {
            failures.Add(
                $"{key}:Host '{entry.Host}' is not a bare host name; give the host only, such as 'acme.example.com' " +
                "(no scheme, port, path or white space).");
        }
        else if (!firstIndexByHost.TryAdd(entry.Host, index))
        {
            failures.Add(
                $"{key}:Host '{entry.Host}' repeats {EntryKey(firstIndexByHost[entry.Host])}:Host " +
                "(host names are compared without regard to case); each host must be listed once.");
        }

        if (string.IsNullOrWhiteSpace(entry?.Tenant))
        {
            failures.Add($"{key}:Tenant must not be blank; every host must name the tenant it stands for.");
        }
    }

    private static string EntryKey(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{Section}:Hosts:{index}");

    // A ':' is a port or a scheme, a '/' a path or a scheme; neither can appear in a request's host
    // name, and white space never can.
    private static bool IsBareHostName(string host) =>
        !host.Contains(':', StringComparison.Ordinal)
        && !host.Contains('/', StringComparison.Ordinal)
        && !host.Any(char.IsWhiteSpace);
}
