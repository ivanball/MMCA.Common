using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Infrastructure.Tests.Auth.Signing;

/// <summary>
/// The issuer side of the signing-algorithm change (security spec 2026-12-03, B1 and B2):
/// <see cref="TokenService"/> signs with the configured algorithm (RS256, PS256 or ES384) and stamps the
/// JWKS key id, loads an ES384 key only on P-384, keeps its refresh flow on one algorithm family, and
/// after a rotation that changes the algorithm still accepts a token the previous key signed. Keys are
/// generated at test time.
/// </summary>
public sealed class TokenServiceSigningAlgorithmTests
{
    private const string Issuer = "https://identity.test";
    private const string Audience = "mmca-api";

    private static readonly Lazy<(string Private, string Public)> RsaA = new(() => Rsa(3072));
    private static readonly Lazy<(string Private, string Public)> RsaB = new(() => Rsa(3072));
    private static readonly Lazy<(string Private, string Public)> P384 = new(() => Ec(ECCurve.NamedCurves.nistP384));
    private static readonly Lazy<(string Private, string Public)> P256 = new(() => Ec(ECCurve.NamedCurves.nistP256));

    private static readonly ConcurrentBag<TokenService> LiveIssuers = [];

    public static TheoryData<JwtSigningAlgorithm, string> AsymmetricAlgorithms => new()
    {
        { JwtSigningAlgorithm.RS256, "RS256" },
        { JwtSigningAlgorithm.PS256, "PS256" },
        { JwtSigningAlgorithm.ES384, "ES384" },
    };

    [Theory]
    [MemberData(nameof(AsymmetricAlgorithms))]
    public void Issuer_SignsWithTheConfiguredAlgorithmAndKeyId(JwtSigningAlgorithm algorithm, string expectedAlg)
    {
        var issuer = Create(algorithm, keyId: "kid-1");

        var header = new JwtSecurityTokenHandler().ReadJwtToken(Mint(issuer)).Header;

        header.Alg.Should().Be(expectedAlg);
        header.Kid.Should().Be("kid-1");
    }

    [Theory]
    [MemberData(nameof(AsymmetricAlgorithms))]
    public void RefreshFlow_AcceptsTheIssuersOwnToken(JwtSigningAlgorithm algorithm, string expectedAlg)
    {
        var issuer = Create(algorithm);

        issuer.GetPrincipalFromExpiredToken(Mint(issuer)).Should().NotBeNull(
            $"the refresh flow must read back a {expectedAlg} token this issuer signed");
    }

    [Fact]
    public void Es384WithAP256Key_IsRefusedWhenTheIssuerLoadsIt()
    {
        var act = () => Create(JwtSigningAlgorithm.ES384, ecKey: P256.Value);

        act.Should().Throw<CryptographicException>("ES384 loads only a P-384 key")
            .WithMessage("*P-384*");
    }

    [Fact]
    public void Es384AdditionalJwksKeyOnP256_FailsJwksSettingsValidation()
    {
        var settings = new JwksSettings
        {
            KeyId = "current",
            AdditionalKeys =
            [
                new JwksAdditionalKey { KeyId = "ec-old", Algorithm = JwtSigningAlgorithm.ES384, EcPublicKeyPem = P256.Value.Public },
            ],
        };

        var results = settings.Validate(new ValidationContext(settings)).ToList();

        results.Should().ContainSingle(r => r.ErrorMessage!.Contains("P-384", StringComparison.Ordinal),
            "an EC additional key must be on P-384 to load");
    }

    [Theory]
    [MemberData(nameof(AsymmetricAlgorithms))]
    public void AsymmetricIssuer_RefreshFlowRefusesAnHs256TokenForgedWithItsPublicKey(JwtSigningAlgorithm algorithm, string expectedAlg)
    {
        var issuer = Create(algorithm);
        var publicPem = algorithm == JwtSigningAlgorithm.ES384 ? P384.Value.Public : RsaA.Value.Public;

        var forged = Hs256Token(Encoding.UTF8.GetBytes(publicPem));

        issuer.GetPrincipalFromExpiredToken(forged).Should().BeNull(
            $"a {expectedAlg} issuer validates asymmetric algorithms only");
    }

