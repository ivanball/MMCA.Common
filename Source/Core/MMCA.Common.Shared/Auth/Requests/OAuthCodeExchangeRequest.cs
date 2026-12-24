namespace MMCA.Common.Shared.Auth.Requests;

/// <summary>
/// Request payload for exchanging a short-lived, single-use OAuth completion code for the
/// authentication token pair. The code is minted server-side after the external provider
/// callback succeeds and carried to the UI in the redirect URL instead of the tokens
/// themselves — so access/refresh tokens never appear in the address bar, browser history,
/// the <c>Referer</c> header, or server access logs.
/// </summary>
/// <param name="Code">The opaque, single-use exchange code issued by the OAuth complete endpoint.</param>
public readonly record struct OAuthCodeExchangeRequest(
    string Code)
{
    /// <summary>
    /// The proof-key verifier (RFC 7636) whose S256 challenge the client sent when it started the
    /// sign-in. Required, and checked, only for a flow that was started with a challenge (the native
    /// heads' custom-scheme flow); <see langword="null"/> for a flow started without one.
    /// </summary>
    public string? CodeVerifier { get; init; }

    /// <summary>
    /// The second-factor code (from the authenticator app, or a recovery code), sent on the second
    /// call after the exchange answered <c>Authentication.TwoFactorRequired</c>.
    /// </summary>
    public string? TwoFactorCode { get; init; }
}
