namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Fitness function: key-holding cryptography (RSA, ECDSA, ECDH, DSA, the HMAC family, the AES family,
/// AES-GCM, ChaCha20-Poly1305, PBKDF2 and certificate private-key access) is referenced only by the
/// types a repo lists in <see cref="AllowedCryptographyUsers"/>. A type outside the list that names one
/// fails with the type and the primitive, so the inventory of key uses (what to revisit when an
/// algorithm or key size must change) cannot drift. <c>RandomNumberGenerator</c> and SHA-2 hashing
/// are not restricted. Rule body: <see cref="ArchitectureRules.CryptographyStaysInAllowlistedTypes"/>.
/// <para>
/// Adoption: subclass, run once with an empty list, review each reported type, and list the ones
/// whose use is deliberate.
/// </para>
/// </summary>
public abstract class CryptographyUsageTestsBase
{
    /// <summary>Gets the repo's architecture map; every distinct assembly in it is scanned.</summary>
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// Gets the type full names (reflection spelling, <c>Namespace.Outer+Inner</c>) permitted to reference
    /// the restricted primitives. An entry also covers the types nested in it.
    /// </summary>
    protected abstract IReadOnlyCollection<string> AllowedCryptographyUsers { get; }

    [Fact]
    public void Cryptographic_primitives_are_referenced_only_by_allowlisted_types() =>
        ArchitectureRules.CryptographyStaysInAllowlistedTypes(Map, AllowedCryptographyUsers);
}
