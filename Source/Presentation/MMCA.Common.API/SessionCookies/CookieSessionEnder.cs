using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.API.SessionCookies;

/// <summary>
/// Ends the refresh session behind a browser's refresh cookie when the browser deletes its session
/// cookies at sign-out (<c>DELETE /auth/session-cookie</c>). The Blazor web head holds the HttpOnly
/// refresh cookie but not the session store, so it posts the token server-to-server to the identity
/// endpoint's anonymous <c>auth/session/end</c>, through the same client the cookie refresher uses.
/// Registered by <c>AddServerAuthSessionCookie</c>; a host without it keeps the cookie-only delete.
/// </summary>
internal interface ICookieSessionEnder
{
    /// <summary>
    /// Best effort: posts the request's refresh cookie to <c>auth/session/end</c> within
    /// <see cref="CookieSessionEnder.Timeout"/>. Never throws for a transport failure, a timeout or a
    /// non-success answer; each is logged, because the sign-out goes ahead whatever the identity
    /// endpoint said.
    /// </summary>
    /// <param name="context">The sign-out request, whose refresh cookie is read.</param>
    /// <returns>A task that completes once the call finished or was abandoned.</returns>
    Task EndAsync(HttpContext context);
}

/// <summary>The <see cref="ICookieSessionEnder"/> over the refresher's named HTTP client.</summary>
internal sealed partial class CookieSessionEnder(
    IHttpClientFactory httpClientFactory,
    ILogger<CookieSessionEnder> logger) : ICookieSessionEnder
{
    /// <summary>The path of the identity endpoint's token-only sign-out, relative to the gateway root.</summary>
    internal const string EndSessionPath = "auth/session/end";

    /// <summary>The access-token value sent with <see cref="EndSessionPath"/>, which ignores it.</summary>
    internal const string AccessTokenPlaceholder = "none";

    /// <summary>
    /// How long the sign-out waits for the identity endpoint. Short: the browser is waiting on the
    /// cookie delete, and a slow identity service must not hold it.
    /// </summary>
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    public async Task EndAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var refreshToken = context.Request.Cookies[SessionCookieEndpoints.RefreshTokenCookieName];
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return;
        }

        // Not the request's token: the browser leaving mid-request must not cancel the revoke.
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            var client = httpClientFactory.CreateClient(CookieSessionRefresher.RefreshClientName);

            // The endpoint reads only the refresh token; the access-token slot of the shared request
            // shape carries a placeholder so the body stays valid whether or not an access cookie exists.
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(EndSessionPath, UriKind.Relative))
            {
                Content = JsonContent.Create(new RefreshTokenRequest(AccessTokenPlaceholder, refreshToken)),
            };
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogEndRefused(logger, (int)response.StatusCode);
            }
        }
#pragma warning disable CA1031 // Do not catch general exception types: the revoke is best-effort and the sign-out must go ahead
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogEndFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session end call answered {StatusCode}; the session cookies are deleted anyway")]
    private static partial void LogEndRefused(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session end call failed; the session cookies are deleted anyway and the session lapses at its expiry")]
    private static partial void LogEndFailed(ILogger logger, Exception exception);
}
