using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MMCA.Common.UI.Maui.Capabilities.Accessibility;
using MMCA.Common.UI.Maui.Capabilities.Auth;
using MMCA.Common.UI.Maui.Capabilities.DeviceStatus;
using MMCA.Common.UI.Maui.Capabilities.DeviceStorage;
using MMCA.Common.UI.Maui.Capabilities.Files;
using MMCA.Common.UI.Maui.Capabilities.Geo;
using MMCA.Common.UI.Maui.Capabilities.Interop;
using MMCA.Common.UI.Maui.Capabilities.Media;
using MMCA.Common.UI.Maui.Capabilities.Notifications;
using MMCA.Common.UI.Maui.Services;
using MMCA.Common.UI.Maui.Theme;
using MMCA.Common.UI.Services.Auth.Devices;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Auth.Transitions;
using MMCA.Common.UI.Services.Capabilities.Accessibility;
using MMCA.Common.UI.Services.Capabilities.Auth;
using MMCA.Common.UI.Services.Capabilities.DeviceStatus;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Services.Capabilities.Files;
using MMCA.Common.UI.Services.Capabilities.Geo;
using MMCA.Common.UI.Services.Capabilities.Interop;
using MMCA.Common.UI.Services.Capabilities.Media;
using MMCA.Common.UI.Services.Capabilities.Notifications;
using MMCA.Common.UI.Services.Navigation;
using MMCA.Common.UI.Theme;

namespace MMCA.Common.UI.Maui;

