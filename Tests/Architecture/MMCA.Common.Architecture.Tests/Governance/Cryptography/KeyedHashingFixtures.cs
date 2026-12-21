using System.Security.Cryptography;

namespace MMCA.Common.Architecture.Tests.Governance.Cryptography;

// Compiled-in fixtures for KeyedHashingRuleTests: keyed hashing reached through IncrementalHash and
// CryptographicOperations, which name no restricted type, so only a member-level read of the method
// bodies can see the key. CommonArchitectureMap does not list this test assembly, so Common's own
// CryptographyUsageTests never scans these types.

/// <summary>Computes an HMAC through <c>IncrementalHash.CreateHMAC</c>.</summary>
internal sealed class PlantedIncrementalHmacFixture
{
    public byte[] Mac(byte[] key, byte[] data)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(data);
        return hmac.GetHashAndReset();
    }
}

/// <summary>Computes an HMAC through the one-shot <c>CryptographicOperations.HmacData</c>.</summary>
internal sealed class PlantedHmacDataFixture
{
    public byte[] Mac(byte[] key, byte[] data) =>
        CryptographicOperations.HmacData(HashAlgorithmName.SHA256, key, data);
}

/// <summary>
/// Computes an HMAC over a stream through <c>CryptographicOperations.HmacDataAsync</c>, awaited, so the
/// call sits in the compiler-generated state machine and must still be attributed to this type.
/// </summary>
internal sealed class PlantedHmacDataAsyncFixture
{
    public async Task<byte[]> MacAsync(byte[] key, Stream source, CancellationToken cancellationToken) =>
        await CryptographicOperations.HmacDataAsync(HashAlgorithmName.SHA256, key, source, cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>Computes an HMAC into a caller buffer through <c>CryptographicOperations.TryHmacData</c>.</summary>
internal sealed class PlantedTryHmacDataFixture
{
    public bool TryMac(byte[] key, byte[] data, byte[] destination) =>
        CryptographicOperations.TryHmacData(HashAlgorithmName.SHA256, key, data, destination, out _);
}

/// <summary>Hashes through <c>IncrementalHash.CreateHash</c>: no key, so not restricted.</summary>
internal sealed class IncrementalHashOnlyFixture
{
    public byte[] Digest(byte[] data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data);
        return hash.GetHashAndReset();
    }
}

/// <summary>Compares in constant time through <c>CryptographicOperations.FixedTimeEquals</c>: no key, so not restricted.</summary>
internal sealed class FixedTimeEqualsOnlyFixture
{
    public bool Same(byte[] left, byte[] right) => CryptographicOperations.FixedTimeEquals(left, right);
}

/// <summary>A keyed-hashing user that a test allowlists.</summary>
internal sealed class AllowlistedKeyedHashFixture
{
    public byte[] Mac(byte[] key, byte[] data)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, key);
        hmac.AppendData(data);
        return hmac.GetHashAndReset();
    }
}

#if NET11_0_OR_GREATER
/// <summary>Verifies an HMAC through <c>CryptographicOperations.VerifyHmac</c> (net11 and later).</summary>
internal sealed class PlantedVerifyHmacFixture
{
    public bool Check(byte[] key, byte[] data, byte[] mac) =>
        CryptographicOperations.VerifyHmac(HashAlgorithmName.SHA256, key, data, mac);
}

/// <summary>Verifies an HMAC over a stream through <c>CryptographicOperations.VerifyHmacAsync</c> (net11 and later), awaited.</summary>
internal sealed class PlantedVerifyHmacAsyncFixture
{
    public async Task<bool> CheckAsync(byte[] key, Stream source, byte[] mac, CancellationToken cancellationToken) =>
        await CryptographicOperations.VerifyHmacAsync(HashAlgorithmName.SHA256, key, source, mac, cancellationToken)
            .ConfigureAwait(false);
}
#endif
