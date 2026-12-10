using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Cryptography;

/// <summary>
/// Runs the cryptography-usage rule (<see cref="CryptographyUsageTestsBase"/>) over MMCA.Common's own
/// assemblies with the framework's reviewed set of key-holding types. A new entry here is a new key
/// use: review it before adding it.
/// </summary>
public sealed class CryptographyUsageTests : CryptographyUsageTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

    protected override IReadOnlyCollection<string> AllowedCryptographyUsers { get; } =
    [
        // JWT signing and validation keys: the PEM-by-algorithm loader (linked into Infrastructure and
        // API), the issuer that owns its key instances, and the JWKS publisher.
        "MMCA.Common.Auth.JwtKeyMaterial",
        "MMCA.Common.Infrastructure.Auth.TokenService",
        "MMCA.Common.Infrastructure.Auth.RsaJwksProvider",

        // PBKDF2 password hashing.
        "MMCA.Common.Infrastructure.Auth.PasswordHasher",

        // RFC 6238 TOTP second factor (HMAC-SHA1 is the algorithm authenticator apps implement).
        "MMCA.Common.Infrastructure.Auth.TwoFactor.Totp",

        // Webhook payload signatures (HMAC-SHA256).
        "MMCA.Common.Application.Webhooks.Delivery.WebhookSignature",

        // Origin signatures on the broker, outbox and internal-command hops (HMAC-SHA256, STRIDE-S-001/T-001).
        "MMCA.Common.Infrastructure.Messaging.OriginSigning.OriginSigner",

        // Column encryption at rest (AES-GCM).
        "MMCA.Common.Infrastructure.Persistence.Encryption.EncryptedStringConverter",
    ];
}
