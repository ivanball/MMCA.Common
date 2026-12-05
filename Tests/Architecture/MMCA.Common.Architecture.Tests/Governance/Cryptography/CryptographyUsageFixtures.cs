using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MMCA.Common.Architecture.Tests.Governance.Cryptography;

// Compiled-in fixtures for CryptographyUsageRuleTests: the cryptography-usage rule reads metadata and
// IL, so its behavior is pinned against real compiled shapes rather than against a reading of the rule.

/// <summary>Signs with RSA: the planted key use outside any allowlist.</summary>
internal sealed class PlantedRsaSignerFixture
{
    public byte[] Sign(byte[] data)
    {
        using var rsa = RSA.Create(3072);
        return rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }
}

/// <summary>Seals with AES-GCM.</summary>
internal sealed class PlantedAesGcmFixture
{
    public void Seal(byte[] key, byte[] nonce, byte[] plaintext, byte[] ciphertext, byte[] tag)
    {
        using var aes = new AesGcm(key, tagSizeInBytes: 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
    }
}

/// <summary>Computes an HMAC through the one-shot static.</summary>
internal sealed class PlantedHmacFixture
{
    public byte[] Mac(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);
}

/// <summary>Loads a certificate together with its private key.</summary>
internal sealed class PlantedCertificateKeyFixture
{
    public X509Certificate2 Load(string certificatePath, string keyPath) =>
        X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
}

/// <summary>Uses ECDSA only inside a lambda, whose body the compiler moves into a nested type.</summary>
internal sealed class PlantedLambdaEcdsaFixture
{
    public Func<int> KeySize() => () =>
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        return ecdsa.KeySize;
    };
}

/// <summary>Hashes and draws random bytes only: neither is restricted.</summary>
internal sealed class HashingOnlyFixture
{
    public byte[] Digest(byte[] data) => SHA256.HashData(data);

    public byte[] Nonce() => RandomNumberGenerator.GetBytes(16);
}

/// <summary>An RSA user whose allowlist entry also covers its nested ECDSA user.</summary>
internal sealed class AllowlistedKeyOwnerFixture
{
    public int RsaKeySize()
    {
        using var rsa = RSA.Create();
        return rsa.KeySize;
    }

    public sealed class NestedEcdsaUser
    {
        public int EcdsaKeySize()
        {
            using var ecdsa = ECDsa.Create();
            return ecdsa.KeySize;
        }
    }
}

/// <summary>Derives a key with HKDF: a key derivation function, restricted like PBKDF2.</summary>
internal sealed class PlantedHkdfFixture
{
    public byte[] Derive(byte[] secret) => HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, outputLength: 32);
}

/// <summary>Names the post-quantum ML-DSA signature type.</summary>
internal sealed class PlantedMlDsaFixture
{
    public bool Available() => MLDsa.IsSupported;
}

/// <summary>Reads a certificate's ML-DSA private key.</summary>
internal sealed class PlantedMlDsaCertificateKeyFixture
{
    public bool HasKey(X509Certificate2 certificate)
    {
        // The getter is still marked for evaluation (SYSLIB5006) on net10.0; the rule only reads the call.
#pragma warning disable SYSLIB5006
        using var key = certificate.GetMLDsaPrivateKey();
#pragma warning restore SYSLIB5006
        return key is not null;
    }
}
