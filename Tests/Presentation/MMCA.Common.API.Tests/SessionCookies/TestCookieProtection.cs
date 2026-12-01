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

    /// <summary>Protects a view-as token the way the proxy writes it into the overlay cookie.</summary>
    /// <param name="viewAsToken">The raw view-as access token.</param>
    /// <returns>The overlay cookie value.</returns>
    internal static string ProtectViewAs(string viewAsToken) =>
        Provider.CreateProtector(ViewAsOverlayCookie.ProtectionPurpose).Protect(viewAsToken);

    /// <summary>Unprotects an overlay cookie value written by the proxy.</summary>
    /// <param name="cookieValue">The cookie value.</param>
    /// <returns>The raw view-as access token.</returns>
    internal static string UnprotectViewAs(string cookieValue) =>
        Provider.CreateProtector(ViewAsOverlayCookie.ProtectionPurpose).Unprotect(cookieValue);

    /// <summary>An unsigned JWT for <paramref name="subject"/> that expires at <paramref name="expires"/>.</summary>
    /// <param name="subject">The <c>sub</c> claim.</param>
    /// <param name="expires">The UTC expiry.</param>
    /// <returns>The serialized token.</returns>
    internal static string Jwt(string subject, DateTime expires) =>
        new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
            claims: [new System.Security.Claims.Claim("sub", subject)],
            notBefore: expires.AddHours(-1),
            expires: expires));
}