    [Fact]
    public void HmacIssuer_RefreshFlowRefusesAnRs256Token()
    {
        var hmacIssuer = Create(JwtSigningAlgorithm.HS256);
        var rsaToken = Mint(Create(JwtSigningAlgorithm.RS256));

        hmacIssuer.GetPrincipalFromExpiredToken(rsaToken).Should().BeNull("an HMAC issuer validates HS256 only");
    }

    [Fact]
    public void RotationFromRs256ToPs256_RefreshFlowAcceptsTokensFromBothKeys()
    {
        var oldIssuer = Create(JwtSigningAlgorithm.RS256, rsaKey: RsaA.Value, keyId: "old");
        var rotatedOut = new JwksAdditionalKey
        {
            KeyId = "old",
            Algorithm = JwtSigningAlgorithm.RS256,
            RsaPublicKeyPem = RsaA.Value.Public,
        };
        var newIssuer = Create(JwtSigningAlgorithm.PS256, rsaKey: RsaB.Value, keyId: "new", additionalKeys: [rotatedOut]);

        var oldToken = Mint(oldIssuer);
        var newToken = Mint(newIssuer);

        newIssuer.GetPrincipalFromExpiredToken(oldToken).Should().NotBeNull(
            "a token the previous RS256 key signed stays refreshable while that key is published");
        newIssuer.GetPrincipalFromExpiredToken(newToken).Should().NotBeNull();
    }

    [Fact]
    public void MinimumRsaKeySizeBits_DefaultsTo3072()
        => new JwtSettings().MinimumRsaKeySizeBits.Should().Be(3072);

    [Theory]
    [InlineData(2047, false)]
    [InlineData(1024, false)]
    [InlineData(2048, true)]
    [InlineData(4096, true)]
    public void MinimumRsaKeySizeBits_BelowTwoThousandFortyEight_IsRejected(int value, bool valid)
    {
        var settings = new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.RS256,
            RsaPrivateKeyPem = RsaA.Value.Private,
            Issuer = Issuer,
            Audience = Audience,
            MinimumRsaKeySizeBits = value,
        };

        var results = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(settings, new ValidationContext(settings), results, validateAllProperties: true);

        isValid.Should().Be(valid);
    }

    private static string Mint(TokenService issuer) =>
        issuer.GenerateAccessToken(42, "user@example.test", "Member", "Test User");

    private static string Hs256Token(byte[] secret)
    {
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: [new Claim(JwtRegisteredClaimNames.Sub, "42")],
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(secret), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static (string Private, string Public) Rsa(int bits)
    {
        using var rsa = RSA.Create(bits);
        return (rsa.ExportPkcs8PrivateKeyPem(), rsa.ExportSubjectPublicKeyInfoPem());
    }

    private static (string Private, string Public) Ec(ECCurve curve)
    {
        using var ecdsa = ECDsa.Create(curve);
        return (ecdsa.ExportPkcs8PrivateKeyPem(), ecdsa.ExportSubjectPublicKeyInfoPem());
    }

    // Issuers live for the whole test process, as the singleton a host registers does: the
    // IdentityModel signature-provider cache is keyed by key material, so an issuer disposed mid-test
    // would leave a later issuer over the same key signing through the disposed key instance.
    private static TokenService Create(
        JwtSigningAlgorithm algorithm,
        (string Private, string Public)? rsaKey = null,
        (string Private, string Public)? ecKey = null,
        string keyId = "current",
        IReadOnlyList<JwksAdditionalKey>? additionalKeys = null)
    {
        var rsa = rsaKey ?? RsaA.Value;
        var ec = ecKey ?? P384.Value;
        var settings = new JwtSettings
        {
            SigningAlgorithm = algorithm,
            SecretForKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef-hmac")),
            RsaPrivateKeyPem = rsa.Private,
            RsaPublicKeyPem = rsa.Public,
            EcPrivateKeyPem = ec.Private,
            EcPublicKeyPem = ec.Public,
            Issuer = Issuer,
            Audience = Audience,
        };

        var issuer = new TokenService(
            Options.Create(settings),
            new PermissionRegistryBuilder().Build(),
            TimeProvider.System,
            NullLogger<TokenService>.Instance,
            Options.Create(new JwksSettings { KeyId = keyId, AdditionalKeys = additionalKeys ?? [] }));
        LiveIssuers.Add(issuer);
        return issuer;
    }
}
