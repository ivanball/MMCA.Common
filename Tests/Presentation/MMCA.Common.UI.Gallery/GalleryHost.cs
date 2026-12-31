using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using MMCA.Common.Shared.Globalization;
using MMCA.Common.UI;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Gallery.Components;
using MMCA.Common.UI.Gallery.Pages;
using MMCA.Common.UI.Gallery.Stubs;
using MMCA.Common.UI.Services.Administration;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Auth.TwoFactor;
using MMCA.Common.UI.Services.Notifications;
using MMCA.Common.UI.TwoFactor;
using MMCA.Common.UI.Web.Pwa;
using MudBlazor.Services;

namespace MMCA.Common.UI.Gallery;

/// <summary>
/// Builds the backend-less Blazor gallery host, so a real-browser axe accessibility scan can run
/// against the shared UI inside <c>MMCA.Common</c>'s own CI.
/// <para>
/// It serves every routable page of the <c>MMCA.Common.UI</c> assembly (added as an extra assembly):
/// the auth pages (<c>/login</c>, <c>/register</c>, <c>/forgot-password</c>, <c>/reset-password</c> and
/// the rest), <c>/profile/sessions</c>, the guarded notification pages (<c>/notifications</c>,
/// <c>/notifications/inbox</c>, <c>/notifications/send</c>, behind <c>Gallery:NotificationUI</c>) and
/// the two-factor account page (<c>/profile/two-factor</c>, behind <c>Gallery:TwoFactorUI</c>). Its own
/// pages add the primitives showcase (<c>/components</c>), the grid galleries (<c>/grid</c>,
/// <c>/grid/paged</c>) and the administration hosts (<c>/admin/users</c>,
/// <c>/admin/roles</c>, <c>/admin/roles/{role}</c>).
/// </para>
/// <para>
/// The consumer extension points are stubs (no-op auth, canned notification, two-factor, role and
/// email-confirmation services, null token storage). Authentication is a fake scheme that signs a
/// request in only when it carries the <c>gallery_auth=1</c> cookie, and the authentication state
/// provider mirrors that request user, so a scan is anonymous unless it sets the cookie.
/// </para>
/// </summary>
public static class GalleryHost
{
    /// <summary>
    /// Builds (but does not start) the configured gallery <see cref="WebApplication"/>. Callers either
    /// <c>RunAsync()</c> it (the <c>dotnet run</c> entry point) or <c>StartAsync()</c> it on an ephemeral
    /// port from the E2E collection fixture.
    /// </summary>
    public static WebApplication BuildApp(string[] args)
    {
        // No null-forgiving operator here: CI's nullable analysis treats AssemblyName.Name as non-null
        // and flags `!` as an unnecessary suppression (IDE0370). The value is only ever interpolated
        // into a manifest filename below, which is null-safe regardless.
        var galleryAssemblyName = typeof(GalleryHost).Assembly.GetName().Name;
        var baseDir = AppContext.BaseDirectory;

        var builder = WebApplication.CreateBuilder(args);

        // Static web assets (the RCL _content/* CSS+JS and _framework/blazor.web.js) are resolved from
        // the *entry* assembly's manifests and are auto-loaded only in Development. When the E2E suite
        // self-hosts the gallery in-process the entry assembly is the test host and the environment is
        // Production, so neither default holds. Point the loader explicitly at the gallery's runtime
        // manifest (copied next to the gallery DLL) and force it on. Without this the auth pages render
        // unstyled and never become interactive, so axe's contrast checks are meaningless and the page
        // never signals Blazor readiness.
        builder.WebHost.UseSetting(
            WebHostDefaults.StaticWebAssetsKey,
            Path.Combine(baseDir, $"{galleryAssemblyName}.staticwebassets.runtime.json"));
        builder.WebHost.UseStaticWebAssets();

        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents();

        builder.Services.AddMudServices();

        // Stub the consumer extension points BEFORE AddUIShared so its TryAdd* registrations defer to these.
        // The gallery never performs real auth or token I/O. The auth pages render in their
        // signed-out state so axe scans the anonymous markup; the [Authorize]-guarded notification
        // pages (rubric §25) are scanned signed-in via the cookie-toggled fake scheme below.
        builder.Services.AddScoped<IAuthUIService, NoOpAuthUIService>();
        builder.Services.AddScoped<ITokenStorageService, NullTokenStorageService>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<AuthenticationStateProvider, GalleryAuthenticationStateProvider>();

        // The notification pages carry a real [Authorize], which MapRazorComponents surfaces as
        // endpoint metadata, so the host needs a genuine authentication scheme and the full
        // authorization stack. GalleryFakeAuthenticationHandler authenticates only requests carrying
        // the gallery_auth=1 cookie (the notification E2E scans); everything else stays anonymous.
        builder.Services
            .AddAuthentication(GalleryFakeAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, GalleryFakeAuthenticationHandler>(
                GalleryFakeAuthenticationHandler.SchemeName, configureOptions: null);
        builder.Services.AddAuthorization();

        // Canned notification extension points so NotificationBell and the notification pages
        // (/notifications, /notifications/inbox, /notifications/send — discovered from the
        // MMCA.Common.UI assembly) render populated markup for the render/axe E2E scan.
        builder.Services.AddScoped<NotificationState>();
        builder.Services.AddScoped<INotificationInboxUIService, StubNotificationInboxUIService>();
        builder.Services.AddScoped<IPushNotificationUIService, StubPushNotificationUIService>();

        // The send page injects the scope provider to caption its auto-applied target. The gallery is
        // unscoped, so the null provider is the right stand-in: it keeps the page rendering and the
        // caption absent, which is exactly the framework-default look the scan should measure.
        builder.Services.AddScoped<INotificationScopeProvider, NullNotificationScopeProvider>();

        // The router serves the notification pages only in a host that registered the notification UI
        // module (a host without it answers them with the not-found page), so the gallery registers it
        // like AddNotificationUI() does, over the canned services above. Its listener's hub connection
        // to the invalid API endpoint fails, is logged and is retried in the background, which no scan
        // observes. Gallery:NotificationUI=false leaves the module out, for the not-found routing test.
        if (builder.Configuration.GetValue("Gallery:NotificationUI", defaultValue: true))
        {
            builder.Services.AddScoped<NotificationHubService>();
            builder.Services.AddSingleton<IUIModule, MMCA.Common.UI.Notifications.NotificationUIModule>();
        }

        // The resend prompt on /login and /register (sign-in refused as unconfirmed, registration behind
        // the email gate) asks for a fresh confirmation link; the stub accepts it so the prompt reaches
        // its sent state. Registered before AddUIShared, whose TryAdd defers to it.
        builder.Services.AddScoped<IEmailConfirmationUIService, StubEmailConfirmationUIService>();

        // The two-factor account page (/profile/two-factor) is routable only in a host that called
        // AddTwoFactorUI(), so the gallery calls it over a canned client that walks every state by clicks
        // (off -> set up -> recovery codes -> on). Gallery:TwoFactorUI=false leaves the module out, for
        // the not-found routing test. The page carries a real policy, so it is scanned signed in through
        // the gallery_auth cookie like the notification pages.
        if (builder.Configuration.GetValue("Gallery:TwoFactorUI", defaultValue: true))
        {
            builder.Services.AddScoped<ITwoFactorUIService, StubTwoFactorUIService>();
            builder.Services.AddTwoFactorUI();
        }

        // Canned role administration (ADR-116) so the gallery's /admin/roles and /admin/roles/{role}
        // hosts render the shared RoleAdminList and RoleAdminEdit components populated for the scan.
        builder.Services.AddScoped<IRoleAdminUIService, StubRoleAdminUIService>();

        // The account roster at /admin/users reads canned rows; only its row actions would call the API,
        // and no test uses them.
        builder.Services.AddUserAdministrationUI<GalleryAccount>();

        // One empty UI module whose Assembly is the gallery, so the shared Router (Routes.razor)
        // discovers the gallery's own /components page alongside the real Login/Register pages, and
        // contributes a few nav links so the host is browsable when run interactively.
        builder.Services.AddSingleton<IUIModule, GalleryUIModule>();

        // Registers ApiSettings/LayoutSettings binding, the "APIClient" HttpClient, and the remaining
        // shared UI services. The in-memory Api:ApiEndpoint (appsettings.json) satisfies validation.
        // The client is never actually invoked because IAuthUIService is stubbed.
        builder.Services.AddUIShared(builder.Configuration);

        var app = builder.Build();

        // Request localization mirrors the real hosts' allowlist (ADR-027) and additionally enables the
        // qps-Ploc pseudo-locale UNCONDITIONALLY: this host is unpackaged test infrastructure (never
        // deployed), and the pseudo pass here is a required CI gate (PseudoLocalizationE2ETests, the
        // rubric §27 resource-round-trip + text-expansion evidence). Do not copy this into a real host.
        // Production keeps qps-Ploc Development-only via UseCommonRequestLocalization.
        string[] galleryCultures = [.. SupportedCultures.All, SupportedCultures.PseudoLocale];
        app.UseRequestLocalization(options => options
            .SetDefaultCulture(SupportedCultures.Default)
            .AddSupportedCultures(galleryCultures)
            .AddSupportedUICultures(galleryCultures));

        // The fake scheme + authorization middleware enforce the notification pages' [Authorize]
        // endpoint metadata (WebApplication inserts UseRouting ahead of these automatically).
        app.UseAuthentication();
        app.UseAuthorization();

        // Razor Component endpoints carry anti-forgery metadata — the middleware must be present even
        // though the gallery's interactive forms never POST over HTTP.
        app.UseAntiforgery();

        // MapStaticAssets likewise defaults the endpoints manifest filename to the entry assembly, so
        // resolve the gallery's own manifest explicitly for the same in-process self-host reason.
        app.MapStaticAssets(
            Path.Combine(baseDir, $"{galleryAssemblyName}.staticwebassets.endpoints.json"));

        app.MapGet("/health", () => Results.Ok("Healthy"));

        // The installable-web-app worker every consumer host maps (pwa-register.js in App.razor).
        app.MapCommonServiceWorker();

        // The real Login/Register/Home pages live in the MMCA.Common.UI assembly; the gallery's own
        // pages (e.g. /components) come from App's assembly automatically.
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode()
            .AddAdditionalAssemblies(typeof(MMCA.Common.UI._Imports).Assembly);

        return app;
    }
}
