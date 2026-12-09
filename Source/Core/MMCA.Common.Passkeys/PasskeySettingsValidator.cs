using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Passkeys;

namespace MMCA.Common.Passkeys;

/// <summary>
/// Startup validation for <see cref="PasskeySettings"/> (ADR-139). Disabled settings need nothing;
/// enabled settings need the relying party and at least one absolute origin, and every failure names
/// the configuration key to fix, so a misconfigured host fails at start rather than at the first
/// ceremony.
/// </summary>
/// <remarks>
/// Two origin rules carry security weight. An <c>http</c> origin is accepted only on a loopback host
/// (<c>localhost</c>, a <c>*.localhost</c> name, <c>127.0.0.1</c> or <c>[::1]</c>): on any other host
/// the ceremony page and its script travel in clear, so anyone on the network path can rewrite them
/// and drive a ceremony the user did not mean. And each origin's host must be the relying party id or
/// a subdomain of it, the rule browsers apply to <c>rp.id</c>; an origin outside it could never
/// complete a ceremony and is usually a configuration slip that widens the accepted set.
/// </remarks>
internal sealed class PasskeySettingsValidator : IValidateOptions<PasskeySettings>
{
    /// <summary>Whether <paramref name="origin"/> is an absolute http(s) origin with no path, query or fragment.</summary>
    /// <param name="origin">The configured origin.</param>
    /// <returns><see langword="true"/> when the browser could report it as a ceremony origin.</returns>
    internal static bool IsAbsoluteOrigin(string? origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal)
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment);

    /// <summary>Whether <paramref name="origin"/> uses a scheme the browser protects: https anywhere, http only on a loopback host.</summary>
    /// <param name="origin">An origin that <see cref="IsAbsoluteOrigin"/> accepts.</param>
    /// <returns><see langword="true"/> when the origin is https, or http on a loopback host.</returns>
    internal static bool IsSecureOrLoopbackOrigin(Uri origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        return origin.Scheme == Uri.UriSchemeHttps
            || origin.IsLoopback
            || origin.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="origin"/>'s host is <paramref name="relyingPartyId"/> or a subdomain of it.</summary>
    /// <param name="origin">An origin that <see cref="IsAbsoluteOrigin"/> accepts.</param>
    /// <param name="relyingPartyId">The configured relying party id.</param>
    /// <returns><see langword="true"/> when the browser would accept the relying party id for this origin.</returns>
    internal static bool IsWithinRelyingParty(Uri origin, string relyingPartyId)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(relyingPartyId);
        var host = origin.IdnHost.TrimEnd('.');
        var rpId = relyingPartyId.Trim().TrimEnd('.');
        return string.Equals(host, rpId, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + rpId, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, PasskeySettings options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        List<string> failures = [];
        if (string.IsNullOrWhiteSpace(options.RelyingPartyId))
        {
            failures.Add("Passkeys:RelyingPartyId is required when Passkeys:Enabled is true (the registrable domain, for example example.com).");
        }

        if (string.IsNullOrWhiteSpace(options.RelyingPartyName))
        {
            failures.Add("Passkeys:RelyingPartyName is required when Passkeys:Enabled is true.");
        }

        if (options.Origins is not { Count: > 0 })
        {
            failures.Add("Passkeys:Origins needs at least one origin when Passkeys:Enabled is true (for example https://app.example.com).");
        }
        else
        {
            foreach (var origin in options.Origins)
            {
                AddOriginFailures(origin, options.RelyingPartyId, failures);
            }
        }

        if (string.IsNullOrWhiteSpace(options.DataSourceName))
        {
            failures.Add("Passkeys:DataSourceName is required.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>Adds the failures one configured origin earns, if any.</summary>
    /// <param name="origin">The configured origin.</param>
    /// <param name="relyingPartyId">The configured relying party id; a blank one is reported on its own key.</param>
    /// <param name="failures">The failures to add to.</param>
    private static void AddOriginFailures(string? origin, string? relyingPartyId, List<string> failures)
    {
        if (!IsAbsoluteOrigin(origin))
        {
            failures.Add($"Passkeys:Origins contains '{origin}', which is not an absolute origin such as https://app.example.com.");
            return;
        }

        var uri = new Uri(origin!, UriKind.Absolute);
        if (!IsSecureOrLoopbackOrigin(uri))
        {
            failures.Add($"Passkeys:Origins contains '{origin}', an http origin on a host that is not loopback. Use https; http is accepted only for localhost, *.localhost, 127.0.0.1 and [::1].");
        }

        if (!string.IsNullOrWhiteSpace(relyingPartyId) && !IsWithinRelyingParty(uri, relyingPartyId))
        {
            failures.Add($"Passkeys:Origins contains '{origin}', whose host is neither Passkeys:RelyingPartyId ('{relyingPartyId}') nor a subdomain of it.");
        }
    }
}
