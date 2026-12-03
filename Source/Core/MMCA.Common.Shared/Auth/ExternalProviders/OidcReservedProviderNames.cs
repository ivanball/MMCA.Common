using System.Collections.Frozen;

namespace MMCA.Common.Shared.Auth.ExternalProviders;

/// <summary>
/// The names a generic OIDC provider section (<c>OAuth:Oidc:&lt;Name&gt;</c>) may not take, compared
/// ignoring case: the three built-in providers, whose literal routes and schemes already exist, and the
/// literal route segments of the external sign-in controller under <c>auth/oauth/</c>, which would
/// shadow the provider's challenge route. One list for both halves: the API refuses such a section at
/// startup, and the UI never lists one as a sign-in option.
/// </summary>
public static class OidcReservedProviderNames
{
    /// <summary>Every reserved name, compared ignoring case.</summary>
    public static IReadOnlySet<string> All { get; } = FrozenSet.ToFrozenSet(
        ["google", "github", "apple", "complete", "exchange", "discover"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="name"/> is reserved.</summary>
    /// <param name="name">A provider section name.</param>
    /// <returns><see langword="true"/> when an OIDC provider may not use the name.</returns>
    public static bool IsReserved(string name) => All.Contains(name);
}
