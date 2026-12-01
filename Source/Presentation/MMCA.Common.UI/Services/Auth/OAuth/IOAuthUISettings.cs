namespace MMCA.Common.UI.Services.Auth.OAuth;

/// <summary>
/// Provides UI-layer configuration for external OAuth providers.
/// Implementations declare which providers are available so the login page
/// can conditionally render social login buttons. <c>AddUIShared</c> registers
/// <see cref="ConfigurationOAuthUISettings"/>, which with no <c>OAuth</c> configuration returns no
/// providers, meaning social login buttons are hidden.
/// </summary>
public interface IOAuthUISettings
{
    /// <summary>Whether Google login is available.</summary>
    bool GoogleEnabled => false;

    /// <summary>Whether GitHub login is available.</summary>
    bool GitHubEnabled => false;

    /// <summary>Whether Sign in with Apple is available.</summary>
    bool AppleEnabled => false;

    /// <summary>The configured OIDC providers (<c>OAuth:Oidc:&lt;Name&gt;</c>), one sign-in button each.</summary>
    IReadOnlyList<OidcProviderOption> OidcProviders => [];
}
