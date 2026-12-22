using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using MMCA.Common.DependencyInjection;
using MMCA.Common.Shared.Globalization;
using MMCA.Common.Shared.Notifications;
using MMCA.Common.Shared.Resilience;
using MMCA.Common.UI.Authorization;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Globalization;
using MMCA.Common.UI.Notifications;
using MMCA.Common.UI.Services;
using MMCA.Common.UI.Services.Administration;
using MMCA.Common.UI.Services.Auditing;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Services.Auth.Transitions;
using MMCA.Common.UI.Services.Capabilities;
using MMCA.Common.UI.Services.Culture;
using MMCA.Common.UI.Services.Legal;
using MMCA.Common.UI.Services.Navigation;
using MMCA.Common.UI.Services.Offline;
using MMCA.Common.UI.Services.Preferences;
using MMCA.Common.UI.Theme;
using MMCA.Common.UI.TwoFactor;
using MudBlazor.Services;

namespace MMCA.Common.UI;

/// <summary>
/// Registers services shared across all UI hosts (Blazor Server, WebAssembly, MAUI).
/// Uses C# extension members to add <c>AddUIShared</c> directly to <see cref="IServiceCollection"/>.
/// </summary>
public static class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers shared UI infrastructure: API settings, named <c>"APIClient"</c> HttpClient with
        /// JWT auth handler, authentication service, and the shared options, facades and state services.
        /// </summary>
        public IServiceCollection AddUIShared(IConfiguration configuration)
        {
            // The supported culture list (ADR-027), read on this head too: the culture switcher and the
            // startup bootstrap iterate it. A WebAssembly client reads its own wwwroot appsettings.
            SupportedCultures.Configure(
                configuration.GetSection(SupportedCultures.ConfigurationKey).GetChildren().Select(static c => c.Value));

            // Bind and validate API settings at startup to fail fast on missing configuration. The
            // data annotations are checked by the source-generated ApiSettingsValidator, which needs
            // no reflection and no Options.DataAnnotations package on a WebAssembly client.
            services.AddOptions<ApiSettings>()
                .Bind(configuration.GetSection(ApiSettings.SectionName))
                .ValidateOnStart();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ApiSettings>, ApiSettingsValidator>());

            // Bind layout settings (footer text, etc.) — optional, defaults to empty values
            services.AddOptions<LayoutSettings>()
                .Bind(configuration.GetSection(LayoutSettings.SectionName));

            // Legal document links (footer, registration checkbox, terms dialog). Optional: an absent
            // section leaves every URL empty, which renders none of them.
            services.AddOptions<LegalSettings>()
                .Bind(configuration.GetSection(LegalSettings.SectionName));

            // Optional blocks of the shared register page. Optional: an absent section keeps every
            // block the page has always offered.
            services.AddOptions<RegistrationSettings>()
                .Bind(configuration.GetSection(RegistrationSettings.SectionName));

            // Optional actions of the shared sign-in pages (sign-in links, ADR-116). Optional: an absent
            // section offers nothing new.
            services.AddOptions<SignInSettings>()
                .Bind(configuration.GetSection(SignInSettings.SectionName));

            // Optional: an absent section leaves the compiled-in defaults.
            services.AddOptions<NotificationBellOptions>()
                .Bind(configuration.GetSection(NotificationBellOptions.SectionName));

            // The clock the notification bell and the stale-toast sweep measure against. TryAdd, because
            // a host that already registered one (AddInfrastructure does) keeps it, and a test
            // substitutes a FakeTimeProvider.
            services.TryAddSingleton(TimeProvider.System);

            // The notification pages' authorization policies: [Authorize] semantics (plus
            // notifications:manage for the history and compose pages), except that a host without the
            // notification UI (no AddNotificationUI) lets the request reach the router, which answers
            // 404 instead of the sign-in challenge or Access Denied.
            services.AddAuthorizationCore(options =>
            {
                options.AddPolicy(
                    NotificationPageRequirement.PolicyName,
                    policy => policy.AddRequirements(new NotificationPageRequirement()));
                options.AddPolicy(
                    NotificationPageRequirement.ManagePolicyName,
                    policy => policy.AddRequirements(new NotificationPageRequirement(NotificationPermissions.Manage)));

                // The two-factor account page's policy, on the same rule: signed in, except that a
                // host without the two-factor UI (no AddTwoFactorUI) lets the request reach the router,
                // which answers 404. Registered unconditionally so the page's attribute resolves in
                // every host.
                options.AddPolicy(
                    TwoFactorPageRequirement.PolicyName,
                    policy => policy.AddRequirements(new TwoFactorPageRequirement()));
            });
            services.TryAddEnumerable(
                ServiceDescriptor.Transient<IAuthorizationHandler, NotificationPageAuthorizationHandler>());
            services.TryAddEnumerable(
                ServiceDescriptor.Transient<IAuthorizationHandler, TwoFactorPageAuthorizationHandler>());

            // Page permission guards ([HasPagePermission], ADR-020): one policy per permission a page
            // declares, discovered from the registered UI modules when the options are first built,
            // so a host adds a guarded page without a registration call of its own.
            services.TryAddEnumerable(
                ServiceDescriptor.Transient<IConfigureOptions<AuthorizationOptions>, PagePermissionPolicyConfigurator>());
            services.TryAddEnumerable(
                ServiceDescriptor.Transient<IAuthorizationHandler, PagePermissionAuthorizationHandler>());

            // Resource-based localization for IStringLocalizer<T> across all UI hosts (ADR-027).
            services.AddLocalization();

            // Pseudo-localization decorator (ADR-027 §8): wraps the localizer factory so every resolved
            // string is runtime-transformed (accents + padding + bracket sentinel) when the current UI
            // culture is the pseudo locale. Registered unconditionally because it is inert under every
            // other culture; the pseudo locale is only ever activatable in Development (request
            // localization + the culture switcher add it there only).
            // Host translations of framework UI resources for a culture the host adds (ADR-027,
            // AddUiResourceTranslations). Inert with no registration; under the pseudo decorator so the
            // pseudo locale still transforms every string.
            services.DecorateWith<IStringLocalizerFactory, TranslationOverlayStringLocalizerFactory>();

            services.DecorateWith<IStringLocalizerFactory, PseudoStringLocalizerFactory>();

            // MudBlazor built-in component text (pager, filter menus, pickers, close buttons) follows
            // the active culture via the MudTranslations resource pair (ADR-027). AddMudServices does
            // not register a MudLocalizer of its own (guarded by a DI resolution test), so TryAdd is
            // authoritative regardless of host registration order.
            services.TryAddTransient<MudBlazor.MudLocalizer, ResxMudLocalizer>();

            // The snackbar position and on-screen cap every head shares (MudToastService's pinned-toast
            // eviction is measured against that cap). Registered as the first configure step, so a host
            // that configures the snackbar itself still wins, whichever order it calls AddMudServices in.
            SnackbarDefaults.Register(services);

            // MudBlazor's default interceptor reads its built-in English strings by assigning
            // CultureInfo.CurrentUICulture (invariant, then the previous value back), which writes an
            // AsyncLocal culture into the calling context. On a MAUI hybrid head that is the main
            // thread, nothing resets it, and the app is pinned to its launch language: a switch sets
            // the thread defaults and reloads, and the pinned AsyncLocal still wins. This interceptor
            // reads the same resource under an explicit invariant culture instead. Replace semantics,
            // so it wins whether AddMudServices ran before or after this call (ADR-027 Decision 10).
            services.AddLocalizationInterceptor<InvariantMudLocalizationInterceptor>();

            // Auth handler injects Bearer token into every outgoing API request; culture handler forwards
            // the active UI culture as Accept-Language so the API localizes error messages to match.
            services.AddTransient<AuthDelegatingHandler>();
            services.AddTransient<CultureDelegatingHandler>();

            // Same-origin API proxy (TD-08 Option A): only a WebAssembly client whose Server host opted in
            // receives Api:SameOriginApiEndpoint through /client-config, so every other host (Server, MAUI,
            // a WASM client of a host that did not opt in) keeps the pipeline below unchanged.
            var usesSameOriginProxy = !string.IsNullOrWhiteSpace(
                configuration.GetSection(ApiSettings.SectionName)[nameof(ApiSettings.SameOriginApiEndpoint)]);

            // Named HttpClient used by all EntityServiceBase-derived services
            var apiClient = services.AddHttpClient("APIClient", (serviceProvider, client) =>
            {
                // No endpoint guard here: resolving IOptions<ApiSettings>.Value runs the
                // ApiSettingsValidator registered above, so a missing [Required] ApiEndpoint
                // already fails as an OptionsValidationException (at startup via ValidateOnStart, and
                // again here for any host that skips the startup validator). A second hand-written
                // check would only give the same failure a different, less informative exception.
                var apiSettings = serviceProvider.GetRequiredService<IOptions<ApiSettings>>().Value;

                // Null-forgiving: the [Required] annotation above is what guarantees this is populated.
                // The same-origin proxy base, when the host serves one, replaces the gateway URL for data
                // calls; the bootstrap has already resolved it to an absolute address.
                client.BaseAddress = new Uri(apiSettings.SameOriginApiEndpoint ?? apiSettings.ApiEndpoint!, UriKind.Absolute);

                // The one time limit on this client in every render mode: WebAssembly and MAUI add no
                // resilience handler, and the Blazor web host (AddMmcaBlazorWebHost) removes the one
                // AddServiceDefaults() puts on every factory client. Pinned to the shared
                // total-request timeout (90s) rather than the BCL's 100s default.
                client.Timeout = HttpResilienceDefaults.TotalRequestTimeout;
                client.DefaultRequestHeaders.Clear();
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            })
                .AddHttpMessageHandler<AuthDelegatingHandler>()
                .AddHttpMessageHandler<CultureDelegatingHandler>();

            if (usesSameOriginProxy)
            {
                // Innermost, so it sees (and strips) every Authorization header the outer handlers or a
                // service's DefaultRequestHeaders attached, and stamps the proxy's CSRF header.
                services.AddTransient<SameOriginProxyRequestHandler>();
                apiClient.AddHttpMessageHandler<SameOriginProxyRequestHandler>();
            }

            // Toast, confirm-dialog and pending-toast facades, factored out so a bUnit harness can
            // register exactly these three without pulling in the whole shared-UI surface.
            services.AddCommonUiFacades();

            // TryAdd prevents duplicate registration when called from multiple hosts
            services.TryAddScoped<IAuthUIService, AuthUIService>();

            // The framework's identity-transition participant: JwtAuthenticationStateProvider wipes the
            // device-local document cache (offline snapshots, the offline write queue) on every sign-in,
            // sign-out and session ended on the server. Apps add their own participants the same way.
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityTransitionParticipant, LocalCacheIdentityTransitionParticipant>());

            // Sign out and land on a chosen page in one navigation, without RedirectToLogin racing it.
            services.TryAddScoped<SignOutNavigator>();

            // The /confirm-email page's client (ADR-116). A separate interface rather than new
            // IAuthUIService members, so a consumer's own IAuthUIService implementation keeps compiling.
            services.TryAddScoped<IEmailConfirmationUIService, EmailConfirmationUIService>();

            // The sign-in-link client (ADR-116). The framework's AuthUIService implements it, so a
            // redeemed link stores its tokens through the same path a password sign-in does.
            services.TryAddScoped<ISignInLinkUIService, AuthUIService>();

            // The passkey client (ADR-139), on the same AuthUIService for the same reason: a passkey
            // sign-in stores its tokens through the password sign-in's path. Inert until a host offers
            // passkeys (SignIn:OfferPasskeys) or renders the passkeys panel.
            services.TryAddScoped<IPasskeyUIService, AuthUIService>();

            // Home-realm discovery for the sign-in page's "Sign in with your organization" step. Inert
            // until the host configures an OIDC provider that declares email domains.
            services.TryAddScoped<IOidcDiscoveryUIService, OidcDiscoveryUIService>();

            // The terms-acceptance client behind TermsAcceptanceGate. Registered for every host (the
            // confirmation-client precedent) and inert until a host renders the gate.
            services.TryAddScoped<ILegalAcceptanceUIService, LegalAcceptanceUIService>();

            // Binds an OAuth completion to the flow this client started, so a deep-linked completion
            // code from someone else's provider round trip is dropped instead of exchanged.
            services.TryAddScoped<OAuthFlowStateStore>();
            services.TryAddScoped<ListPageStateService>();
            services.TryAddScoped<ListPageQueryStateService>();

            // Day/Dark theme preference (ADR-028): cookie + localStorage persistence, system-pref default.
            services.TryAddScoped<ThemeService>();

            // Culture switching (ADR-027). The default round-trips the server /culture/set endpoint, which
            // only exists on a Blazor Web head; MAUI Blazor Hybrid heads override this AFTER AddUIShared
            // with an in-process applier (UseMauiDeviceCapabilities does it), since a hybrid head has no
            // ASP.NET pipeline and the endpoint URL would resolve to the Blazor not-found page.
            services.TryAddScoped<ICultureApplier, EndpointCultureApplier>();

            // The viewer's browser time zone, so UTC instants (notification times, session times) render
            // on the clock the person reads rather than in UTC or the server's zone.
            services.TryAddScoped<ViewerTimeZone>();

            // Shareable public links (share sheet, copy-link, QR). The default resolves against the
            // browser origin, which is correct for the Server and WebAssembly heads; a MAUI Blazor
            // Hybrid head overrides it AFTER AddUIShared with AddCommonMauiPublicLinkBuilder(),
            // because its WebView origin is a virtual host nobody else can open.
            services.TryAddScoped<IPublicLinkBuilder, NavigationPublicLinkBuilder>();

            // Per-user culture/theme persistence to the backend (ADR-027/028) — best-effort, anon no-op.
            services.TryAddScoped<IUserPreferenceWriter, ApiUserPreferenceWriter>();
            services.TryAddScoped<IUserPreferenceReader, ApiUserPreferenceReader>();

            // How every sign-in page leaves: stored theme and language first, then the destination.
            services.TryAddScoped<PostSignInNavigator>();

            // OAuth provider availability read from the OAuth section of the configuration handed to
            // this call (ConfigurationOAuthUISettings). With no OAuth keys it offers no provider, so a
            // head that configures none needs no registration of its own. A head with its own rule
            // registers it with TryAdd before this runs, or with AddSingleton after (last one wins).
            // The factory reads the configuration when first resolved, not here, so a configuration
            // source the head adds after this call still counts.
            services.TryAddSingleton<IOAuthUISettings>(_ => new ConfigurationOAuthUISettings(configuration));

            // The not-found page's "is this a 403 re-execution" question. No request to read on a
            // WebAssembly or MAUI head, so the default always answers false; the Blazor Web host
            // (MMCA.Common.UI.Web AddMmcaBlazorWebHost) replaces it with the request-reading one.
            services.TryAddSingleton<IForbiddenReExecutionDetector, NoForbiddenReExecutionDetector>();

            // Device-capability defaults (ADR-042): every contract resolves on every head.
            // MAUI/browser hosts override AFTER this call (last registration wins).
            services.AddDeviceCapabilityDefaults();

            return services;
        }

        /// <summary>
        /// Registers the vendor-neutral toast and confirm-dialog facades over MudBlazor:
        /// <c>IToastService</c> and <c>IAppDialogService</c>, plus <c>IPendingToastService</c> (the
        /// toast that survives a <c>forceLoad</c> navigation), which the shared layout's
        /// <c>PendingToastHost</c> injects. Apart from the two Mud-backed implementations (and the
        /// <c>ConfirmationDialog</c> they open), the only framework type that names MudBlazor's
        /// <c>ISnackbar</c> is the <c>StaleToastSweeper</c>, which injects it to remove toasts a
        /// navigation left behind (asking <c>MudToastService</c> which of them are pinned); pages,
        /// other components and the <c>Result</c> helpers depend on the contracts instead, so a
        /// test can record toasts without a rendered snackbar host. Scoped, to match the MudBlazor
        /// services they wrap.
        /// <para>
        /// Called by <c>AddUIShared</c>, and separately by the shipped bUnit base
        /// (<c>MMCA.Common.Testing.UI</c>) so a component test resolves the facades without the rest
        /// of the shared-UI surface. Registered with TryAdd, so a host or test that pre-registers a
        /// substitute keeps it.
        /// </para>
        /// </summary>
        public IServiceCollection AddCommonUiFacades()
        {
            services.TryAddScoped<IToastService, MudToastService>();
            services.TryAddScoped<IAppDialogService, MudAppDialogService>();
            services.TryAddScoped<IPendingToastService, PendingToastService>();
            return services;
        }

        /// <summary>
        /// Registers the browser session-cookie sync (<see cref="JsFetchSessionCookieSync"/>): it clears the
        /// HttpOnly session cookies at logout and writes nothing on sign-in, because the server is the only
        /// writer of those cookies. Called from both the Blazor Server (UI.Web) host and the WebAssembly
        /// client.
        /// </summary>
        public IServiceCollection AddClientAuthSessionCookieSync()
        {
            services.TryAddScoped<ISessionCookieSync, JsFetchSessionCookieSync>();
            return services;
        }

        /// <summary>
        /// The UI opt-in of ADR-116's user administration: registers the HTTP client for the app's
        /// <c>Admin/Users</c> endpoints, which is what
        /// <c>MMCA.Common.UI.Pages.Administration.UserAdminList&lt;TUser&gt;</c> acts through (the
        /// roster itself comes from the component's <c>FetchPage</c> delegate over the app's generic
        /// paged users endpoint). Call it once per app, after <c>AddUIShared</c>, with the app's own
        /// administration DTO (the DTO stays app-owned; it only has to implement
        /// <c>IUserAdminDTO</c> for the shared component to render it).
        /// <para>
        /// Nothing else in the framework calls this: an app that serves no administration endpoints
        /// registers nothing and the component is simply never rendered.
        /// </para>
        /// </summary>
        /// <typeparam name="TUserDto">The app's administration-facing user DTO.</typeparam>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddUserAdministrationUI<TUserDto>()
        {
            services.TryAddScoped<IUserAdminUIService<TUserDto>, UserAdminService<TUserDto>>();

            // Forwarded rather than registered a second time, so the actions the component performs
            // and the reads the app makes go through ONE instance (and one substitute, in a test).
            services.TryAddScoped<IUserAdminActionsUIService>(
                sp => sp.GetRequiredService<IUserAdminUIService<TUserDto>>());

            return services;
        }

        /// <summary>
        /// The UI opt-in of ADR-116's role administration: registers the HTTP client for the app's
        /// <c>Admin/Roles</c> endpoints, which is what
        /// <c>MMCA.Common.UI.Pages.Administration.RoleAdminList</c> and
        /// <c>MMCA.Common.UI.Pages.Administration.RoleAdminEdit</c> read and save through. Call it
        /// once per app, after <c>AddUIShared</c>.
        /// <para>
        /// Non-generic, unlike <see cref="AddUserAdministrationUI{TUserDto}"/>: roles and
        /// permissions are strings the framework already owns, so there is no app DTO to name.
        /// Nothing else in the framework calls this: an app that serves no role-administration
        /// endpoints registers nothing and the components are simply never rendered.
        /// </para>
        /// </summary>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddRoleAdministrationUI()
        {
            services.TryAddScoped<IRoleAdminUIService, RoleAdminService>();

            return services;
        }

        /// <summary>
        /// Registers a host's translations of a framework UI resource (such as <c>SharedResource</c>
        /// or <c>MudTranslations</c>) for a culture the host adds through
        /// <c>Localization:SupportedCultures</c> (ADR-027), the UI counterpart of
        /// <c>AddErrorResources&lt;TResource&gt;</c>. <typeparamref name="TTranslations"/> anchors
        /// <c>.&lt;culture&gt;.resx</c> siblings keyed like the framework resource; keep its neutral
        /// <c>.resx</c> empty or absent. Consulted only while the UI culture is outside the framework's
        /// own cultures, with the framework's English as the fallback for a missing key.
        /// </summary>
        /// <typeparam name="TFrameworkResource">The framework resource anchor being translated.</typeparam>
        /// <typeparam name="TTranslations">The host's resource anchor carrying the translations.</typeparam>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddUiResourceTranslations<TFrameworkResource, TTranslations>()
        {
            services.AddSingleton(new UiResourceTranslation(typeof(TFrameworkResource), typeof(TTranslations)));
            return services;
        }

        /// <summary>
        /// The UI opt-in of machine clients (ADR-140): registers the HTTP client for the app's
        /// <c>Admin/MachineClients</c> endpoints, which is what
        /// <c>MMCA.Common.UI.Pages.Administration.MachineClientAdmin</c> reads and writes through. Call it
        /// once per app, after <c>AddUIShared</c>. Nothing else in the framework calls this: an app that
        /// serves no machine-client endpoints registers nothing and the component is never rendered.
        /// </summary>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddMachineClientAdministrationUI()
        {
            services.TryAddScoped<IMachineClientAdminUIService, MachineClientAdminService>();

            return services;
        }

        /// <summary>
        /// The UI opt-in of the support access log (ADR-137): registers the HTTP client for the app's
        /// <c>Admin/ViewAsGrants</c> endpoint, which is what
        /// <c>MMCA.Common.UI.Pages.Administration.SupportAccessLog</c> reads through. Call it once per
        /// app, after <c>AddUIShared</c>.
        /// <para>
        /// Nothing else in the framework calls this: an app that serves no support access log
        /// registers nothing and the component is simply never rendered.
        /// </para>
        /// </summary>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddSupportAccessLogUI()
        {
            services.TryAddScoped<IViewAsGrantsUIService, ViewAsGrantsService>();

            return services;
        }

        /// <summary>
        /// The UI opt-in of the audit history (ADR-075): registers <see cref="IAuditHistoryUIService"/>,
        /// the HTTP client an <c>AuditHistoryPanel</c>'s <c>FetchPage</c> delegate reads an
        /// <c>AuditHistoryControllerBase</c> endpoint through. Call it once per app, after
        /// <c>AddUIShared</c>; calling it again changes nothing, and an app's own registration made
        /// first is kept.
        /// <para>
        /// Nothing else in the framework calls this: an app that shows no change history registers
        /// nothing and the panel is simply never rendered.
        /// </para>
        /// </summary>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddAuditHistoryUI()
        {
            services.TryAddScoped<IAuditHistoryUIService, AuditHistoryService>();

            return services;
        }

        /// <summary>
        /// The opt-in durable offline write queue: registers <see cref="IOfflineWriteQueue"/> (scoped,
        /// because the browser connectivity service and local store it reads are scoped),
        /// <see cref="TimeProvider.System"/> unless one is registered, and
        /// <see cref="OfflineWriteQueueOptions"/> with <paramref name="configure"/> applied. Register
        /// one replay handler per write kind with <see cref="AddOfflineWriteHandler{THandler}"/>.
        /// Common's <c>MainLayout</c> already hosts the <c>OfflineWriteNotifier</c> that drains and
        /// reports the queue. Nothing in the framework calls this.
        /// </summary>
        /// <param name="configure">Optional options callback (storage key, maximum age, maximum pending writes).</param>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddOfflineWriteQueue(Action<OfflineWriteQueueOptions>? configure = null)
        {
            services.TryAddScoped<IOfflineWriteQueue, OfflineWriteQueue>();
            services.TryAddSingleton(TimeProvider.System);

            var optionsBuilder = services.AddOptions<OfflineWriteQueueOptions>();
            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            return services;
        }

        /// <summary>
        /// Registers the replay handler of one offline write kind (scoped); registering the same handler
        /// type again adds nothing.
        /// </summary>
        /// <typeparam name="THandler">The handler type.</typeparam>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddOfflineWriteHandler<THandler>()
            where THandler : class, IOfflineWriteHandler
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IOfflineWriteHandler, THandler>());

            return services;
        }

        /// <summary>
        /// The UI opt-in of the reloadable feature flags (ADR-031): registers the HTTP client for the
        /// feature-flag administration endpoints and the flag sources
        /// <c>MMCA.Common.UI.Pages.Administration.FeatureFlagAdmin</c> lists. Call it once per app,
        /// after <c>AddUIShared</c>.
        /// <para>
        /// Each source is the API route prefix of one service's <c>FeatureFlagsControllerBase</c>
        /// (for example <c>Admin/Conference/FeatureFlags</c>), so a multi-service host lists every
        /// service's flags in one table. Nothing else in the framework calls this.
        /// </para>
        /// </summary>
        /// <param name="sources">The API route prefixes to list flags from, in display order.</param>
        /// <returns>The service collection, for chaining.</returns>
        public IServiceCollection AddFeatureFlagAdministrationUI(params string[] sources)
        {
            ArgumentNullException.ThrowIfNull(sources);

            services.TryAddScoped<IFeatureFlagAdminUIService, FeatureFlagAdminService>();
            services.AddOptions<FeatureFlagAdminUIOptions>()
                .Configure(options => options.Sources = [.. options.Sources, .. sources]);

            return services;
        }

        /// <summary>
        /// Registers one UI module: the assembly scan that picks up every
        /// <see cref="IEntityService{TEntityDTO, TIdentifierType}"/> implementation in
        /// <typeparamref name="TModule"/>'s assembly, plus the module descriptor itself (nav items,
        /// app-bar and layout components, and the assembly the router adds to
        /// <c>AdditionalAssemblies</c>).
        /// <para>
        /// This is the two-step prologue every module's own <c>Add{Module}UI()</c> opens with;
        /// calling it removes the copy of the scan from each of them. Module-specific services
        /// (lookup services, state containers, custom contracts) are registered by the caller
        /// afterwards, so a module whose services must win over a shared default still controls
        /// its own registration order.
        /// </para>
        /// </summary>
        /// <typeparam name="TModule">
        /// The module descriptor type. Its assembly is the scan root, so it must live alongside the
        /// module's entity services and Razor pages.
        /// </typeparam>
        public IServiceCollection AddUIModule<TModule>()
            where TModule : class, IUIModule
        {
            services.AddAssignableTypes(
                typeof(TModule).Assembly,
                typeof(IEntityService<,>),
                ScanRegistration.ImplementedInterfaces,
                ServiceLifetime.Scoped);

            return services.AddSingleton<IUIModule, TModule>();
        }
    }
}

/// <summary>Marker class used to reference the MMCA.Common.UI assembly (e.g., for assembly scanning).</summary>
public class UISharedAssemblyReference;