/// <summary>
/// Native device-capability registration for MAUI Blazor Hybrid heads (ADR-042). Prefer
/// <c>builder.UseMauiDeviceCapabilities()</c> (see <see cref="HostingDependencyInjection"/>),
/// which also wires the Plugin.LocalNotification lifecycle hooks; call this service-level
/// registration AFTER <c>AddUIShared</c> so these plain Add registrations override the
/// TryAdd defaults (last registration wins).
/// </summary>
public static class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the MAUI implementations for every capability the framework currently
        /// backs natively, including biometrics, speech-to-text, and the external-auth
        /// broker (the broker stays inert until the head configures
        /// OAuth:MobileRedirectScheme; see the registration below).
        /// </summary>
        /// <param name="sensitiveFileStagingFolderName">
        /// The head's own temp sub-folder for sensitive files handed to the share sheet (the
        /// personal-data export; <see cref="SensitiveFileStagingFolder"/>), a bare folder name such
        /// as <c>mmca-exports</c>. Required, so no head is left on the browser-only default; keep a
        /// name the head already staged under so its files still purge.
        /// </param>
        public IServiceCollection AddMauiDeviceCapabilities(string sensitiveFileStagingFolderName)
        {
            // Sensitive file hand-off (the personal-data export): staged in the head's dedicated
            // folder, emptied before each write and purged at app start and on every identity
            // transition (so the next account on this device never finds it), then shared. The folder is
            // validated here, at composition, rather than on the first export.
            services.AddSingleton(new SensitiveFileStagingFolder(sensitiveFileStagingFolderName));
            services.AddSingleton<IStagedFileViewer, MauiStagedFileViewer>();
            services.AddSingleton<ISensitiveFileSaver, MauiSensitiveFileSaver>();
            services.AddSingleton<IMauiInitializeService, SensitiveFileStagingPurgeInitializer>();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IIdentityTransitionParticipant, SensitiveFileStagingTransitionParticipant>());

            // Singletons throughout: a MAUI head is single-user, and the stateful services
            // (connectivity, battery) wrap app-global platform events.
            services.AddSingleton<IConnectivityStatusService, MauiConnectivityStatusService>();
            services.AddSingleton<IBatteryStatusService, MauiBatteryStatusService>();
            services.AddSingleton<IShareService, MauiShareService>();
            services.AddSingleton<IClipboardService, MauiClipboardService>();
            services.AddSingleton<IHapticFeedbackService, MauiHapticFeedbackService>();
            services.AddSingleton<IMapNavigationService, MauiMapNavigationService>();
            services.AddSingleton<IGeolocationService, MauiGeolocationService>();
            services.AddSingleton<IGeocodingService, MauiGeocodingService>();
            services.AddSingleton<IExternalLinkService, MauiExternalLinkService>();
            services.AddSingleton<ITextToSpeechService, MauiTextToSpeechService>();
            services.AddSingleton<IAccessibilityAnnouncer, MauiAccessibilityAnnouncer>();
            services.AddSingleton<ILocalNotificationService, MauiLocalNotificationService>();
            services.AddSingleton<IScreenshotService, MauiScreenshotService>();
            services.AddSingleton<IDevicePreferences, MauiDevicePreferences>();
            // Encrypted at rest under a SecureStorage-held key, in a folder kept out of device backups
            // (except on Windows, which keeps the app data folder);
            // sign-out (ClearAsync) deletes both the documents and the key.
            // Plaintext documents an earlier version left (the offline write queue included) are moved
            // into the encrypted store on first use, never dropped.
            services.AddSingleton<ILocalCacheStore>(sp => new MauiLocalCacheStore(
                LocalCacheLocation.Resolve(),
                new MauiLocalCacheKeyStore(),
                LocalCacheLocation.LegacyDirectory,
                sp.GetService<ILogger<MauiLocalCacheStore>>()));
            services.AddSingleton<IBiometricAuthenticator, MauiBiometricAuthenticator>();
            services.AddSingleton<ISpeechToTextService, MauiSpeechToTextService>();

            // The stored Day/Dark preference, read synchronously so MmcaThemeProviders paints its
            // first frame in that mode rather than light-then-dark (ADR-028).
            services.AddSingleton<IInitialThemeModeSource, MauiInitialThemeModeSource>();

            // Native push registration (ADR-044). Real deliveries additionally need the app to
            // register a credentialed IPushDeviceTokenProvider; the shared default yields no
            // token, so this stays wired-but-inert until push credentials exist.
            services.AddSingleton<IPushRegistrationService, MauiPushRegistrationService>();

            // Per-session device metadata: DeviceInfo plus a per-install id, sent after each sign-in
            // (AuthUIService) and, until one report succeeds, after a token refresh
            // (SecureStoreTokenStorageService), so the signed-in devices list names this device.
            // Singleton by contract: the once-per-process backfill is tracked per reporter instance.
            services.AddSingleton<IDeviceMetadataReporter, MauiDeviceMetadataReporter>();

            // Photo pick/capture for avatar upload (ADR-045). Capture prompts for the camera
            // permission; the head must declare it (Android CAMERA + iOS usage strings).
            services.AddSingleton<IMediaPickerService, MauiMediaPickerService>();

            // Scoped: navigates through the circuit's NavigationManager after the system-browser
            // round trip. Inert (IsAvailable == false) until the head configures
            // OAuth:MobileRedirectScheme and registers the platform callback.
            services.AddScoped<IExternalAuthBroker, MauiExternalAuthBroker>();

            // The capabilities JS module the credential-link pages read the URL fragment through
            // (sign-in link, confirm email, reset password). Without it they resolve null and report
            // the link as incomplete on every MAUI head.
            services.AddMauiCapabilitiesJsModule();
            return services;
        }

        /// <summary>
        /// Registers the MAUI token pipeline: <see cref="MauiSecureTokenStore"/> as the scoped
        /// <c>ISecureTokenStore</c> (the platform secure enclave holds both tokens, and every
        /// read/write is guarded so an OS-invalidated keystore entry degrades to one clean re-login
        /// instead of an unhandled throw on launch) and <see cref="SecureStoreTokenStorageService"/> as the
        /// scoped <c>ITokenStorageService</c> on top of it, which checks expiry and refreshes
        /// proactively rather than handing callers a stale bearer.
        /// <para>
        /// Both halves are required. The split is what keeps the graph acyclic: storage depends on
        /// the refresher, and the refresher depends on the raw store rather than back on storage.
        /// </para>
        /// <para>
        /// The browser-host equivalents are <c>AddCommonServerTokenStorage()</c> (MMCA.Common.UI.Web)
        /// and the WASM <c>WasmTokenStorageService</c> (MMCA.Common.UI). Scoped rather than singleton
        /// to match those siblings, so component code can depend on one lifetime across every head.
        /// </para>
        /// </summary>
        public IServiceCollection AddCommonMauiTokenStorage()
        {
            services.AddScoped<ISecureTokenStore, MauiSecureTokenStore>();
            return services.AddScoped<ITokenStorageService, SecureStoreTokenStorageService>();
        }

        /// <summary>
        /// Registers this platform's credentialed <see cref="IPushDeviceTokenProvider"/> (ADR-044):
        /// the FCM registration token on Android, the APNs device token on iOS/MacCatalyst. The
        /// windows TFM registers nothing and keeps the framework's null default, so the pipeline
        /// stays inert there.
        /// <para>
        /// Call it AFTER <c>AddUIShared</c>: that is where the null default is TryAdd-registered,
        /// and a plain Add only beats it by being the last registration. Both providers are
        /// configuration-gated (<c>Push:Fcm</c> credentials / <c>Push:Apns:Enabled</c>), so a head
        /// with no push configuration stays inert even after calling this. The platform wiring the
        /// providers depend on stays app-side: the Android POST_NOTIFICATIONS declaration and
        /// credentials, and on iOS the aps-environment entitlement plus the two AppDelegate
        /// callbacks that publish into <c>ApnsTokenBridge</c>.
        /// </para>
        /// </summary>
        public IServiceCollection AddMauiPushDeviceTokenProvider()
        {
#if ANDROID
            services.AddSingleton<IPushDeviceTokenProvider, FcmPushDeviceTokenProvider>();
#elif IOS || MACCATALYST
            services.AddSingleton<IPushDeviceTokenProvider, ApnsPushDeviceTokenProvider>();
#endif
            return services;
        }

        /// <summary>
        /// Registers <see cref="MauiPublicLinkBuilder"/> as the <c>IPublicLinkBuilder</c>, so share,
        /// copy-link and QR affordances emit the public web URL (<c>PublicSite:BaseUrl</c>) instead
        /// of the WebView's internal origin. Call it AFTER <c>AddUIShared</c> and after any module
        /// registration that registers a builder of its own: last registration wins.
        /// </summary>
        public IServiceCollection AddCommonMauiPublicLinkBuilder() =>
            services.AddScoped<IPublicLinkBuilder, MauiPublicLinkBuilder>();

        /// <summary>
        /// Makes the head identify itself on every <c>"APIClient"</c> call: registers
        /// <see cref="MauiAppUserAgentHandler"/> and appends it to that client's pipeline, so the
        /// request carries the app's <c>User-Agent</c> (app name and version from <c>AppInfo</c>,
        /// platform and OS version from <c>DeviceInfo</c>, with the <c>MmcaApp</c> marker). The
        /// server records it on the refresh session at login, register and refresh, and the
        /// signed-in devices list then reads "{App} app on {Platform}" instead of
        /// "Unrecognized device".
        /// <para>
        /// Call it AFTER <c>AddUIShared</c>, which registers the <c>"APIClient"</c> itself; this only
        /// adds a handler to that registration.
        /// </para>
        /// </summary>
        public IServiceCollection AddCommonMauiAppUserAgent()
        {
            services.AddTransient<MauiAppUserAgentHandler>();
            services.AddHttpClient("APIClient").AddHttpMessageHandler<MauiAppUserAgentHandler>();
            return services;
        }
    }
}
