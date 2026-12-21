namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Fitness function: key-holding cryptography (RSA, ECDSA, ECDH, DSA, the HMAC and KMAC families, the
/// AES family, AES-GCM, ChaCha20-Poly1305, PBKDF2, HKDF, the post-quantum ML-KEM, ML-DSA, SLH-DSA and
/// Composite ML-DSA key types, certificate private-key access, and keyed hashing through
/// <c>IncrementalHash.CreateHMAC</c> or the <c>CryptographicOperations</c> HMAC one-shots) is
/// referenced only by the types a repo lists in <see cref="AllowedCryptographyUsers"/>. A type outside
/// the list that names one fails with the type and the primitive, so the inventory of key uses (what to
/// revisit when an algorithm or key size must change) cannot drift; an entry that names no scanned type
/// fails as stale, so the list cannot rot either. <c>RandomNumberGenerator</c>, SHA-2 hashing and the
/// keyless members of <c>IncrementalHash</c> and <c>CryptographicOperations</c> (<c>CreateHash</c>,
/// <c>FixedTimeEquals</c>) are not restricted. Rule body:
/// <see cref="ArchitectureRules.CryptographyStaysInAllowlistedTypes"/>.
/// <para>
/// Scope: a map that declares business modules is scanned over its module layers only, so a consumer
/// lists its own key-holding types and never the framework's (MMCA.Common's own subclass inventories
/// those). A map without modules is scanned over every layer.
/// </para>
/// <para>
/// Adoption: subclass, run once with an empty list, review each reported type, and list the ones
/// whose use is deliberate. A repo whose modules hold no key keeps the list empty.
/// </para>
/// </summary>
public abstract class CryptographyUsageTestsBase
{
    /// <summary>
    /// Gets the repo's architecture map: its module layers are scanned, or every layer when it declares
    /// no module.
    /// </summary>
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// Gets the type full names (reflection spelling, <c>Namespace.Outer+Inner</c>) permitted to reference
    /// the restricted primitives. An entry also covers the types nested in it, and must name a scanned
    /// type.
    /// </summary>
    protected abstract IReadOnlyCollection<string> AllowedCryptographyUsers { get; }

    [Fact]
    public void Cryptographic_primitives_are_referenced_only_by_allowlisted_types() =>
        ArchitectureRules.CryptographyStaysInAllowlistedTypes(Map, AllowedCryptographyUsers);
}
