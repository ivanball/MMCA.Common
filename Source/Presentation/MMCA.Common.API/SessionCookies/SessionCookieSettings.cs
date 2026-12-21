using Microsoft.AspNetCore.Http;

namespace MMCA.Common.API.SessionCookies;

/// <summary>
/// Host-level knobs for the HttpOnly session cookies written by the server-side refresher and
/// <see cref="ISessionCookieStore"/> (and cleared by <see cref="SessionCookieEndpoints"/> and <see cref="ISessionCookieStore"/>). Not bound from configuration: the
/// defaults reproduce the cookie behavior every host has always had, and the one feature that changes
/// them (the same-origin API proxy in MMCA.Common.UI.Web) sets them in code when a host opts in.
/// </summary>
public sealed class SessionCookieSettings
{
    /// <summary>
    /// The name of the HTTP client the server-side refresher and the session ender call the identity
    /// endpoint through (registered by <c>AddServerAuthSessionCookie</c>). A host names it to configure
    /// that client further, for example
    /// <c>services.AddHttpClient(SessionCookieSettings.RefreshClientName).ConfigurePrimaryHttpMessageHandler(...)</c>
    /// for its primary handler, a proxy or a timeout, instead of copying the literal.
    /// </summary>
    public const string RefreshClientName = "SessionCookieRefreshClient";

    /// <summary>
    /// Gets or sets the <c>SameSite</c> attribute of both session cookies. Defaults to
    /// <see cref="SameSiteMode.Lax"/>; the same-origin API proxy raises it to
    /// <see cref="SameSiteMode.Strict"/> because the cookie then authenticates data calls, not only
    /// server-side rendering.
    /// </summary>
    public SameSiteMode SameSite { get; set; } = SameSiteMode.Lax;

    /// <summary>
    /// Gets or sets the <c>Max-Age</c> of both session cookies. <see langword="null"/> (the default)
    /// derives it from <c>Jwt:RefreshTokenExpirationDays</c> when that section is bound in this host,
    /// and otherwise uses 7 days, so a cookie neither outlives nor undershoots the refresh token it
    /// carries. A UI host that does not bind <c>Jwt</c> and runs a non-default refresh lifetime sets
    /// it here.
    /// </summary>
    public TimeSpan? Lifetime { get; set; }

    /// <summary>
    /// Gets or sets how long one server-side refresh call to the identity endpoint may take before it
    /// is abandoned and answered as unavailable (the cookies are kept, the next navigation retries).
    /// Defaults to 10 seconds. The call runs under a lock stripe shared with other users' refreshes, so
    /// without its own bound a hung identity call would hold that stripe for as long as the HTTP
    /// client's resilience pipeline allows (up to 90 seconds under the service defaults).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public TimeSpan RefreshTimeout
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            field = value;
        }
    } = TimeSpan.FromSeconds(10);
}
