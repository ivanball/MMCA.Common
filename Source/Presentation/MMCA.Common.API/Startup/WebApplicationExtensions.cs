using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using MMCA.Common.API.Startup.Endpoints;
using MMCA.Common.API.Startup.Pipeline;
using MMCA.Common.Shared.Globalization;

namespace MMCA.Common.API.Startup;

/// <summary>
/// Shared middleware pipeline configuration used by all downstream MMCA applications.
/// Ensures consistent middleware ordering across projects.
/// </summary>
public static class WebApplicationExtensions
{
    /// <summary>
    /// Key stored in <see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> before
    /// <see cref="ForwardedHeadersExtensions.UseForwardedHeaders(IApplicationBuilder, ForwardedHeadersOptions)"/>
    /// runs, holding the actual transport scheme rather than the forwarded one. Nothing in the
    /// framework reads it today: <see cref="OidcDiscoveryEndpointExtensions"/> derives
    /// <c>jwks_uri</c> from <c>Jwt:Issuer</c>, not from the request.
    /// </summary>
    internal const string PreForwardedSchemeKey = "PreForwardedScheme";

    /// <summary>
    /// Companion to <see cref="PreForwardedSchemeKey"/>. Stores the request Host header as
    /// the connection actually saw it, before <c>UseForwardedHeaders</c> rewrites Request.Host
    /// from <c>X-Forwarded-Host</c>. Aspire/DCP injects an <c>X-Forwarded-Host</c> pointing at
    /// the canonical launchSettings URL (e.g. <c>localhost:56003</c>) which is unreachable to
    /// internal callers (they reached the service via the Aspire-allocated DNS name). Like
    /// <see cref="PreForwardedSchemeKey"/>, it has no reader today: the OIDC discovery endpoint
    /// builds <c>jwks_uri</c> from <c>Jwt:Issuer</c>.
    /// </summary>
    internal const string PreForwardedHostKey = "PreForwardedHost";

    extension(WebApplication app)
    {
        /// <summary>
        /// Configures the standard MMCA middleware pipeline. The order is the contract and it is
        /// data, not prose: the steps are the defaults of
        /// <see cref="MiddlewarePipelineBuilder.CreateDefault"/>, named in application order by
        /// <see cref="MiddlewarePipelineStepNames"/> and frozen by the
        /// <c>MiddlewarePipelineOrderTestsBase</c> fitness function. Use the
        /// <c>UseCommonMiddlewarePipeline(Action&lt;MiddlewarePipelineBuilder&gt;)</c>
        /// overload to customize them.
        /// </summary>
        public WebApplication UseCommonMiddlewarePipeline() => ApplyPipeline(app, configure: null);

        /// <summary>
        /// Configures the standard MMCA middleware pipeline after letting the host adjust it: the
        /// default steps are seeded first, <paramref name="configure"/> may insert, replace, or
        /// remove steps by name, and the load-bearing adjacencies are re-checked before anything is
        /// applied (see <see cref="MiddlewarePipelineBuilder.Build"/>), so a misordered pipeline
        /// fails at startup instead of at the first misrouted request.
        /// </summary>
        /// <param name="configure">Adjusts the seeded default pipeline. Runs before any step is applied.</param>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
        /// <exception cref="InvalidOperationException">The customized pipeline violates an invariant.</exception>
        public WebApplication UseCommonMiddlewarePipeline(Action<MiddlewarePipelineBuilder> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            return ApplyPipeline(app, configure);
        }

        /// <summary>
        /// Adds <c>RequestLocalization</c> for the framework's supported cultures
        /// (<see cref="SupportedCultures"/>, ADR-027). Wired into <c>UseCommonMiddlewarePipeline</c>
        /// for REST/gRPC service hosts; Blazor UI hosts call this explicitly before <c>MapRazorComponents</c>
        /// so SSR prerender runs under the right culture. The default providers resolve culture from the
        /// query string, the ASP.NET culture cookie, then the <c>Accept-Language</c> header.
        /// </summary>
        public WebApplication UseCommonRequestLocalization()
        {
            List<string> supported = [.. SupportedCultures.All];

            // Pseudo-localization (ADR-027 §8): a Development-only locale that runtime-transforms every
            // resolved resource string to surface hard-coded strings, truncation, and concatenation.
            // Never offered outside Development, so the pseudo decorator stays inert in production.
            if (app.Environment.IsDevelopment())
            {
                supported.Add(SupportedCultures.PseudoLocale);
            }

            string[] supportedArray = [.. supported];
            var options = new RequestLocalizationOptions()
                .SetDefaultCulture(SupportedCultures.Default)
                .AddSupportedCultures(supportedArray)
                .AddSupportedUICultures(supportedArray);

            app.UseRequestLocalization(options);
            return app;
        }

