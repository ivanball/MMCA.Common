using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using MMCA.Common.API.SessionCookies;

namespace MMCA.Common.UI.Web.SameOriginProxy;

/// <summary>
/// The two same-origin endpoints the Blazor Server circuit uses through script while the proxy is
/// enabled (<see cref="HandoffTokenRefresher"/> and <see cref="HandoffSessionCookieSync"/>). Both trade
/// only <see cref="SessionHandoffProtector"/> ciphertext with the page, both are anonymous (they
/// authenticate through the session cookies or the handoff itself) and both require the proxy's CSRF
/// header.
/// </summary>
internal static class SessionHandoffEndpoints
{
    internal const string TokenHandoffPath = "/auth/session/handoff";
    internal const string CookieHandoffPath = "/auth/session-cookie/handoff";

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        // Validate-or-refresh from the cookies (a forced refresh on ?refresh=1), answered with a
        // protected access token for the circuit.
        endpoints.MapPost(TokenHandoffPath, async (
                HttpContext httpContext,
                ICookieSessionRefresher refresher,
                SessionHandoffProtector protector,
                IDataProtectionProvider dataProtectionProvider,
                [FromServices] TimeProvider timeProvider,
                CancellationToken cancellationToken) =>
            {
                if (!SameOriginApiProxyEndpoint.HasCsrfHeader(httpContext.Request))
                {
                    return Results.Json(new { error = "csrf_header_required" }, statusCode: StatusCodes.Status403Forbidden);
                }

                // A live view-as overlay (ADR-137) is what the page is viewing as, so the circuit holds
                // that token; it is never refreshed, and an expired one, or one that does not unprotect,
                // falls through to the session.
                if (ViewAsOverlayCookie.TryRead(httpContext.Request, dataProtectionProvider, timeProvider.GetUtcNow(), out var viewAsToken, out _))
                {
                    return Results.Json(new HandoffBody(protector.ProtectAccessToken(viewAsToken)));
                }

                // ?refresh=1 is the circuit renewing a token an API refused (a locked or revoked account,
                // a rotated key). The access cookie still holds that same unexpired token, so
                // validate-or-refresh would hand it straight back and the session would never end;
                // the circuit's API calls do not pass through the proxy's own forced refresh.
                var outcome = IsForcedRefresh(httpContext.Request)
                    ? await refresher.RefreshAsync(httpContext, cancellationToken).ConfigureAwait(false)
                    : await refresher.ValidateOrRefreshAsync(httpContext, cancellationToken).ConfigureAwait(false);

                return ToHandoffResult(httpContext, protector, outcome);
            })
            .ExcludeFromDescription()
            .AllowAnonymous()
            .DisableAntiforgery();

        // Seeds the HttpOnly cookies from a protected token pair the circuit minted after a sign-in.
        endpoints.MapPost(CookieHandoffPath, (
                HandoffBody body,
                HttpContext httpContext,
                SessionHandoffProtector protector,
                ISessionCookieStore cookieStore,
                IOptions<SessionCookieSettings> sessionCookieSettings) =>
            {
                if (!SameOriginApiProxyEndpoint.HasCsrfHeader(httpContext.Request))
                {
                    return Results.Json(new { error = "csrf_header_required" }, statusCode: StatusCodes.Status403Forbidden);
                }

                var pair = protector.UnprotectTokenPair(body.Handoff);
                if (pair is null)
                {
                    return Results.Json(new { error = "invalid_handoff" }, statusCode: StatusCodes.Status400BadRequest);
                }

                cookieStore.Write(httpContext, pair.Value.AccessToken, pair.Value.RefreshToken);

                // A new session replaces the one a view-as overlay (ADR-137) was taken under, as the
                // proxy's token-issuing responses do: left in place, the overlay would still win for
                // prerender, session/token and the token handoff, opening the new session on the
                // viewed account.
                if (ViewAsOverlayCookie.IsPresent(httpContext.Request))
                {
                    ViewAsOverlayCookie.Delete(httpContext, sessionCookieSettings.Value.SameSite);
                }

                return Results.NoContent();
            })
            .ExcludeFromDescription()
            .AllowAnonymous()
            .DisableAntiforgery();
    }

    /// <summary>The query flag the circuit sends when it renews a refused token: <c>?refresh=1</c>.</summary>
    internal const string ForceRefreshQueryKey = "refresh";

    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    private static bool IsForcedRefresh(HttpRequest request) =>
        string.Equals(request.Query[ForceRefreshQueryKey], "1", StringComparison.Ordinal);

    /// <summary>
    /// The handoff answer for a refresh outcome: the protected token, 503 with <c>Retry-After</c> when
    /// the identity endpoint could not decide (5xx, 429, timeout; the script throws on anything but 401,
    /// so the circuit keeps the session), and 401 only for a session that is over.
    /// </summary>
    private static IResult ToHandoffResult(HttpContext httpContext, SessionHandoffProtector protector, SessionRefreshOutcome outcome) =>
        outcome.Status switch
        {
            SessionRefreshStatus.Refreshed when outcome.Session is { } session =>
                Results.Json(new HandoffBody(protector.ProtectAccessToken(session.AccessToken))),
            SessionRefreshStatus.Unavailable => Unavailable(httpContext, outcome),
            SessionRefreshStatus.Refreshed or SessionRefreshStatus.Rejected or _ =>
                Results.Json(new { error = "no_session" }, statusCode: StatusCodes.Status401Unauthorized),
        };

    private static IResult Unavailable(HttpContext httpContext, SessionRefreshOutcome outcome)
    {
        var retryAfter = outcome.RetryAfter ?? DefaultRetryAfter;
        httpContext.Response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.Json(new { error = "session_refresh_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>The JSON body both endpoints exchange: <c>{ "handoff": "..." }</c>.</summary>
    internal sealed record HandoffBody(string? Handoff);
}
