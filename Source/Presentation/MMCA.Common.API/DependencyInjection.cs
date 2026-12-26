using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.Mvc;
using MMCA.Common.API.Authorization;
using MMCA.Common.API.FeatureManagement;
using MMCA.Common.API.Idempotency;
using MMCA.Common.API.Localization;
using MMCA.Common.API.Middleware;
using MMCA.Common.API.Middleware.Errors;
using MMCA.Common.API.Notifications;
using MMCA.Common.API.Resources;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.API.Uploads;
using MMCA.Common.Application.Modules;
using MMCA.Common.Application.Settings;
using MMCA.Common.Infrastructure.DataProtection;
using MMCA.Common.Shared.Identifiers;
using EnumerationJsonConverterFactory = MMCA.Common.Shared.ValueObjects.EnumerationJsonConverterFactory;

namespace MMCA.Common.API;

/// <summary>
/// Dependency injection extensions for the Common API layer.
/// </summary>
public static class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers MVC controllers with the global <see cref="UnhandledResultFailureFilter"/> and
        /// <c>OversizeFormResourceFilter</c>, JSON (<see cref="EnumerationJsonConverterFactory"/> and
        /// <see cref="StronglyTypedIdJsonConverterFactory"/>; Currency carries its own converter in
        /// Shared) and XML formatters, optional module-based controller filtering, the scoped action
        /// filters (<see cref="IdempotencyFilter"/>, <see cref="OwnerOrAdminFilter"/>), feature
        /// management with per-user targeting, and edge error localization. The framework's own
        /// notification controllers are served only by a host that registers their services, before or
        /// after this call (<c>AddNotificationApplicationServices</c> for the inbox and the sender's side,
        /// an <c>IPushDeviceRegistrar</c>, which <c>AddInfrastructure</c> registers, for the devices).
        /// </summary>
        /// <param name="modulesSettings">
        /// When provided, registers <see cref="ModuleControllerFeatureProvider"/> to exclude controllers
        /// belonging to disabled modules. Pass <see langword="null"/> to include every module's controllers.
        /// </param>
        /// <param name="configuration">
        /// When provided, binds <see cref="IdempotencySettings"/> from the configuration section.
        /// Pass <see langword="null"/> to use default idempotency settings.
        /// </param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddAPI(ModulesSettings? modulesSettings = null, IConfiguration? configuration = null)
        {
            var mvcBuilder = services.AddControllers(options =>
                {
                    options.ReturnHttpNotAcceptable = false;
                    options.Filters.Add<UnhandledResultFailureFilter>();

                    // An oversize form body answers 413, not model binding's 400 (Run 17 A-64).
                    options.Filters.Add<OversizeFormResourceFilter>(OversizeFormResourceFilter.FilterOrder);
                })
                .AddJsonOptions(options =>
                {
                    // Concrete enumerations do not inherit the base-class [JsonConverter] attribute
                    // (System.Text.Json resolves it with inherit: false), so the factory is registered
                    // here once and every Enumeration<T> serializes by Name across the API surface.
                    options.JsonSerializerOptions.Converters.Add(new EnumerationJsonConverterFactory());

                    // Strongly typed identifiers serialize as the bare primitive they wrap
                    // (ADR-115), registered here for the same reason: the attribute would otherwise
                    // have to be repeated on every wrapper a consumer declares. In a host that
                    // declares no wrappers the factory converts nothing.
                    options.JsonSerializerOptions.Converters.Add(new StronglyTypedIdJsonConverterFactory());
                })
                .AddXmlDataContractSerializerFormatters()
                .ConfigureApplicationPartManager(manager =>
                    manager.FeatureProviders.Add(new NotificationControllerFeatureProvider(services)));

            if (modulesSettings is not null)
            {
                mvcBuilder.ConfigureApplicationPartManager(manager =>
                    manager.FeatureProviders.Add(new ModuleControllerFeatureProvider(modulesSettings)));
            }

            if (configuration is not null)
            {
                services.AddOptions<IdempotencySettings>()
                    .Bind(configuration.GetSection(IdempotencySettings.SectionName))
                    .ValidateDataAnnotations()
                    .ValidateOnStart();
            }

            // Registered as scoped: OwnerOrAdminFilter takes the scoped ICurrentUserService.
            // IdempotencyFilter takes only a logger and reads ICacheService (a singleton) from the
            // request's services.
            services.AddScoped<IdempotencyFilter>();
            services.AddScoped<OwnerOrAdminFilter>();

            // Validated, but deliberately NOT ValidateOnStart: OwnerOrAdminFilterOptions.BypassRole
            // is required and has no default (the framework knows no role names), so validating at
            // startup would fail every host that never applies the filter. Validating on first
            // resolve puts the data-annotation message in front of the host that actually uses it.
            services.AddOptions<OwnerOrAdminFilterOptions>()
                .ValidateDataAnnotations();

            // Feature Management — registers IFeatureManager, IFeatureManagerSnapshot,
            // and built-in filters (Percentage, TimeWindow, Targeting).
            // Feature flags are read from the "FeatureManagement" configuration section.
            //
            // WithTargeting supplies the Targeting filter's audience from the current request's
            // principal (see CurrentUserTargetingContextAccessor), which is what makes a percentage
            // rollout sticky per user instead of random per request. The accessor is registered as
            // a singleton by WithTargeting, so it reads IHttpContextAccessor rather than the scoped
            // ICurrentUserService; AddHttpContextAccessor is TryAdd-based and therefore safe to
            // call here as well as in AddServerAuthSessionCookie.
            services.AddHttpContextAccessor();
            services.AddFeatureManagement()
                .WithTargeting<CurrentUserTargetingContextAccessor>();
            services.AddSingleton<IDisabledFeaturesHandler, DisabledFeatureHandler>();

            // Server-side error-message localization at the HTTP edge, keyed by Error.Code (ADR-027).
            services.AddErrorLocalization();

            return services;
        }

        /// <summary>
        /// Registers the edge error-localization extension point (ADR-027): <see cref="IErrorLocalizer"/> plus the
        /// framework's own <see cref="ErrorResources"/> source. Called automatically by <c>AddAPI</c>.
        /// Modules add their own error translations additively via <see cref="AddErrorResources{TResource}"/>;
        /// a module's entry for a code wins over the framework's, which is consulted last.
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddErrorLocalization()
        {
            services.AddLocalization();
            services.TryAddSingleton<IErrorLocalizer, ErrorLocalizer>();
            services.AddSingleton(serviceProvider => new ErrorResourceSource(
                serviceProvider.GetRequiredService<IStringLocalizerFactory>().Create(typeof(ErrorResources)))
            {
                IsFramework = true,
            });
            return services;
        }

        /// <summary>
        /// Registers a module's resource type as an additional <see cref="ErrorResourceSource"/> so its
        /// error codes localize through the shared <see cref="IErrorLocalizer"/> (ADR-027). The
        /// <typeparamref name="TResource"/> anchor's <c>.resx</c> siblings are keyed by error <c>Code</c>.
        /// </summary>
        /// <typeparam name="TResource">The module's resource anchor type (co-located with its <c>.resx</c>).</typeparam>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddErrorResources<TResource>()
        {
            services.AddSingleton(serviceProvider => new ErrorResourceSource(
                serviceProvider.GetRequiredService<IStringLocalizerFactory>().Create(typeof(TResource))));
            return services;
        }

        /// <summary>
        /// Registers the standard exception handler pipeline with ProblemDetails support.
        /// Handlers are evaluated in registration order — most-specific first,
        /// with <see cref="GlobalExceptionHandler"/> as the final catch-all (500).
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddCommonExceptionHandlers()
        {
            services.AddProblemDetails(options
                => options.CustomizeProblemDetails = context
                => context.ProblemDetails.Extensions.TryAdd("requestId", context.HttpContext.TraceIdentifier));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IProblemDetailsWriter, NonJsonAcceptProblemDetailsWriter>());
            services.AddExceptionHandler<OperationCanceledExceptionHandler>();
            services.AddExceptionHandler<DbUpdateExceptionHandler>();
            services.AddExceptionHandler<ValidationExceptionHandler>();
            services.AddExceptionHandler<GlobalExceptionHandler>();

            return services;
        }

        /// <summary>
        /// Registers the server-side session-cookie reader (used during SSR prerender so [Authorize] pages
        /// can resolve auth state before JS interop is available) plus the cookie session refresher that
        /// backs <c>/auth/session/token</c> and <c>UseCookieSessionRefresh()</c>, and the sign-out call that
        /// ends the refresh session when the browser deletes its session cookies. Call on the Blazor
        /// Server (UI.Web) host.
        /// </summary>
        /// <param name="apiBaseAddress">
        /// Absolute base address of the API/Gateway the host's server-side refresher calls (typically
        /// <c>ApiSettings.ApiEndpoint</c> — the internal endpoint, not the browser-facing one).
        /// </param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddServerAuthSessionCookie(string apiBaseAddress)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(apiBaseAddress);

            services.AddHttpContextAccessor();
            services.AddMemoryCache();
            services.TryAddScoped<CookieTokenReader>();

            services.AddHttpClient(SessionCookieSettings.RefreshClientName, client =>
                client.BaseAddress = new Uri(apiBaseAddress, UriKind.Absolute));

            // Singleton: the refresher's in-flight map must be shared across requests for single-flight to work.
            services.TryAddSingleton<ICookieSessionRefresher, CookieSessionRefresher>();

            // Sign-out (DELETE /auth/session-cookie) ends the session behind the refresh cookie through
            // the same client, at the identity endpoint's anonymous auth/session/end.
            services.TryAddSingleton<ICookieSessionEnder, CookieSessionEnder>();

            // Cookie options (SameSite, lifetime) default to the long-standing behavior; the
            // same-origin API proxy in MMCA.Common.UI.Web tightens SameSite when opted in.
            services.AddOptions<SessionCookieSettings>();

            // The access-token cookie is protected with DataProtection on write and unprotected on
            // every read. A multi-replica host persists the key ring (AddAzureDataProtection and its
            // peers); without that, a cookie another replica wrote reads as no access cookie and the
            // refresh cookie re-issues one.
            services.AddDataProtection();
            services.AddKeyRingPersistenceNotice("session cookies");
            services.TryAddSingleton<ISessionCookieStore, SessionCookieStore>();

            // The refresher judges access-token expiry against the injected clock. A Blazor Web host
            // calling only this method has no AddServices registration, so register the system
            // clock here; TryAdd never displaces a host's own.
            services.TryAddSingleton(TimeProvider.System);
            return services;
        }

        /// <summary>
        /// Registers per-module health checks based on <see cref="ModuleLoader"/> discovery results.
        /// Enabled modules report <see cref="HealthStatus.Healthy"/>;
        /// disabled modules report <see cref="HealthStatus.Degraded"/>.
        /// Health check names follow the pattern <c>module-{Name}</c> and are tagged with "module",
        /// so a health endpoint the host maps can select or leave them out with a
        /// <c>HealthCheckOptions.Predicate</c> on that tag. The query string of a health endpoint
        /// filters nothing.
        /// </summary>
        /// <param name="moduleLoader">
        /// The module loader containing discovered enabled and disabled modules.
        /// Must be called after <see cref="ModuleLoader.DiscoverAndRegister(Microsoft.Extensions.DependencyInjection.IServiceCollection, Microsoft.Extensions.Configuration.IConfigurationBuilder, MMCA.Common.Application.Settings.ApplicationSettings, MMCA.Common.Application.Settings.ModulesSettings, System.Collections.Generic.IEnumerable{System.Reflection.Assembly})"/>.
        /// </param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddModuleHealthChecks(ModuleLoader moduleLoader)
        {
            var builder = services.AddHealthChecks();

            foreach (var name in moduleLoader.EnabledModules.Select(m => m.Name))
            {
                builder.AddCheck(
                    $"module-{name}",
                    () => HealthCheckResult.Healthy($"Module '{name}' is enabled"),
                    tags: ["module"]);
            }

            foreach (var name in moduleLoader.DisabledModuleNames)
            {
                var captured = name;
                builder.AddCheck(
                    $"module-{captured}",
                    () => HealthCheckResult.Degraded($"Module '{captured}' is disabled"),
                    tags: ["module"]);
            }

            return services;
        }
    }
}