        /// <summary>
        /// Maps the <c>GET /culture/set?culture={c}&amp;redirectUri={uri}</c> endpoint (ADR-027) that the
        /// culture switcher calls. It writes the standard ASP.NET culture cookie (non-HttpOnly so the WASM
        /// client can read it) and local-redirects back, forcing a full reload so SSR re-renders and the
        /// WASM runtime re-reads the cookie. Anonymous-accessible; only allowlisted cultures are honored,
        /// and a request another site started (<c>Sec-Fetch-Site: cross-site</c>) is redirected without
        /// writing the cookie. Map on Blazor UI hosts.
        /// </summary>
        public WebApplication MapCultureEndpoint() => app.MapCultureEndpoint(httpOnly: false);

        /// <summary>
        /// Maps the <c>GET /culture/set</c> endpoint exactly as <c>MapCultureEndpoint()</c> does, with
        /// control over the culture cookie's <c>HttpOnly</c> flag.
        /// </summary>
        /// <param name="httpOnly">
        /// Whether the culture cookie is <c>HttpOnly</c>. Pass <see langword="false"/> (the
        /// parameterless overload's value) on any host that serves a WebAssembly client, because the
        /// WASM runtime reads the cookie directly on startup
        /// (<c>MmcaCultureBootstrap.SetBrowserCultureAsync</c>). A Server-only host that never runs
        /// WASM can pass <see langword="true"/> to keep the cookie out of script reach.
        /// </param>
        public WebApplication MapCultureEndpoint(bool httpOnly)
        {
            // Permit the pseudo locale only in Development (ADR-027 §8); it is a developer diagnostic,
            // never a production culture.
            var allowPseudo = app.Environment.IsDevelopment();
            app.MapGet("/culture/set", (string culture, string? redirectUri, HttpContext context) =>
            {
                // A navigation another site started (Sec-Fetch-Site: cross-site) must not pin the
                // visitor's language for a year; the switch itself is same-origin. It still redirects,
                // so a cross-site link degrades to a plain visit instead of an error.
                if (!IsCrossSiteRequest(context.Request)
                    && (SupportedCultures.IsSupported(culture) || allowPseudo && SupportedCultures.IsPseudoLocale(culture)))
                {
#pragma warning disable S3330, S2092 // S3330: non-HttpOnly by default by design (ADR-027), the WASM client reads this cookie directly on startup (MmcaCultureBootstrap.SetBrowserCultureAsync); S2092: Secure is conditional, the SessionCookieJar.BuildOptions rule (always outside Development, and in Development whenever the request is HTTPS), so only a plain-HTTP Development host writes it without Secure
                    context.Response.Cookies.Append(
                        CookieRequestCultureProvider.DefaultCookieName,
                        CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)),
                        new CookieOptions
                        {
                            Path = "/",
                            Expires = DateTimeOffset.UtcNow.AddYears(1),
                            IsEssential = true,
                            HttpOnly = httpOnly,
                            Secure = !app.Environment.IsDevelopment() || context.Request.IsHttps,
                            SameSite = SameSiteMode.Lax,
                        });
#pragma warning restore S3330, S2092
                }

                // A non-local target falls back to the root instead of reaching LocalRedirect, whose
                // result throws at execution for anything that is not local (a 500 on an anonymous
                // endpoint).
                var target = IsLocalRedirectTarget(redirectUri) ? redirectUri! : "/";
                return Results.LocalRedirect(target);
            }).AllowAnonymous();

            return app;
        }
    }

    /// <summary>
    /// The rule <see cref="Results.LocalRedirect(string, bool, bool)"/> enforces, applied before it:
    /// a single leading slash, not followed by a second slash or a backslash (which browsers treat
    /// as protocol-relative), and no control character anywhere, the same rule LocalRedirect
    /// enforces when it executes (by then the culture cookie has already been written).
    /// </summary>
    /// <param name="url">The requested redirect target.</param>
    /// <returns><see langword="true"/> when <paramref name="url"/> is a local path.</returns>
    private static bool IsLocalRedirectTarget(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && url[0] == '/'
        && !(url.Length > 1 && (url[1] == '/' || url[1] == '\\'))
        && !url.Any(char.IsControl);

    /// <summary>
    /// Whether the browser marked the request as started by another site (a <c>Sec-Fetch-Site</c>
    /// header of <c>cross-site</c>). A request without the header (an older browser, a non-browser client) is not.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <returns><see langword="true"/> for a cross-site request.</returns>
    private static bool IsCrossSiteRequest(HttpRequest request) =>
        string.Equals(request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Seeds the default steps, lets the host adjust them, validates the load-bearing adjacencies,
    /// then applies every step in order. Both <c>UseCommonMiddlewarePipeline</c> overloads route
    /// through here, so the zero-argument path is exactly the validated default pipeline.
    /// </summary>
    private static WebApplication ApplyPipeline(WebApplication app, Action<MiddlewarePipelineBuilder>? configure)
    {
        var builder = MiddlewarePipelineBuilder.CreateDefault();
        configure?.Invoke(builder);

        foreach (var step in builder.Build())
        {
            step.Configure(app);
        }

        return app;
    }
}
