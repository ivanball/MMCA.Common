using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace MMCA.Common.API.SessionCookies;

/// <summary>
/// Reads the auth JWT and refresh token from the request cookies the server wrote
/// (<see cref="ISessionCookieStore"/> and the server-side refresher). Used during SSR prerender, when
/// JS interop (localStorage) is unreachable, by the session-cookie authentication handler and the
/// server-side token storage.
/// </summary>
/// <param name="httpContextAccessor">Supplies the current request.</param>
/// <param name="dataProtectionProvider">
/// Unprotects the access-token cookie and the view-as overlay cookie, which the server writes
/// protected with ASP.NET Core DataProtection; a value that does not unprotect reads as no cookie.
/// </param>
/// <param name="timeProvider">The clock a view-as overlay's expiry is judged against.</param>
public sealed class CookieTokenReader(
    IHttpContextAccessor httpContextAccessor,
    IDataProtectionProvider dataProtectionProvider,
    TimeProvider timeProvider)
{
    /// <summary>
    /// <see cref="HttpContext.Items"/> key under which <see cref="CookieSessionRefresher"/> stashes a
    /// freshly-refreshed access token for the current request, so SSR authentication uses the new token
    /// rather than the still-expired one in the request cookie.
    /// </summary>
    internal const string FreshAccessTokenItemKey = "mmca.fresh-access-token";

    private readonly IDataProtectionProvider _dataProtectionProvider = dataProtectionProvider;
    private readonly IDataProtector _accessTokenProtector = SessionCookieJar.CreateAccessTokenProtector(dataProtectionProvider);

    /// <summary>
    /// Returns the access token the current request renders as: a live view-as overlay's token first
    /// (<see cref="ViewAsOverlayCookie"/>, ADR-137), else a token the refresher just minted, else the
    /// unprotected session access cookie.
    /// </summary>
    /// <returns>The access token, or <see langword="null"/>.</returns>
    public string? ReadAccessToken()
    {
        var context = httpContextAccessor.HttpContext;
        if (context is null)
        {
            return null;
        }

        if (ViewAsOverlayCookie.TryRead(context.Request, _dataProtectionProvider, timeProvider.GetUtcNow(), out var viewAsToken, out _))
        {
            return viewAsToken;
        }

        if (context.Items.TryGetValue(FreshAccessTokenItemKey, out var fresh) &&
            fresh is string freshToken && !string.IsNullOrWhiteSpace(freshToken))
        {
            return freshToken;
        }

        return SessionCookieJar.ReadAccessToken(context.Request, _accessTokenProtector);
    }

    /// <summary>Returns the refresh token from its cookie (stored as issued, not protected).</summary>
    /// <returns>The refresh token, or <see langword="null"/>.</returns>
    public string? ReadRefreshToken() =>
        httpContextAccessor.HttpContext?.Request.Cookies[SessionCookieEndpoints.RefreshTokenCookieName];
}
