namespace MMCA.Common.UI.Services.Capabilities.Auth;

/// <summary>
/// Runs an external OAuth sign-in (Google/GitHub) through the platform's system-browser
/// authenticator instead of the web redirect flow, because the providers reject embedded WebViews.
/// The default broker is unavailable, which preserves the existing anchor-href flow on web heads;
/// the MAUI implementation drives <c>WebAuthenticator</c> against the API's OAuth endpoints and
/// hands the single-use completion code to the shared <c>/auth/oauth-complete</c> page, which owns
/// the code exchange and the token storage.
/// </summary>
public interface IExternalAuthBroker
{
    /// <summary>Whether a native brokered sign-in is available on this host.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Starts the brokered flow for <paramref name="provider"/> (e.g. <c>google</c>,
    /// <c>github</c>): system-browser challenge and callback capture, then the hand-off of the
    /// single-use code to the completion page. Returns whether the code was handed off and, when the
    /// server refused the sign-in, its error code. Never throws for a failed or dismissed flow:
    /// every such outcome is a failed result.
    /// </summary>
    Task<ExternalSignInResult> SignInAsync(string provider, CancellationToken cancellationToken = default);
}
