using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace MMCA.Common.Infrastructure.Auth;

/// <summary>
/// Concrete JWT settings bound from the <c>Jwt</c> configuration section.
/// Issuer and audience are always required. The signing key requirement depends on
/// <see cref="SigningAlgorithm"/>:
/// <list type="bullet">
///   <item><see cref="JwtSigningAlgorithm.RS256"/> (default) and <see cref="JwtSigningAlgorithm.PS256"/>: <see cref="RsaPrivateKeyPem"/> is required for issuers; <see cref="RsaPublicKeyPem"/> is required for in-process validators.</item>
///   <item><see cref="JwtSigningAlgorithm.ES384"/>: <see cref="EcPrivateKeyPem"/> is required for issuers; <see cref="EcPublicKeyPem"/> is required for in-process validators. Both are P-384 keys.</item>
///   <item><see cref="JwtSigningAlgorithm.HS256"/>: <see cref="SecretForKey"/> is required (Base64 HMAC key decoding to at least 32 bytes).</item>
/// </list>
/// Host startup also refuses an EC key not on P-384, and outside Development a key that cannot be read
/// and an RSA key below <see cref="MinimumRsaKeySizeBits"/> (in Development these two log a warning).
/// Implements <see cref="IValidatableObject"/> so key-material validation is
/// conditional on the selected <see cref="SigningAlgorithm"/>.
/// </summary>
public sealed class JwtSettings : IValidatableObject
{
    /// <summary>Configuration section name used for options binding.</summary>
    public static readonly string SectionName = "Jwt";

    // HMAC-SHA256 needs a key at least as long as its 256-bit output.
    private const int MinimumHmacKeyBytes = 32;

    /// <summary>
    /// Gets the algorithm used to sign access tokens and the key type used to validate them.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="JwtSigningAlgorithm.RS256"/>: asymmetric signing is what lets a
    /// validator verify a token without holding the key that mints one, so a host that never sets
    /// <c>Jwt:SigningAlgorithm</c> gets the algorithm that survives extraction. A single-host
    /// monolith opts into <see cref="JwtSigningAlgorithm.HS256"/> explicitly.
    /// </remarks>
    public JwtSigningAlgorithm SigningAlgorithm { get; init; } = JwtSigningAlgorithm.RS256;

    /// <summary>
    /// Gets the Base64-encoded symmetric HMAC key used when <see cref="SigningAlgorithm"/> is
    /// <see cref="JwtSigningAlgorithm.HS256"/>. Supply it through user-secrets or environment
    /// variables, never through a checked-in <c>appsettings.json</c>.
    /// </summary>
    public string SecretForKey { get; init; } = string.Empty;

    /// <summary>
    /// Gets the PEM-encoded RSA private key the issuer signs with when
    /// <see cref="SigningAlgorithm"/> is <see cref="JwtSigningAlgorithm.RS256"/> or
    /// <see cref="JwtSigningAlgorithm.PS256"/>.
    /// </summary>
    public string? RsaPrivateKeyPem { get; init; }

    /// <summary>
    /// Gets the PEM-encoded RSA public key an in-process validator verifies with when
    /// <see cref="SigningAlgorithm"/> is <see cref="JwtSigningAlgorithm.RS256"/> or
    /// <see cref="JwtSigningAlgorithm.PS256"/>. A service that fetches the key through JWKS at runtime
    /// leaves this unset.
    /// </summary>
    public string? RsaPublicKeyPem { get; init; }

    /// <summary>
    /// Gets the PEM-encoded ECDSA private key (P-384) the issuer signs with when
    /// <see cref="SigningAlgorithm"/> is <see cref="JwtSigningAlgorithm.ES384"/>.
    /// </summary>
    public string? EcPrivateKeyPem { get; init; }

    /// <summary>
    /// Gets the PEM-encoded ECDSA public key (P-384) an in-process validator verifies with when
    /// <see cref="SigningAlgorithm"/> is <see cref="JwtSigningAlgorithm.ES384"/>. A service that
    /// fetches the key through JWKS at runtime leaves this unset.
    /// </summary>
    public string? EcPublicKeyPem { get; init; }

    /// <summary>
    /// Gets the smallest RSA modulus, in bits, startup accepts for the signing key, the validation key
    /// and every JWKS key (<c>Jwt:MinimumRsaKeySizeBits</c>). Defaults to <c>3072</c>; values below
    /// <c>2048</c> are rejected. Outside Development a shorter key fails host startup; in Development it
    /// logs one warning.
    /// </summary>
    [Range(2048, int.MaxValue)]
    public int MinimumRsaKeySizeBits { get; init; } = 3072;

