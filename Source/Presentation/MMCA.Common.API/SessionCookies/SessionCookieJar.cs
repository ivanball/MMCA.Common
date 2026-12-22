using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.API.SessionCookies;

/// <summary>
/// Single place that writes, reads and clears the HttpOnly auth cookies, so the endpoints, the
/// server-side refresher, and the SSR middleware all use identical cookie options.
/// </summary>
/// <remarks>
/// The server is the only writer of these cookies. The access-token cookie carries the token
/// protected with ASP.NET Core DataProtection (<see cref="SessionCookieEndpoints.AccessTokenCookieProtectionPurpose"/>), so a
/// browser cannot plant a self-made token in it: the claims-reading session-cookie handler never
/// validates the JWT signature, and an unprotect failure reads as no access cookie at all (the
/// refresh cookie then re-issues one). The refresh cookie stays as issued: it is opaque and the
/// identity endpoint validates it server-side on every exchange.
/// </remarks>
internal static class SessionCookieJar
{
    // The refresh-token lifetime's default (JwtSettings.RefreshTokenExpirationDays), used when the
    // host configures neither the cookie lifetime nor the Jwt section.
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(7);

    /// <summary>Creates the protector for the access-token cookie.</summary>
    /// <param name="provider">The host's DataProtection provider.</param>
    /// <returns>The protector under <see cref="SessionCookieEndpoints.AccessTokenCookieProtectionPurpose"/>.</returns>
    internal static IDataProtector CreateAccessTokenProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.CreateProtector(SessionCookieEndpoints.AccessTokenCookieProtectionPurpose);
    }

    internal static void Append(HttpContext context, IDataProtector accessTokenProtector, string accessToken, string refreshToken, IWebHostEnvironment environment) =>
        Append(context, accessTokenProtector, accessToken, refreshToken, environment, SameSiteMode.Lax);

    internal static void Append(HttpContext context, IDataProtector accessTokenProtector, string accessToken, string refreshToken, IWebHostEnvironment environment, SameSiteMode sameSite)
    {
        var options = BuildOptions(context, environment, ResolveLifetime(context), sameSite);
        context.Response.Cookies.Append(SessionCookieEndpoints.AccessTokenCookieName, accessTokenProtector.Protect(accessToken), options);
        context.Response.Cookies.Append(SessionCookieEndpoints.RefreshTokenCookieName, refreshToken, options);
    }

    /// <summary>
    /// Reads the access token from the request's access-token cookie, unprotecting it. A missing
    /// cookie, or one that does not unprotect (written by anyone but this server, under a revoked or
    /// missing key, or tampered with), reads as no access cookie: <see langword="null"/>, never an exception.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="accessTokenProtector">The protector from <see cref="CreateAccessTokenProtector"/>.</param>
    /// <returns>The access token, or <see langword="null"/>.</returns>
    internal static string? ReadAccessToken(HttpRequest request, IDataProtector accessTokenProtector)
    {
        var value = request.Cookies[SessionCookieEndpoints.AccessTokenCookieName];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return accessTokenProtector.Unprotect(value);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The cookies' <c>Max-Age</c>: <see cref="SessionCookieSettings.Lifetime"/> when the host set
    /// it, else the configured refresh-token lifetime, else 7 days. A cookie must not outlive the
    /// credential it carries, and one that expires first signs the user out early.
    /// </summary>
    internal static TimeSpan ResolveLifetime(HttpContext context)
    {
        // RequestServices is declared non-nullable but is null on a bare DefaultHttpContext.
        IServiceProvider? services = context.RequestServices;

        if (services?.GetService<IOptions<SessionCookieSettings>>()?.Value.Lifetime is { } configured)
        {
            return configured;
        }

        return services?.GetService<IOptions<JwtSettings>>()?.Value is { RefreshTokenExpirationDays: > 0 } jwt
            ? TimeSpan.FromDays(jwt.RefreshTokenExpirationDays)
            : DefaultLifetime;
    }

    internal static void Delete(HttpContext context, IWebHostEnvironment environment) =>
        Delete(context, environment, SameSiteMode.Lax);

    internal static void Delete(HttpContext context, IWebHostEnvironment environment, SameSiteMode sameSite)
    {
        var options = BuildOptions(context, environment, TimeSpan.Zero, sameSite);
        context.Response.Cookies.Delete(SessionCookieEndpoints.AccessTokenCookieName, options);
        context.Response.Cookies.Delete(SessionCookieEndpoints.RefreshTokenCookieName, options);
    }

    // Secure outside Development whatever the request scheme: production sits behind a TLS-terminating
    // ingress (Azure Container Apps), where Request.IsHttps is true only once the forwarded-headers step
    // has applied X-Forwarded-Proto, so the flag does not depend on it. In Development the request
    // decides, so the local HTTPS stack gets TLS-only cookies and only a plain-http Development request
    // (any host name) goes without the flag.
#pragma warning disable S2092 // Secure is false only for a Development request that arrived over plain http (http://localhost dev still works); it is true for every non-Development environment and for every HTTPS request
    private static CookieOptions BuildOptions(HttpContext context, IWebHostEnvironment environment, TimeSpan lifetime, SameSiteMode sameSite) => new()
    {
        HttpOnly = true,
        Secure = !environment.IsDevelopment() || context.Request.IsHttps,
        SameSite = sameSite,
        Path = "/",
        MaxAge = lifetime > TimeSpan.Zero ? lifetime : null,
    };
#pragma warning restore S2092
}
