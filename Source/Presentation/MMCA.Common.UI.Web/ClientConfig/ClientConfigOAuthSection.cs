using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Services.Auth.OAuth;

namespace MMCA.Common.UI.Web.ClientConfig;

/// <summary>
/// The <c>OAuth</c> section of <c>/client-config</c>: which external sign-in providers the server head
/// offers, projected from its <see cref="IOAuthUISettings"/> into exactly the shape
/// <see cref="ConfigurationOAuthUISettings"/> reads on the WebAssembly client, so the sign-in page lists
/// the same providers after hydration as the prerender did.
/// </summary>
/// <remarks>
/// Only availability is forwarded: the three built-in flags (<c>GoogleEnabled</c>, <c>GitHubEnabled</c>,
/// <c>AppleEnabled</c>) and, per configured OIDC provider under <c>Oidc:&lt;Name&gt;</c>, <c>Enabled</c>,
/// <c>DisplayName</c> and <c>UsesDomains</c>. Never a client id, a secret, an authority or a domain list:
/// the document is anonymous. A host that adds its own <c>OAuth</c> section through the
/// <c>ClientConfig</c> callback replaces this one whole, so it must not (its copy would drop the OIDC
/// providers this section carries).
/// </remarks>
internal static class ClientConfigOAuthSection
{
    /// <summary>The section name, as the WebAssembly client's configuration reads it.</summary>
    internal const string SectionName = "OAuth";

    /// <summary>
    /// Builds the section from the head's registered <see cref="IOAuthUISettings"/>, or answers
    /// <see langword="null"/> when the head registers none.
    /// </summary>
    /// <param name="services">The request's service provider.</param>
    /// <returns>The section value, or <see langword="null"/>.</returns>
    internal static object? Build(IServiceProvider services)
    {
        var settings = services.GetService<IOAuthUISettings>();
        if (settings is null)
        {
            return null;
        }

        var oidc = settings.OidcProviders.ToDictionary(
            provider => provider.Name,
            provider => new OidcProviderFlags(Enabled: true, provider.DisplayName, provider.UsesDomains),
            StringComparer.OrdinalIgnoreCase);

        return new OAuthFlags(settings.GoogleEnabled, settings.GitHubEnabled, settings.AppleEnabled, oidc);
    }

    /// <summary>The served shape: the built-in flags and one entry per OIDC provider.</summary>
    private sealed record OAuthFlags(
        bool GoogleEnabled,
        bool GitHubEnabled,
        bool AppleEnabled,
        IReadOnlyDictionary<string, OidcProviderFlags> Oidc);

    /// <summary>One OIDC provider as the client lists it.</summary>
    private sealed record OidcProviderFlags(bool Enabled, string DisplayName, bool UsesDomains);
}
