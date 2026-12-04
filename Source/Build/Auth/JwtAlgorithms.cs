using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.Auth;

/// <summary>
/// The one list of JWT signature algorithms the framework signs with and accepts, linked into every
/// project that issues or validates a token (the issuer, the JWKS publisher, the in-process and the
/// forwarded bearer validators, and the Testing token generator), so no site carries its own copy.
/// </summary>
/// <remarks>
/// An asymmetric validator accepts exactly <see cref="Asymmetric"/> and an HMAC validator exactly
/// <see cref="Symmetric"/>; no validator ever accepts both, so a token signed with HMAC under a
/// public key as the secret never meets a validator that would try it.
/// </remarks>
internal static class JwtAlgorithms
{
    /// <summary>
    /// The clock skew every bearer validator the framework configures allows past a token's expiry
    /// and before its not-before. Thirty seconds covers ordinary clock drift between hosts.
    /// </summary>
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    /// <summary>The asymmetric signature algorithms an asymmetric validator accepts: RS256, PS256 and ES384.</summary>
    internal static readonly IReadOnlyList<string> Asymmetric =
    [
        SecurityAlgorithms.RsaSha256,
        SecurityAlgorithms.RsaSsaPssSha256,
        SecurityAlgorithms.EcdsaSha384,
    ];

    /// <summary>The symmetric signature algorithms an HMAC validator accepts: HS256 only.</summary>
    internal static readonly IReadOnlyList<string> Symmetric = [SecurityAlgorithms.HmacSha256];

    /// <summary>Whether the algorithm signs with an asymmetric key pair (every value except HS256).</summary>
    /// <param name="algorithm">The configured algorithm.</param>
    /// <returns><see langword="true"/> for RS256, PS256 and ES384.</returns>
    internal static bool IsAsymmetric(JwtSigningAlgorithm algorithm) => algorithm != JwtSigningAlgorithm.HS256;

    /// <summary>Whether the algorithm's key is an elliptic-curve key (ES384) rather than an RSA key.</summary>
    /// <param name="algorithm">The configured algorithm.</param>
    /// <returns><see langword="true"/> for ES384.</returns>
    internal static bool UsesEcKey(JwtSigningAlgorithm algorithm) => algorithm == JwtSigningAlgorithm.ES384;

    /// <summary>The JOSE <c>alg</c> value for a configured algorithm.</summary>
    /// <param name="algorithm">The configured algorithm.</param>
    /// <returns>The <see cref="SecurityAlgorithms"/> short name (<c>RS256</c>, <c>PS256</c>, <c>ES384</c>, <c>HS256</c>).</returns>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined algorithm.</exception>
    internal static string ToSecurityAlgorithm(JwtSigningAlgorithm algorithm) => algorithm switch
    {
        JwtSigningAlgorithm.HS256 => SecurityAlgorithms.HmacSha256,
        JwtSigningAlgorithm.RS256 => SecurityAlgorithms.RsaSha256,
        JwtSigningAlgorithm.PS256 => SecurityAlgorithms.RsaSsaPssSha256,
        JwtSigningAlgorithm.ES384 => SecurityAlgorithms.EcdsaSha384,
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown JWT signing algorithm."),
    };

    /// <summary>The algorithms a validator for tokens signed with <paramref name="algorithm"/> accepts.</summary>
    /// <param name="algorithm">The configured algorithm.</param>
    /// <returns><see cref="Asymmetric"/> for an asymmetric algorithm, otherwise <see cref="Symmetric"/>.</returns>
    internal static IReadOnlyList<string> AcceptedFor(JwtSigningAlgorithm algorithm) =>
        IsAsymmetric(algorithm) ? Asymmetric : Symmetric;
}
