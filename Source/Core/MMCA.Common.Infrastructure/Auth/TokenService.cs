using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Auth;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Infrastructure.Auth;

/// <summary>
/// JWT token service that creates access tokens, refresh tokens, and validates expired tokens
/// for the refresh flow. Supports symmetric (HMAC-SHA256) and asymmetric (RS256, PS256, ES384)
/// signing, selected via <see cref="JwtSettings.SigningAlgorithm"/>.
/// <para>
/// The default <see cref="JwtSigningAlgorithm.RS256"/> (and <see cref="JwtSigningAlgorithm.PS256"/>)
/// signs with <see cref="JwtSettings.RsaPrivateKeyPem"/> and validates with
/// <see cref="JwtSettings.RsaPublicKeyPem"/>; <see cref="JwtSigningAlgorithm.ES384"/> uses the P-384
/// pair <see cref="JwtSettings.EcPrivateKeyPem"/> and <see cref="JwtSettings.EcPublicKeyPem"/>. Other
/// services validate via the JWKS endpoint exposing the same public key, which is what an extracted
/// service needs. A single-process monolith can select <see cref="JwtSigningAlgorithm.HS256"/>
/// instead, which reuses <see cref="JwtSettings.SecretForKey"/> (Base64-encoded HMAC key).
/// </para>
/// </summary>
public sealed partial class TokenService : ITokenService, IDisposable
{
    private readonly JwtSettings _jwtSettings;
    private readonly IPermissionRegistry _permissionRegistry;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TokenService> _logger;
    private readonly SigningCredentials _signingCredentials;
    private readonly SecurityKey _validationKey;
    private readonly IReadOnlyList<SecurityKey> _additionalValidationKeys = [];
    private readonly IReadOnlyList<string> _validationAlgorithms;

    // Owned RSA or ECDsa instances kept alive for the service's lifetime. The security-key wrappers
    // do not dispose them; disposing the service releases the underlying handles.
    private readonly AsymmetricAlgorithm? _ownedSigningKey;
    private readonly AsymmetricAlgorithm? _ownedValidationKey;

    // The signature providers over the owned keys, cached for this service only. The library's
    // shared factory caches a provider by the key's thumbprint, not by the key instance, so a second
    // service built from the same key material would reuse a provider over THIS service's key and
    // fail once this service disposed it. A factory of its own scopes the cache to the keys' lifetime.
    private readonly CryptoProviderFactory? _ownedCryptoProviderFactory;

