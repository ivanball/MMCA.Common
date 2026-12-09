using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.Legal;
using MMCA.Common.Application.Auth.Permissions;
using MMCA.Common.Application.Auth.SignInLinks;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.DependencyInjection;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Auth.Administration;
using MMCA.Common.Infrastructure.Auth.SignInLinks;
using MMCA.Common.Infrastructure.Auth.TwoFactor;
using MMCA.Common.Infrastructure.DataProtection;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Infrastructure;

public static partial class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the opt-in time-based second factor: the TOTP service, the sign-in challenge, the
        /// data-protection secret protector, and the <c>Authentication:TwoFactor</c> settings.
        /// </summary>
        /// <param name="configuration">Application configuration for binding the settings section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// It deliberately registers no <c>ITwoFactorStore</c>: the account's secret and recovery
        /// hashes belong to the app's own <c>User</c> aggregate, so the consumer supplies that one
        /// implementation. Everything else (code generation, verification, recovery codes, the
        /// challenge that spends one) ships here.
        /// </para>
        /// <para>
        /// Calling this together with registering the app's <c>ITwoFactorStore</c> arms the sign-in
        /// challenge: provided the app registers <c>AuthenticationValidators</c> by type (the framework
        /// does not register it), the container then builds it with the registered
        /// <c>ITwoFactorAuthenticator</c>, and <c>AuthenticationServiceBase</c> uses it whenever its
        /// own <c>twoFactor</c> argument is null. The app's <c>AuthenticationService</c> constructor
        /// does not change. Once this is called the store is required: the authenticator cannot be
        /// built without it. A host that wants the enrollment endpoints but no sign-in challenge
        /// overrides <c>ChallengeSecondFactorAsync</c>.
        /// </para>
        /// </remarks>
        public IServiceCollection AddTwoFactorAuthentication(IConfiguration configuration)
        {
            services.AddOptions<TwoFactorSettings>()
                .Bind(configuration.GetSection(TwoFactorSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Singleton: the service holds only bound settings and the clock it judges a code's time
            // step against; TryAdd never displaces a host's own clock.
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ITwoFactorService, TotpTwoFactorService>();

            // The shared secret reaches the app's store only in its protected form; the key ring is
            // the host's, so a multi-replica host needs the shared one.
            services.TryAddSingleton<ITwoFactorSecretProtector, DataProtectionTwoFactorSecretProtector>();
            services.AddDataProtection();
            services.AddKeyRingPersistenceNotice("two-factor secrets");

            // Scoped, because the store it challenges through shares the request's unit of work.
            services.TryAddScoped<ITwoFactorAuthenticator, TwoFactorAuthenticator>();

            return services;
        }

        /// <summary>
        /// Registers the opt-in email-confirmation token service and its
        /// <c>Authentication:EmailConfirmation</c> settings.
        /// </summary>
        /// <param name="configuration">Application configuration for binding the settings section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// Registering it does not gate sign-in. Tokens are issued and redeemed as soon as the app
        /// wires the handler bases, and an unconfirmed account is only refused once
        /// <c>Authentication:EmailConfirmation:RequireConfirmedEmail</c> is set AND the app's
        /// <c>User</c> implements <c>IEmailConfirmableUser</c>.
        /// </remarks>
        public IServiceCollection AddEmailConfirmation(IConfiguration configuration)
        {
            services.AddOptions<EmailConfirmationSettings>()
                .Bind(configuration.GetSection(EmailConfirmationSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Scoped, matching the password-reset token service it shares a cache and a shape with.
            services.TryAddScoped<IEmailConfirmationTokenService, EmailConfirmationTokenService>();

            // The account-proof steps ConfirmEmailHandlerBase runs for an account that holds a
            // password. Scoped, like the refresh-session and two-factor stores it writes through; the
            // app's ITwoFactorStore is optional (no second factor to remove without one).
            services.TryAddScoped<IAccountClaimService, AccountClaimService>();

            // The token service stamps expiries from the injected clock. AddServices registers it
            // too; TryAdd keeps this call self-sufficient without displacing a host's own clock.
            services.TryAddSingleton(TimeProvider.System);

            return services;
        }

        /// <summary>
        /// Registers the opt-in sign-in-link token service and its <c>Authentication:SignInLinks</c>
        /// settings (ADR-116).
        /// </summary>
        /// <param name="configuration">Application configuration for binding the settings section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// Registering it issues nothing on its own: links are sent and redeemed only once the app wires
        /// the handler bases and a controller, AND <c>Authentication:SignInLinks:Enabled</c> is set.
        /// </remarks>
        public IServiceCollection AddSignInLinks(IConfiguration configuration)
        {
            services.AddOptions<SignInLinkSettings>()
                .Bind(configuration.GetSection(SignInLinkSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Scoped, matching the confirmation token service it shares a cache and a shape with.
            services.TryAddScoped<ISignInLinkTokenService, SignInLinkTokenService>();
            services.TryAddSingleton(TimeProvider.System);

            return services;
        }

        /// <summary>
        /// Registers the opt-in Terms of Service acceptance options, bound from the <c>Legal</c>
        /// configuration section (<c>Legal:CurrentTermsVersion</c>).
        /// </summary>
        /// <param name="configuration">Application configuration for binding the settings section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// It deliberately registers no <c>ILegalAcceptanceService</c>: the accepted version and
        /// instant belong to the app's own <c>User</c> aggregate, so the consumer supplies that one
        /// implementation and a controller deriving from <c>LegalAcceptanceControllerBase</c>.
        /// </para>
        /// <para>
        /// The options reach the registration flow through <c>AuthenticationValidators</c>, which takes
        /// them as an optional constructor argument, so the app's <c>AuthenticationService</c> needs no
        /// change. Registration asks for acceptance only while <c>Legal:CurrentTermsVersion</c> is set;
        /// with it unset this call changes nothing.
        /// </para>
        /// </remarks>
        public IServiceCollection AddLegalAcceptance(IConfiguration configuration)
        {
            // No ValidateOnStart, unlike the sibling registrations: the one setting has no invalid
            // value (any version string turns the feature on, null or whitespace turns it off), so
            // there is nothing to fail fast on at startup.
            services.AddOptions<LegalAcceptanceOptions>()
                .Bind(configuration.GetSection(LegalAcceptanceOptions.SectionName));

            return services;
        }

        /// <summary>
        /// Registers the opt-in stored permission grants: the EF grant store, the cached snapshot and
        /// its refresh service, the role-administration service, and the
        /// <see cref="LayeredPermissionRegistry"/> decorator over whatever
        /// <see cref="IPermissionRegistry"/> the host already registered.
        /// </summary>
        /// <param name="configuration">Application configuration for binding the settings section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// <b>Call it AFTER <c>AddAuthorizationPolicies()</c> (or <c>AddPermissions(...)</c>)</b>. It
        /// decorates the registered registry, so a host that calls it first has nothing to decorate;
        /// in that case an empty compiled registry is registered here so the stored layer still works
        /// on its own rather than failing at resolve time.
        /// </para>
        /// <para>
        /// This call is also what maps the table. It registers the permission-grant model contributor
        /// (ADR-148), which applies <c>ApplyPermissionGrantConfiguration</c> to the model of the one
        /// context whose physical source is named by
        /// <c>Authentication:PermissionGrants:DataSourceName</c>, so no consumer
        /// calls that extension by hand and a host that never opts in keeps a byte-identical model
        /// (the refresh-session precedent; one database owns the rows).
        /// </para>
        /// </remarks>
        public IServiceCollection AddStoredPermissionGrants(IConfiguration configuration)
        {
            services.AddOptions<PermissionGrantSettings>()
                .Bind(configuration.GetSection(PermissionGrantSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The model contributor: its registration IS the opt-in (see the type's remarks).
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<Persistence.DbContexts.IModelContributor, Persistence.Auth.PermissionGrantModelContributor>());

            services.TryAddScoped<IPermissionGrantStore, Persistence.Auth.EFPermissionGrantStore>();

            // One instance is both the read model and the invalidator, so an edit and the reads that
            // follow it cannot end up looking at two different snapshots.
            services.TryAddSingleton<Persistence.Auth.PermissionGrantCache>();
            services.TryAddSingleton<IPermissionGrantCache>(sp =>
                sp.GetRequiredService<Persistence.Auth.PermissionGrantCache>());
            services.TryAddSingleton<IPermissionGrantCacheInvalidator>(sp =>
                sp.GetRequiredService<Persistence.Auth.PermissionGrantCache>());

            // Scoped with the context factory it runs each edit's transaction on.
            services.TryAddScoped<PermissionRoleEditUnit>();
            services.TryAddScoped<IRoleAdministrationService, StoredPermissionRoleAdministrationService>();

            // TryAddEnumerable (what AddHostedService also does): two modules calling this must not
            // start two refresh loops in one process.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, Persistence.Auth.PermissionGrantRefreshService>());

            // TryDecorate returns false when nothing registered IPermissionRegistry yet. Registering an
            // empty compiled layer and decorating that keeps the call order-tolerant: the host's own
            // registry, added later with TryAdd, would simply lose to this one.
            if (!services.TryDecorateWith<IPermissionRegistry, LayeredPermissionRegistry>())
            {
                var compiled = new PermissionRegistry(
                    new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase));

                services.AddSingleton<IPermissionRegistry>(
                    sp => new LayeredPermissionRegistry(compiled, sp.GetRequiredService<IPermissionGrantCache>()));

                // The same empty instance answers as the catalog, so the administration surface has
                // something to enumerate even on a host that declared no compiled grants at all.
                services.TryAddSingleton<IPermissionCatalog>(compiled);
            }

            return services;
        }
    }
}
