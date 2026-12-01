using Microsoft.AspNetCore.DataProtection;
using MMCA.Common.API.SessionCookies;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// One process-wide DataProtection provider for the session-cookie tests, so a value protected here
/// unprotects in the reader, handler and refresher built over <see cref="Provider"/>, the way the
/// server-written access-token cookie does in a host.
/// </summary>
internal static class TestCookieProtection
{
    /// <summary>The shared provider (ephemeral keys, in memory).</summary>
    internal static readonly IDataProtectionProvider Provider = new EphemeralDataProtectionProvider();

    /// <summary>Protects an access token the way the server writes it into the cookie.</summary>
    /// <param name="accessToken">The raw access token.</param>
    /// <returns>The cookie value.</returns>
    internal static string Protect(string accessToken) =>
        Provider.CreateProtector(SessionCookieEndpoints.AccessTokenCookieProtectionPurpose).Protect(accessToken);

    /// <summary>Unprotects an access-token cookie value written by the server.</summary>
    /// <param name="cookieValue">The cookie value.</param>
    /// <returns>The raw access token.</returns>
    internal static string Unprotect(string cookieValue) =>
        Provider.CreateProtector(SessionCookieEndpoints.AccessTokenCookieProtectionPurpose).Unprotect(cookieValue);
}