    /// <summary>
    /// Initializes the token service. The signing and validation keys are materialized once
    /// at construction time so subsequent token operations don't repeatedly parse the
    /// configured key material.
    /// </summary>
    /// <param name="jwtOptions">The bound JWT settings.</param>
    /// <param name="permissionRegistry">
    /// The host's role to permission map. Every access token carries one
    /// <see cref="AuthClaimTypes.Permission"/> claim per permission the registry grants the token's
    /// role, so a client can gate its own surface on capabilities instead of role names. A host that
    /// declared no grants resolves the unconfigured registry, which grants nothing, and its tokens
    /// simply carry no permission claims.
    /// </param>
    /// <param name="timeProvider">
    /// Clock used for token timestamps (<c>iat</c>, <c>nbf</c>, <c>exp</c>); resolved from the container
    /// <c>AddServices</c> registers it in, so a test passes its own.
    /// </param>
    /// <param name="logger">
    /// Records the one validation failure that is not an ordinary rejection: anything other than a
    /// <see cref="SecurityTokenException"/> or an <see cref="ArgumentException"/> during
    /// <see cref="GetPrincipalFromExpiredToken"/>, which is still answered with <see langword="null"/>
    /// but is logged at warning level so a fault in the validation path stays visible.
    /// </param>
    /// <param name="jwksSettings">
    /// The bound <see cref="JwksSettings"/>, whose <see cref="JwksSettings.KeyId"/> becomes the
    /// <c>kid</c> header of every asymmetric token this service signs, so a validator reading the
    /// published JWKS document picks the right key by name instead of guessing. Optional so the
    /// service can be constructed directly in tests; when absent the JWKS default key id is used.
    /// </param>
    public TokenService(
        IOptions<JwtSettings> jwtOptions,
        IPermissionRegistry permissionRegistry,
        TimeProvider timeProvider,
        ILogger<TokenService> logger,
        IOptions<JwksSettings>? jwksSettings = null)
    {
        ArgumentNullException.ThrowIfNull(jwtOptions);
        ArgumentNullException.ThrowIfNull(permissionRegistry);
        ArgumentNullException.ThrowIfNull(logger);
        var jwtSettings = jwtOptions.Value;
        _jwtSettings = jwtSettings;
        _permissionRegistry = permissionRegistry;
        _timeProvider = timeProvider;
        _logger = logger;

        // An asymmetric issuer's refresh flow accepts every asymmetric algorithm, because a key
        // rotation may change the algorithm and a token the previous key signed stays valid while
        // that key is published. The HMAC issuer accepts HS256 only; the two lists never mix.
        _validationAlgorithms = JwtAlgorithms.AcceptedFor(jwtSettings.SigningAlgorithm);

        if (JwtAlgorithms.IsAsymmetric(jwtSettings.SigningAlgorithm))
        {
            _ownedCryptoProviderFactory = new CryptoProviderFactory();
            (_signingCredentials, _validationKey, _ownedSigningKey, _ownedValidationKey) =
                BuildAsymmetricCredentials(jwtSettings, jwksSettings?.Value.KeyId ?? new JwksSettings().KeyId, _ownedCryptoProviderFactory);

            // The previous (or staged next) keys published next to the current one. The refresh flow
            // validates a token this service signed, possibly with the key in force before a
            // rotation, so it accepts the same set the JWKS document publishes. Signing stays on the
            // current key.
            _additionalValidationKeys = jwksSettings?.Value.CreateAdditionalValidationKeys() ?? [];
        }
        else
        {
            (_signingCredentials, _validationKey) = BuildHmacCredentials(jwtSettings);
        }
    }

    /// <inheritdoc />
    public string GenerateAccessToken(
        UserIdentifierType userId,
        string email,
        string role,
        string fullName,
        IEnumerable<Claim>? additionalClaims = null) =>
        Mint(userId, email, role, fullName, additionalClaims, TimeSpan.FromMinutes(_jwtSettings.AccessTokenExpirationMinutes));

    /// <inheritdoc />
    /// <remarks>Honors <paramref name="lifetime"/> exactly; the caller decides the cap.</remarks>
    public string GenerateShortLivedAccessToken(
        UserIdentifierType userId,
        string email,
        string role,
        string fullName,
        IEnumerable<Claim>? additionalClaims,
        TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        return Mint(userId, email, role, fullName, additionalClaims, lifetime);
    }

