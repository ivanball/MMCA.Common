using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MMCA.Common.API.SessionCookies;

/// <summary>
/// Maps the session-cookie endpoints. <c>DELETE /auth/session-cookie</c> lets the browser clear the
/// HttpOnly auth cookies (and a view-as overlay with them) at logout; <c>/auth/session/token</c> (POST)
/// is the same-origin "validate-or-refresh" endpoint the browser polls to hydrate its in-memory claims, answered with a
/// claims-only <see cref="SessionClaimsToken"/>, never the credential. The server is the only writer of
/// the cookies (<see cref="ISessionCookieStore"/> and the server-side refresher): no endpoint takes a
/// token from the browser. The cookies are read by <see cref="CookieTokenReader"/> during SSR prerender
/// so <c>[Authorize]</c> pages opened in a new tab / on F5 don't redirect to /login.
/// </summary>
public static class SessionCookieEndpoints
{
    public const string AccessTokenCookieName = "mmca_auth_access";
    public const string RefreshTokenCookieName = "mmca_auth_refresh";

    /// <summary>
    /// The ASP.NET Core DataProtection purpose the <see cref="AccessTokenCookieName"/> cookie value is
    /// protected under. The server writes the cookie protected and unprotects it on every read; a value
    /// that does not unprotect reads as no access cookie. Public so a test host that seeds the cookie
    /// directly can protect its value with the host's own <c>IDataProtectionProvider</c>.
    /// </summary>
    public const string AccessTokenCookieProtectionPurpose = "MMCA.Common.API.SessionCookies.AccessTokenCookie";

    extension(IEndpointRouteBuilder endpoints)
    {
        public IEndpointRouteBuilder MapSessionCookieEndpoints()
        {
            ArgumentNullException.ThrowIfNull(endpoints);

            // The DELETE clears the cookie jar at logout, so it runs whether or not a session is still
            // valid and declares anonymity explicitly: under the default fallback authorization policy
            // (SEC-Common-16) an undeclared endpoint requires an authenticated caller. A cross-site
            // request is refused, so another site cannot sign the user out. A view-as overlay (ADR-137)
            // is expired with them: signing out ends the view too, so the next sign-in never opens on
            // the viewed account. Before the cookies go, the refresh session behind them is ended at the
            // identity endpoint (auth/session/end, best effort): a Server circuit signing out during a
            // view never holds the staff user's own access token, so this is the only place that session
            // can be revoked. A host without AddServerAuthSessionCookie keeps the cookie-only delete.
            endpoints.MapDelete("/auth/session-cookie", async (HttpContext httpContext, IWebHostEnvironment env, IOptions<SessionCookieSettings> settings) =>
            {
                if (IsCrossSite(httpContext.Request))
                {
                    return Forbidden(httpContext);
                }

                if (httpContext.RequestServices.GetService<ICookieSessionEnder>() is { } ender)
                {
                    await ender.EndAsync(httpContext).ConfigureAwait(false);
                }

                SessionCookieJar.Delete(httpContext, env, settings.Value.SameSite);
                if (ViewAsOverlayCookie.IsPresent(httpContext.Request))
                {
                    ViewAsOverlayCookie.Delete(httpContext, settings.Value.SameSite);
                }

                return Results.NoContent();
            })
            .ExcludeFromDescription()
            .AllowAnonymous()
            .DisableAntiforgery();

            // Same-origin validate-or-refresh. The browser calls this (credentials:'same-origin') to hydrate
            // its in-memory claims from the HttpOnly cookies; the refresh token never leaves the server.
            // 401 (JSON) when there is no valid session, 503 with Retry-After when the identity endpoint could
            // not decide (the client keeps the session on anything but a 401). AllowAnonymous (it authenticates via the cookies),
            // antiforgery disabled (no token cookie), CSRF-guarded by POST + the cookies' configured SameSite
            // (SessionCookieSettings.SameSite: Lax by default, Strict on the same-origin API proxy) + Sec-Fetch-Site.
            endpoints.MapPost("/auth/session/token", async (
                HttpContext httpContext,
                ICookieSessionRefresher refresher,
                IDataProtectionProvider dataProtectionProvider,
                [FromServices] TimeProvider timeProvider,
                CancellationToken cancellationToken) =>
            {
                if (IsCrossSite(httpContext.Request))
                {
                    return Forbidden(httpContext);
                }

                // A live view-as overlay (ADR-137, written only on a proxy host) is what the browser is
                // viewing as. It is answered without touching the staff user's session, and never
                // refreshed: an expired one, or one that does not unprotect, falls through to the session below.
                if (ViewAsOverlayCookie.TryRead(httpContext.Request, dataProtectionProvider, timeProvider.GetUtcNow(), out var viewAsToken, out var viewAsExpiry))
                {
                    return Results.Json(new SessionTokenResponse(SessionClaimsToken.Create(viewAsToken) ?? string.Empty, viewAsExpiry));
                }

                var outcome = await refresher.ValidateOrRefreshAsync(httpContext, cancellationToken).ConfigureAwait(false);
                if (outcome.Status == SessionRefreshStatus.Unavailable)
                {
                    return Unavailable(httpContext, outcome);
                }

                if (outcome.Session is not { } session)
                {
                    return Results.Json(new { error = "no_session" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                // The browser gets an unsigned copy of the claims, never the credential.
                return Results.Json(new SessionTokenResponse(
                    SessionClaimsToken.Create(session.AccessToken) ?? string.Empty,
                    session.AccessTokenExpiry));
            })
            .ExcludeFromDescription()
            .AllowAnonymous()
            .DisableAntiforgery();

            return endpoints;
        }
    }

    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    // The refresh is undecided, so the session may still be live: the browser keeps it on anything but a
    // 401 and asks again. The server handoff (MMCA.Common.UI.Web) answers the same status and body.
    private static IResult Unavailable(HttpContext httpContext, SessionRefreshOutcome outcome)
    {
        var retryAfter = outcome.RetryAfter ?? DefaultRetryAfter;
        httpContext.Response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.Json(new { error = "session_refresh_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // The refusal answers 403 as sent. A Blazor Web host re-executes a bodiless error status as its
    // /not-found page (UseStatusCodePagesWithReExecute), which turned the DELETE into a 302 to /login
    // (the fallback challenge) and the POST into a 400 (the component endpoint's antiforgery check).
    // The same-origin API proxy switches status pages off the same way.
    private static IResult Forbidden(HttpContext httpContext)
    {
        if (httpContext.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
        {
            statusCodePages.Enabled = false;
        }

        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    // Reject obvious cross-site requests (defense-in-depth alongside the cookies' configured SameSite,
    // which at its Lax default, or Strict, already blocks cross-site cookie attachment on a POST or
    // DELETE). An absent header is allowed (older browsers).
    private static bool IsCrossSite(HttpRequest request) =>
        request.Headers.TryGetValue("Sec-Fetch-Site", out var site) &&
        string.Equals(site.ToString(), "cross-site", StringComparison.OrdinalIgnoreCase);
}
