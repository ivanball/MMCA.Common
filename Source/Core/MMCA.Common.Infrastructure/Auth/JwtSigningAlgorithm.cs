namespace MMCA.Common.Infrastructure.Auth;

/// <summary>
/// Selects which algorithm <c>TokenService</c> signs access tokens with, and so which key type the
/// configured key is read as. The choice encodes the deployment shape and the key, not a
/// compatibility level:
/// <para>
/// The asymmetric values (<see cref="RS256"/>, the default, plus <see cref="PS256"/> and
/// <see cref="ES384"/>) are what an extracted service topology needs. The Identity service signs with
/// its private key and every other service validates against the JWKS endpoint, so no peer ever holds
/// the signing key. RS256 and PS256 read an RSA key (<c>RsaPrivateKeyPem</c>); ES384 reads an ECDSA
/// key on P-384 (<c>EcPrivateKeyPem</c>). The algorithm belongs to the key: every asymmetric validator
/// accepts all three, and each JWKS key publishes its own <c>alg</c>, so a rotation can move to a new
/// algorithm by staging the new key and keeping the old one as an additional validation key.
/// </para>
/// <para>
/// <see cref="HS256"/> is for a single-process monolith whose issuer and validators all live in the
/// one host: they can share the symmetric key in <c>JwtSettings.SecretForKey</c> and skip key-pair
/// management entirely. Switching a running deployment between HS256 and an asymmetric algorithm
/// invalidates every existing token (a hard cutover).
/// </para>
/// </summary>
public enum JwtSigningAlgorithm
{
    /// <summary>HMAC-SHA256 using a shared symmetric key (<c>SecretForKey</c>); the single-host monolith choice.</summary>
    HS256 = 0,

    /// <summary>RSA PKCS#1 v1.5 with SHA-256 using an RSA key pair (<c>RsaPrivateKeyPem</c> + <c>RsaPublicKeyPem</c>); the default.</summary>
    RS256 = 1,

    /// <summary>RSA-PSS with SHA-256 using an RSA key pair (<c>RsaPrivateKeyPem</c> + <c>RsaPublicKeyPem</c>).</summary>
    PS256 = 2,

    /// <summary>ECDSA on P-384 with SHA-384 using an EC key pair (<c>EcPrivateKeyPem</c> + <c>EcPublicKeyPem</c>).</summary>
    ES384 = 3,
}