    private string Mint(
        UserIdentifierType userId,
        string email,
        string role,
        string fullName,
        IEnumerable<Claim>? additionalClaims,
        TimeSpan lifetime)
    {
        var now = _timeProvider.GetUtcNow();

        // `sub` is the only carrier of the user id. A duplicate custom claim alongside it would mean
        // two values that could disagree and two claim names every reader had to know;
        // ClaimsPrincipalExtensions reads `sub` (and the NameIdentifier the bearer handler maps it
        // to) instead.
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId.ToString(CultureInfo.InvariantCulture)),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
            new(ClaimTypes.Name, fullName),
            new(ClaimTypes.Email, email),
            new(ClaimTypes.Role, role)
        };

        if (additionalClaims is not null)
        {
            claims.AddRange(additionalClaims);
        }

        // Bake the role's permissions into the token so a client can gate its own surface on a
        // capability rather than on a role name it would otherwise have to know. Ordinal ordering
        // keeps the token deterministic for a given role, and a permission the caller already
        // supplied through additionalClaims is not repeated.
        var alreadyClaimed = claims
            .Where(c => string.Equals(c.Type, AuthClaimTypes.Permission, StringComparison.Ordinal))
            .Select(c => c.Value)
            .ToHashSet(StringComparer.Ordinal);

        claims.AddRange(_permissionRegistry.GetPermissions(role)
            .Where(permission => !alreadyClaimed.Contains(permission))
            .Order(StringComparer.Ordinal)
            .Select(permission => new Claim(AuthClaimTypes.Permission, permission)));

        var token = new JwtSecurityToken(
            issuer: _jwtSettings.Issuer,
            audience: _jwtSettings.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: now.UtcDateTime.Add(lifetime),
            signingCredentials: _signingCredentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// <inheritdoc />
    public string GenerateRefreshToken()
    {
        var randomBytes = RandomNumberGenerator.GetBytes(64);
        return Convert.ToBase64String(randomBytes);
    }

    /// <inheritdoc />
    public TimeSpan AccessTokenLifetime => TimeSpan.FromMinutes(_jwtSettings.AccessTokenExpirationMinutes);

    /// <inheritdoc />
    public TimeSpan RefreshTokenLifetime => TimeSpan.FromDays(_jwtSettings.RefreshTokenExpirationDays);

    /// <inheritdoc />
    /// <remarks>
    /// Validates everything except lifetime — this is intentional because the method's purpose
    /// is to extract claims from an expired access token during the refresh flow.
    /// The algorithm is explicitly verified against the one list this issuer's key type accepts
    /// (asymmetric or HMAC, never both), so an HS256 token signed with a public key as the secret is
    /// refused by an asymmetric issuer.
    /// </remarks>
    public ClaimsPrincipal? GetPrincipalFromExpiredToken(string token)
    {
        var tokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
#pragma warning disable CA5404 // ValidateLifetime=false is intentional - we need to read claims from expired tokens for refresh
            ValidateLifetime = false,
#pragma warning restore CA5404
            ValidIssuer = _jwtSettings.Issuer,
            ValidAudience = _jwtSettings.Audience,
            IssuerSigningKey = _validationKey,
            IssuerSigningKeys = _additionalValidationKeys,
            ValidAlgorithms = _validationAlgorithms,
        };

        var tokenHandler = new JwtSecurityTokenHandler();

        try
        {
            var principal = tokenHandler.ValidateToken(token, tokenValidationParameters, out var securityToken);

            if (securityToken is not JwtSecurityToken jwtSecurityToken ||
                !_validationAlgorithms.Contains(jwtSecurityToken.Header.Alg, StringComparer.Ordinal))
            {
                return null;
            }

            return principal;
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            // The ordinary rejections (bad signature, wrong issuer or audience, malformed input):
            // a client presenting a bad token is not an event worth a log line.
            return null;
        }
#pragma warning disable CA1031 // Fail closed: an unexpected validation fault is a refusal, logged so it does not hide behind an ordinary 401
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Anything else is a fault in the validation path rather than a bad token. Still a
            // refusal (fail closed), but logged so it does not hide behind an ordinary 401.
            LogUnexpectedValidationFailure(_logger, ex);
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // The cache first, so no provider over a released key outlives it.
        (_ownedCryptoProviderFactory?.CryptoProviderCache as IDisposable)?.Dispose();
        _ownedSigningKey?.Dispose();
        _ownedValidationKey?.Dispose();
    }

    private static (SigningCredentials Signing, SecurityKey Validation) BuildHmacCredentials(JwtSettings jwtSettings)
    {
        // SecretForKey is Base64-encoded to safely store arbitrary bytes in JSON/env config. The one
        // decode-and-length check JwtSettings validation applies at startup.
        var symmetricKey = new SymmetricSecurityKey(JwtSettings.DecodeHmacSigningKey(jwtSettings.SecretForKey));
        var signing = new SigningCredentials(symmetricKey, SecurityAlgorithms.HmacSha256);
        return (signing, symmetricKey);
    }

    private static (SigningCredentials Signing, SecurityKey Validation, AsymmetricAlgorithm SigningKey, AsymmetricAlgorithm ValidationKey) BuildAsymmetricCredentials(
        JwtSettings jwtSettings,
        string keyId,
        CryptoProviderFactory cryptoProviderFactory)
    {
        var algorithm = jwtSettings.SigningAlgorithm;
        var usesEcKey = JwtAlgorithms.UsesEcKey(algorithm);
        var privateKeyPem = usesEcKey ? jwtSettings.EcPrivateKeyPem : jwtSettings.RsaPrivateKeyPem;
        var publicKeyPem = usesEcKey ? jwtSettings.EcPublicKeyPem : jwtSettings.RsaPublicKeyPem;

        if (string.IsNullOrWhiteSpace(privateKeyPem))
        {
            throw new InvalidOperationException(
                $"JwtSettings.{(usesEcKey ? nameof(JwtSettings.EcPrivateKeyPem) : nameof(JwtSettings.RsaPrivateKeyPem))} is required when SigningAlgorithm is {algorithm}.");
        }

        var signingKeyMaterial = ImportKey(usesEcKey, privateKeyPem);
        try
        {
            // The key id travels into every token's `kid` header, and it is the same value
            // RsaJwksProvider stamps on the key it publishes at /.well-known/jwks.json. A validator
            // fetching that document can then select the key by name; without a kid it has to try
            // every published key, which silently stops working the moment a rotation publishes two.
            var signingKey = WrapKey(signingKeyMaterial, keyId, cryptoProviderFactory);
            var signingCredentials = new SigningCredentials(signingKey, JwtAlgorithms.ToSecurityAlgorithm(algorithm));

            // Validation key: prefer the configured public key. Fall back to deriving the
            // public key from the private key parameters so issuers without an explicit
            // public key still self-validate (refresh-token flow).
            var validationKeyMaterial = string.IsNullOrWhiteSpace(publicKeyPem)
                ? PublicHalfOf(signingKeyMaterial)
                : ImportKey(usesEcKey, publicKeyPem);
            try
            {
                // Same key id on the validation key: the refresh flow validates this service's own
                // tokens, and a key whose id matches the token's kid resolves on the first attempt
                // instead of falling through the "try every configured key" path.
                var validationKey = WrapKey(validationKeyMaterial, keyId, cryptoProviderFactory);
                return (signingCredentials, validationKey, signingKeyMaterial, validationKeyMaterial);
            }
            catch
            {
                validationKeyMaterial.Dispose();
                throw;
            }
        }
        catch
        {
            signingKeyMaterial.Dispose();
            throw;
        }
    }

    private static AsymmetricAlgorithm ImportKey(bool usesEcKey, string pem) =>
        usesEcKey ? JwtKeyMaterial.ImportP384(pem) : JwtKeyMaterial.ImportRsa(pem);

    // Signing (SigningCredentials falls back to its key's factory) and validation (the handler uses the
    // key's factory when the parameters name none) both go through the factory set here.
    private static AsymmetricSecurityKey WrapKey(AsymmetricAlgorithm keyMaterial, string keyId, CryptoProviderFactory cryptoProviderFactory) => keyMaterial switch
    {
        ECDsa ecdsa => new ECDsaSecurityKey(ecdsa) { KeyId = keyId, CryptoProviderFactory = cryptoProviderFactory },
        RSA rsa => new RsaSecurityKey(rsa) { KeyId = keyId, CryptoProviderFactory = cryptoProviderFactory },
        _ => throw new NotSupportedException($"Unsupported key type {keyMaterial.GetType().Name}."),
    };

    private static AsymmetricAlgorithm PublicHalfOf(AsymmetricAlgorithm keyMaterial) => keyMaterial switch
    {
        ECDsa ecdsa => ECDsa.Create(ecdsa.ExportParameters(includePrivateParameters: false)),
        RSA rsa => RSA.Create(rsa.ExportParameters(includePrivateParameters: false)),
        _ => throw new NotSupportedException($"Unsupported key type {keyMaterial.GetType().Name}."),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Expired-token validation failed with an unexpected exception; the token is refused as if it were invalid.")]
    private static partial void LogUnexpectedValidationFailure(ILogger logger, Exception exception);
}
