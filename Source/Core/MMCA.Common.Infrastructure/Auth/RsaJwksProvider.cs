using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Auth;

namespace MMCA.Common.Infrastructure.Auth;

/// <summary>
/// <see cref="IJwksProvider"/> implementation that materializes a <see cref="JsonWebKeySet"/>
/// from PEM-encoded public keys, configured via <see cref="JwksSettings"/>: the current key
/// first, then every <see cref="JwksSettings.AdditionalKeys"/> entry in order. Each key is published
/// with its own algorithm: <c>alg</c>, <c>kty</c> and the members of its key type (<c>n</c>/<c>e</c>
/// for RSA, <c>crv</c>/<c>x</c>/<c>y</c> for EC). The current key's algorithm is
/// <see cref="JwtSettings.SigningAlgorithm"/>, since it is the key tokens are signed with; an
/// additional key's is its <see cref="JwksAdditionalKey.Algorithm"/>. When JWKS publishing is
/// disabled (the default), or when no current key material is configured, the provider returns an
/// empty key set so the endpoint remains queryable.
/// </summary>
/// <param name="options">The bound <see cref="JwksSettings"/> options.</param>
/// <param name="jwtOptions">
/// The bound <see cref="JwtSettings"/>, read for the current key's algorithm. Optional so the
/// provider can be constructed directly; when absent, or when the signing algorithm is HS256, the
/// current key is published as RS256.
/// </param>
public sealed class RsaJwksProvider(IOptions<JwksSettings> options, IOptions<JwtSettings>? jwtOptions = null) : IJwksProvider
{
    // PublicationOnly, not the default ExecutionAndPublication: the default caches a factory
    // exception forever, so one transient IO failure reading the PEM would brick
    // /.well-known/jwks.json (and with it cross-service auth) until the process restarts.
    // PublicationOnly caches only a successful result and lets a later call retry. Concurrent
    // factory runs are harmless: BuildKeySet is pure and keeps no key instance.
    private readonly Lazy<JsonWebKeySet> _cachedKeySet =
        new(() => BuildKeySet(options.Value, CurrentKeyAlgorithm(jwtOptions?.Value)), LazyThreadSafetyMode.PublicationOnly);

    /// <inheritdoc />
    public JsonWebKeySet GetJsonWebKeySet() => _cachedKeySet.Value;

    private static JwtSigningAlgorithm CurrentKeyAlgorithm(JwtSettings? jwtSettings) =>
        jwtSettings is not null && JwtAlgorithms.IsAsymmetric(jwtSettings.SigningAlgorithm)
            ? jwtSettings.SigningAlgorithm
            : JwtSigningAlgorithm.RS256;

    private static JsonWebKeySet BuildKeySet(JwksSettings settings, JwtSigningAlgorithm currentAlgorithm)
    {
        if (!settings.Enabled)
        {
            return new JsonWebKeySet();
        }

        // The file is read on the first request, and the result is cached in _cachedKeySet on
        // success; a failure is not cached, so the next call reads the file again.
        var pem = JwksKeyMaterial.ResolvePem(
            currentAlgorithm, settings.RsaPublicKeyPem, settings.RsaPublicKeyPath, settings.EcPublicKeyPem);
        if (string.IsNullOrWhiteSpace(pem))
        {
            return new JsonWebKeySet();
        }

        var keySet = new JsonWebKeySet();
        keySet.Keys.Add(ToJwk(JwksKeyMaterial.CreatePublicKey(currentAlgorithm, pem, settings.KeyId), currentAlgorithm));

        // The current key stays first: signing never uses an additional key, and a validator that
        // ignores kid and takes the first key still gets the one tokens are signed with today.
        foreach (var additional in settings.AdditionalKeys)
        {
            keySet.Keys.Add(ToJwk(additional.CreateValidationKey(), additional.Algorithm));
        }

        return keySet;
    }

    private static JsonWebKey ToJwk(AsymmetricSecurityKey key, JwtSigningAlgorithm algorithm)
    {
        JsonWebKey jwk;
        if (key is ECDsaSecurityKey ecKey)
        {
            // The JWK carries the public point; the ECDsa instance is not kept.
            using (ecKey.ECDsa)
            {
                jwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(ecKey);
            }
        }
        else
        {
            jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey((RsaSecurityKey)key);
        }

        jwk.Use = "sig";
        jwk.Alg = JwtAlgorithms.ToSecurityAlgorithm(algorithm);
        return jwk;
    }
}