    /// <summary>Gets the token issuer (<c>iss</c>), required for every algorithm.</summary>
    [Required]
    public string Issuer { get; init; } = string.Empty;

    /// <summary>Gets the token audience (<c>aud</c>), required for every algorithm.</summary>
    [Required]
    public string Audience { get; init; } = string.Empty;

    /// <summary>
    /// Gets the access-token lifetime in minutes. Defaults to <c>15</c>. Must be at least <c>1</c>:
    /// a token whose expiry is not after its not-before cannot be minted, so a zero or negative
    /// value fails host startup instead of every sign-in.
    /// </summary>
    [Range(1, int.MaxValue)]
    public int AccessTokenExpirationMinutes { get; init; } = 15;

    /// <summary>
    /// Gets the refresh-token lifetime in days. Defaults to <c>7</c>. Must be at least <c>1</c>, or
    /// every session would be expired at issue.
    /// </summary>
    [Range(1, int.MaxValue)]
    public int RefreshTokenExpirationDays { get; init; } = 7;

    /// <summary>
    /// Algorithm-aware validation: RS256 (the default) and PS256 require <see cref="RsaPrivateKeyPem"/>,
    /// ES384 requires <see cref="EcPrivateKeyPem"/>, HS256 requires <see cref="SecretForKey"/> to be Base64 that decodes to at least 32 bytes
    /// (the check <see cref="DecodeHmacSigningKey"/> applies), so a short key fails host startup
    /// rather than the first sign-in.
    /// </summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (SigningAlgorithm == JwtSigningAlgorithm.HS256 && CheckHmacSigningKey(SecretForKey, out _) is { } keyError)
        {
            yield return new ValidationResult(
                keyError + " Replace the placeholder value with a real secret via user-secrets or environment variables.",
                [nameof(SecretForKey)]);
        }

        if (SigningAlgorithm is JwtSigningAlgorithm.RS256 or JwtSigningAlgorithm.PS256 && string.IsNullOrWhiteSpace(RsaPrivateKeyPem))
        {
            yield return new ValidationResult(
                $"RsaPrivateKeyPem is required when SigningAlgorithm is {SigningAlgorithm}.",
                [nameof(RsaPrivateKeyPem)]);
        }

        if (SigningAlgorithm == JwtSigningAlgorithm.ES384 && string.IsNullOrWhiteSpace(EcPrivateKeyPem))
        {
            yield return new ValidationResult(
                "EcPrivateKeyPem is required when SigningAlgorithm is ES384.",
                [nameof(EcPrivateKeyPem)]);
        }
    }

    /// <summary>
    /// Decodes a Base64 HS256 signing key (<see cref="SecretForKey"/>) and enforces the HMAC-SHA256
    /// minimum of 256 bits (32 bytes). The one check every HS256 reader applies: the startup
    /// validation, the token issuer and the in-process validator.
    /// </summary>
    /// <param name="secretForKey">The Base64-encoded key.</param>
    /// <returns>The decoded key bytes.</returns>
    /// <exception cref="InvalidOperationException">The key is not Base64 or decodes to fewer than 32 bytes.</exception>
    public static byte[] DecodeHmacSigningKey(string secretForKey) =>
        CheckHmacSigningKey(secretForKey, out var keyBytes) is { } error
            ? throw new InvalidOperationException(error)
            : keyBytes;

    // Returns the reason the key is unusable, or null with the decoded bytes.
    private static string? CheckHmacSigningKey(string? secretForKey, out byte[] keyBytes)
    {
        keyBytes = [];
        if (string.IsNullOrWhiteSpace(secretForKey))
        {
            return "JWT SecretForKey is required when SigningAlgorithm is HS256.";
        }

        try
        {
            keyBytes = Convert.FromBase64String(secretForKey);
        }
        catch (FormatException)
        {
            return "JWT SecretForKey must be a Base64-encoded key when SigningAlgorithm is HS256.";
        }

        return keyBytes.Length < MinimumHmacKeyBytes
            ? string.Create(CultureInfo.InvariantCulture, $"JWT SecretForKey must be at least 256 bits (32 bytes) for HMAC-SHA256. Current key is {keyBytes.Length * 8} bits.")
            : null;
    }
}
