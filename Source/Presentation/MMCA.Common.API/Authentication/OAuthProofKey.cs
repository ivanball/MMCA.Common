using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace MMCA.Common.API.Authentication;

/// <summary>
/// Proof key for the exchange of a completed external sign-in (RFC 7636, S256 only): the challenge a
/// client sends when it starts the sign-in, and the verifier it proves it with at the exchange.
/// </summary>
internal static class OAuthProofKey
{
    /// <summary>
    /// The authentication-properties item the challenge rides through the provider round trip in.
    /// </summary>
    internal const string ChallengeItemKey = "codeChallenge";

    /// <summary>
    /// Stands in for a challenge that was sent but is not a well-formed S256 challenge. It can never
    /// equal a computed challenge, so such a flow fails closed instead of losing its binding.
    /// </summary>
    internal const string InvalidChallengeMarker = "!";

    /// <summary>The error a completion answers when its challenge was the invalid marker.</summary>
    internal const string InvalidChallengeErrorCode = "invalid_code_challenge";

    private const string ChallengeQueryKey = "code_challenge";
    private const string ChallengeMethodQueryKey = "code_challenge_method";
    private const string ChallengeMethodS256 = "S256";

    // A base64url SHA-256 digest without padding, the only challenge shape S256 produces.
    private const int ChallengeLength = 43;

    // RFC 7636 section 4.1 verifier length bounds.
    private const int MinVerifierLength = 43;
    private const int MaxVerifierLength = 128;

    /// <summary>
    /// The <c>code_challenge</c> of the challenge request, read from the query so every challenge
    /// route takes it the same way. <see langword="null"/> when none was sent; the invalid marker when
    /// one was sent that is not a well-formed S256 challenge (the method must be <c>S256</c>).
    /// </summary>
    /// <param name="query">The query of the challenge request, when there is a request.</param>
    /// <returns>The challenge, the invalid marker, or <see langword="null"/>.</returns>
    internal static string? ReadChallenge(IQueryCollection? query)
    {
        if (query is null)
        {
            return null;
        }

        string? challenge = query[ChallengeQueryKey];
        if (string.IsNullOrEmpty(challenge))
        {
            return null;
        }

        string? method = query[ChallengeMethodQueryKey];
        return string.Equals(method, ChallengeMethodS256, StringComparison.Ordinal) && IsWellFormedChallenge(challenge)
            ? challenge
            : InvalidChallengeMarker;
    }

    /// <summary>
    /// The challenge a verifier proves: the base64url SHA-256 of the ASCII verifier, without padding
    /// (S256).
    /// </summary>
    /// <param name="codeVerifier">The verifier the exchange request carried, when it carried one.</param>
    /// <param name="codeChallenge">The challenge, or <see langword="null"/> when no verifier was sent.</param>
    /// <returns><see langword="false"/> when a verifier was sent that is not well formed.</returns>
    internal static bool TryComputeChallenge(string? codeVerifier, out string? codeChallenge)
    {
        codeChallenge = null;
        if (string.IsNullOrEmpty(codeVerifier))
        {
            return true;
        }

        if (!IsWellFormedVerifier(codeVerifier))
        {
            return false;
        }

        codeChallenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        return true;
    }

    private static bool IsWellFormedVerifier(string codeVerifier) =>
        codeVerifier.Length is >= MinVerifierLength and <= MaxVerifierLength
        && codeVerifier.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~');

    private static bool IsWellFormedChallenge(string codeChallenge) =>
        codeChallenge.Length == ChallengeLength
        && codeChallenge.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
