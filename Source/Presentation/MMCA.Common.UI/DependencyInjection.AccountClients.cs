using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.UI.Services.Account;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Services.Legal;
using MMCA.Common.UI.Services.Navigation;

namespace MMCA.Common.UI;

public static partial class DependencyInjection
{
    /// <summary>Registers the clients behind the framework's sign-in, account and terms pages.</summary>
    private static void AddAccountClients(IServiceCollection services)
    {
        // The profile's own-account actions (DeleteMyAccountButton).
        services.TryAddScoped<IAccountUIService, AccountUIService>();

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
    }
}
