namespace MMCA.Common.UI.Services.Capabilities.Interop;

/// <summary>
/// The scheme allow-list for external links (G26-5): <c>http</c>, <c>https</c>, <c>mailto</c>,
/// <c>tel</c>, <c>sms</c> and <c>otpauth</c> (the two-factor enrollment "open in authenticator app"
/// link). Anything else, such as <c>javascript:</c>, <c>data:</c>, <c>file:</c>, <c>intent:</c> or a
/// third-party app scheme taken from stored data, is neither rendered as a link nor handed to the OS.
/// </summary>
internal static class ExternalLinkScheme
{
    private static readonly HashSet<string> AllowedSchemes = [
        with(StringComparer.OrdinalIgnoreCase),
        Uri.UriSchemeHttp,
        Uri.UriSchemeHttps,
        Uri.UriSchemeMailto,
        "tel",
        "sms",
        "otpauth",
    ];

    /// <summary>Whether <paramref name="uri"/> is absolute and carries an allowed scheme.</summary>
    /// <param name="uri">The URI to check.</param>
    /// <returns><see langword="true"/> when the URI may be opened.</returns>
    public static bool IsAllowed(Uri uri) => uri.IsAbsoluteUri && AllowedSchemes.Contains(uri.Scheme);

    /// <summary>
    /// Whether <paramref name="href"/> may be rendered as an anchor: a relative reference (no scheme,
    /// because no colon comes before the first <c>/</c>, <c>?</c> or <c>#</c>), or an absolute URI with
    /// an allowed scheme. A value with a scheme that does not parse is refused, so whitespace or control
    /// characters inside a scheme (which browsers strip) cannot smuggle one past the check.
    /// </summary>
    /// <param name="href">The link target as the caller supplied it.</param>
    /// <returns><see langword="true"/> when the target is safe to render.</returns>
    public static bool IsSafeHref(string? href)
    {
        if (string.IsNullOrEmpty(href))
        {
            return true;
        }

        var colon = href.IndexOf(':', StringComparison.Ordinal);
        var firstDelimiter = href.IndexOfAny(['/', '?', '#']);
        var hasScheme = colon >= 0 && (firstDelimiter < 0 || colon < firstDelimiter);

        return !hasScheme || Uri.TryCreate(href, UriKind.Absolute, out var uri) && IsAllowed(uri);
    }
}
