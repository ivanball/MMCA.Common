using System.Diagnostics.CodeAnalysis;

namespace MMCA.Common.Shared.Http;

/// <summary>
/// The one "absolute https URL" predicate, for a value a browser or a mobile client fetches on every
/// visitor's behalf (a profile picture, a carrier tracking link): it must be absolute, so it never
/// resolves against the page that renders it, and its scheme must be <c>https</c>, so it never
/// downgrades the page to mixed content or carries a <c>javascript:</c>, <c>data:</c> or
/// <c>http:</c> value.
/// </summary>
/// <remarks>
/// A pure predicate: <see langword="null"/> and empty answer <see langword="false"/>. A field that is
/// optional states that at the call site (<c>string.IsNullOrEmpty(value) || HttpsUrl.IsAbsoluteHttps(value)</c>)
/// or uses <c>CommonInvariants.EnsureUrlIsAbsoluteHttps</c>, which lets an absent or blank value pass. The
/// scheme comparison is ordinal because <see cref="Uri.Scheme"/> is always lower case.
/// </remarks>
public static class HttpsUrl
{
    /// <summary>
    /// Determines whether <paramref name="value"/> parses as an absolute URI whose scheme is
    /// <c>https</c>. Takes the untrusted text itself: the point is to check it BEFORE anything
    /// turns it into a <see cref="Uri"/>.
    /// </summary>
    /// <param name="value">The candidate URL text.</param>
    /// <returns><see langword="true"/> for an absolute https URL; otherwise <see langword="false"/>.</returns>
    public static bool IsAbsoluteHttps([NotNullWhen(true)] string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsAbsoluteHttps(uri);

    /// <summary>
    /// Determines whether <paramref name="uri"/> is absolute and its scheme is <c>https</c>.
    /// </summary>
    /// <param name="uri">The candidate URI.</param>
    /// <returns><see langword="true"/> for an absolute https URI; otherwise <see langword="false"/>.</returns>
    public static bool IsAbsoluteHttps([NotNullWhen(true)] Uri? uri) =>
        uri is { IsAbsoluteUri: true }
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
}
