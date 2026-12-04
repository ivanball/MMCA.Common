using System.Globalization;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.Auth;

/// <summary>
/// Loads JWT signing and validation keys from PEM by algorithm (RS256 and PS256 take an RSA key,
/// ES384 an ECDSA key on P-384) and measures a key against the strength floor. Linked into the
/// issuer, the JWKS publisher and the in-process validator so every site loads a key the same way.
/// </summary>
internal static class JwtKeyMaterial
{
    // NIST P-384 (secp384r1). Platforms report a named curve by OID value, friendly name, or both.
    private const string P384Oid = "1.3.132.0.34";

    private static readonly string[] P384FriendlyNames = ["nistP384", "ECDSA_P384", "secp384r1", "P-384"];

    /// <summary>Imports an RSA key (public or private PEM). The caller owns the instance.</summary>
    /// <param name="pem">The PEM text.</param>
    /// <returns>The imported key.</returns>
    internal static RSA ImportRsa(string pem)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            return rsa;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Imports an ECDSA key (public or private PEM) and requires it to be on P-384, the only curve
    /// ES384 signs with. The caller owns the instance.
    /// </summary>
    /// <param name="pem">The PEM text.</param>
    /// <returns>The imported key.</returns>
    /// <exception cref="CryptographicException">The key is not on P-384.</exception>
    internal static ECDsa ImportP384(string pem)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(pem);
            if (!IsP384(ecdsa))
            {
                throw new CryptographicException(
                    $"The EC key is on curve '{CurveName(ecdsa)}'; ES384 requires a P-384 key.");
            }

            return ecdsa;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Builds the public validation key for <paramref name="algorithm"/> from a PEM, keeping only the
    /// public half (a private PEM supplied by mistake still yields only the public key).
    /// </summary>
    /// <param name="algorithm">An asymmetric algorithm; RS256 and PS256 read an RSA key, ES384 a P-384 key.</param>
    /// <param name="pem">The PEM text.</param>
    /// <param name="keyId">The <c>kid</c> to stamp on the key, or <see langword="null"/> for none.</param>
    /// <returns>An <see cref="RsaSecurityKey"/> or an <see cref="ECDsaSecurityKey"/>.</returns>
    internal static AsymmetricSecurityKey CreatePublicKey(JwtSigningAlgorithm algorithm, string pem, string? keyId)
    {
        AsymmetricSecurityKey key;
        if (JwtAlgorithms.UsesEcKey(algorithm))
        {
            using var imported = ImportP384(pem);
#pragma warning disable CA2000 // The public-only instance is owned by the ECDsaSecurityKey for the validator's lifetime.
            key = new ECDsaSecurityKey(ECDsa.Create(imported.ExportParameters(includePrivateParameters: false)));
#pragma warning restore CA2000
        }
        else
        {
            using var imported = ImportRsa(pem);
            key = new RsaSecurityKey(imported.ExportParameters(includePrivateParameters: false));
        }

        if (keyId is not null)
        {
            key.KeyId = keyId;
        }

        return key;
    }

    /// <summary>
    /// Measures a key against the strength floor: an RSA key needs at least
    /// <paramref name="minimumRsaKeySizeBits"/> bits, an EC key must be on P-384.
    /// </summary>
    /// <param name="algorithm">The algorithm the key serves, which decides how the PEM is read.</param>
    /// <param name="pem">The PEM text.</param>
    /// <param name="minimumRsaKeySizeBits">The RSA modulus floor in bits.</param>
    /// <returns>
    /// A description of the shortfall (<c>is a 2048-bit RSA key</c>), or <see langword="null"/> when the
    /// key meets the floor or cannot be read (reading it is the loader's check, not this one).
    /// </returns>
    internal static string? StrengthShortfall(JwtSigningAlgorithm algorithm, string pem, int minimumRsaKeySizeBits)
    {
        try
        {
            if (JwtAlgorithms.UsesEcKey(algorithm))
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromPem(pem);
                return IsP384(ecdsa)
                    ? null
                    : $"is an EC key on curve '{CurveName(ecdsa)}', not P-384";
            }

            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            return rsa.KeySize >= minimumRsaKeySizeBits
                ? null
                : string.Create(CultureInfo.InvariantCulture, $"is a {rsa.KeySize}-bit RSA key, below the {minimumRsaKeySizeBits}-bit floor");
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return null;
        }
    }

    private static bool IsP384(ECDsa ecdsa)
    {
        var curve = ecdsa.ExportParameters(includePrivateParameters: false).Curve;
        return curve.IsNamed
            && (string.Equals(curve.Oid.Value, P384Oid, StringComparison.Ordinal)
                || P384FriendlyNames.Contains(curve.Oid.FriendlyName, StringComparer.OrdinalIgnoreCase));
    }

    private static string CurveName(ECDsa ecdsa)
    {
        var curve = ecdsa.ExportParameters(includePrivateParameters: false).Curve;
        return curve.Oid?.FriendlyName ?? curve.Oid?.Value ?? "unnamed";
    }
}
