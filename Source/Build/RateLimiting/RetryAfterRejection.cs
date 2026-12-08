using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.RateLimiting;

/// <summary>
/// The <c>OnRejected</c> wrapper every MMCA rate limiter installs, so each 429 carries a
/// <c>Retry-After</c> header whenever the rejecting lease has a <see cref="MetadataName.RetryAfter"/>
/// hint, and a refused top-level navigation to an external sign-in route lands on the login page
/// instead of the browser's bodiless error page.
/// </summary>
/// <remarks>
/// One source file, compiled as an internal type into the four packages that register a limiter
/// (<c>MMCA.Common.API</c>, <c>MMCA.Common.Aspire</c>, <c>MMCA.Common.UI.Web</c> and
/// <c>MMCA.Common.Gateway</c>) through a <c>Compile Include ... Link</c>. <see cref="Format"/> is a copy of
/// <c>MMCA.Common.Shared.Resilience.RetryAfterHeader.Format</c>, because the Gateway package references no
/// MMCA project; a test pins the two together so they cannot drift.
/// </remarks>
internal static class RetryAfterRejection
{
    /// <summary>
    /// The code a throttled external sign-in carries to the login page (<c>/login?error=oauth_throttled</c>),
    /// which shows it as a localized alert.
    /// </summary>
    internal const string OAuthThrottledErrorCode = "oauth_throttled";

    /// <summary>
    /// The configuration key naming the web UI's base URL (the same key <c>OAuthControllerBase</c> reads
    /// for its own error redirects). Absent, the redirect is relative to the host that refused, which is
    /// right whenever the UI and the refusing host share an origin (a same-origin proxy or the Gateway).
    /// </summary>
    internal const string UIBaseUrlConfigKey = "OAuth:UIBaseUrl";

    private const string OAuthPathSegment = "/auth/oauth";
    /// <summary>
    /// Formats a lease's retry-after hint as a <c>Retry-After</c> value: whole seconds, rounded up so a
    /// client never retries before the window has moved on, and never negative.
    /// </summary>
    /// <param name="retryAfter">The lease's retry-after hint.</param>
    /// <returns>The header value, in whole seconds.</returns>
    internal static string Format(TimeSpan retryAfter)
    {
        var seconds = Math.Max(0d, Math.Ceiling(retryAfter.TotalSeconds));
        return ((long)seconds).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Wraps a rate limiter's <c>OnRejected</c> callback so every 429 carries a <c>Retry-After</c>
    /// header, in whole seconds rounded up, whenever the rejecting lease has a
    /// <see cref="MetadataName.RetryAfter"/> hint (the fixed-window limiters do; a concurrency rejection
    /// does not, and sends no header). A callback configured before this registration still runs, after
    /// the header is written, so it can read or override it.
    /// </summary>
    /// <param name="previous">The callback already configured, if any.</param>
    /// <returns>The callback to assign to <c>RateLimiterOptions.OnRejected</c>.</returns>
    internal static Func<OnRejectedContext, CancellationToken, ValueTask> WithRetryAfterHeader(
        Func<OnRejectedContext, CancellationToken, ValueTask>? previous) =>
        (context, cancellationToken) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            {
                context.HttpContext.Response.Headers.RetryAfter = Format(retryAfter);
            }

            // A refused challenge or callback the browser opened as a page would otherwise show its raw
            // "HTTP ERROR 429" with no message and no way back. Fetches and every other path keep the 429.
            if (IsTopLevelOAuthNavigation(context.HttpContext.Request))
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                context.HttpContext.Response.Redirect(ThrottledLoginUrl(context.HttpContext));
            }

            return previous?.Invoke(context, cancellationToken) ?? ValueTask.CompletedTask;
        };

    /// <summary>
    /// Whether <paramref name="request"/> is a browser's top-level page navigation to an external sign-in
    /// route (<c>/auth/oauth/...</c>, also behind a path prefix such as a same-origin <c>/api</c>). The
    /// Fetch Metadata headers decide when present (<c>Sec-Fetch-Dest: document</c>, else
    /// <c>Sec-Fetch-Mode: navigate</c>); a browser that sends neither is judged by an <c>Accept</c> that
    /// asks for HTML.
    /// </summary>
    /// <param name="request">The refused request.</param>
    /// <returns><see langword="true"/> for a top-level navigation to an external sign-in route.</returns>
    internal static bool IsTopLevelOAuthNavigation(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) || !IsOAuthPath(request.PathBase.Add(request.Path).Value))
        {
            return false;
        }

        var destination = request.Headers["Sec-Fetch-Dest"].ToString();
        if (destination.Length > 0)
        {
            return string.Equals(destination, "document", StringComparison.OrdinalIgnoreCase);
        }

        var mode = request.Headers["Sec-Fetch-Mode"].ToString();
        if (mode.Length > 0)
        {
            return string.Equals(mode, "navigate", StringComparison.OrdinalIgnoreCase);
        }

        return request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOAuthPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var index = path.IndexOf(OAuthPathSegment, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var end = index + OAuthPathSegment.Length;
        return end == path.Length || path[end] == '/';
    }

    private static string ThrottledLoginUrl(HttpContext httpContext)
    {
        var uiBaseUrl = httpContext.RequestServices?.GetService<IConfiguration>()?[UIBaseUrlConfigKey]?.TrimEnd('/') ?? string.Empty;
        return $"{uiBaseUrl}/login?error={OAuthThrottledErrorCode}";
    }
}
