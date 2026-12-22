using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace MMCA.Common.API.SessionCookies;

/// <summary>What the session token endpoint answers while a refresh cannot be decided (the server handoff answers the same).</summary>
internal static class SessionRefreshResults
{
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 503 with <c>Retry-After</c> for a <see cref="SessionRefreshStatus.Unavailable"/> outcome: the
    /// session may still be live, so the caller must keep it and ask again, where a 401 would end it.
    /// </summary>
    /// <param name="httpContext">The request being answered.</param>
    /// <param name="outcome">The outcome, whose own <c>Retry-After</c> hint wins over the default.</param>
    /// <returns>The JSON 503.</returns>
    public static IResult Unavailable(HttpContext httpContext, SessionRefreshOutcome outcome)
    {
        var retryAfter = outcome.RetryAfter ?? DefaultRetryAfter;
        httpContext.Response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.Json(new { error = "session_refresh_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
