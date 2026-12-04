using System.Net;
using AwesomeAssertions;
using MMCA.Common.Infrastructure.Auth;
using static MMCA.Common.API.Tests.Startup.Auth.JwtSigningTestSupport;

namespace MMCA.Common.API.Tests.Startup.Auth;

/// <summary>
/// Signing algorithm as a property of the key (security spec 2026-12-03, B1): a token the framework's
/// issuer signs with RS256, PS256 or ES384 validates both in-process (<c>AddCommonAuthentication</c>)
/// and in a service that discovers the keys through the Identity host's JWKS document
/// (<c>AddForwardedJwtBearer</c>); the asymmetric and HMAC validators never accept each other's
/// algorithm; and a rotation that changes the algorithm keeps the previous key's tokens valid.
/// Every key is generated at test time; every request goes through a real bearer handler.
/// </summary>
public sealed class JwtSigningAlgorithmValidationTests
{
    public static TheoryData<JwtSigningAlgorithm> AsymmetricAlgorithms =>
    [
        JwtSigningAlgorithm.RS256,
        JwtSigningAlgorithm.PS256,
        JwtSigningAlgorithm.ES384,
    ];

    // -- B1: each asymmetric algorithm validates in-process --
    [Theory]
    [MemberData(nameof(AsymmetricAlgorithms))]
    public async Task TokenSignedWithEachAsymmetricAlgorithm_ValidatesInProcess(JwtSigningAlgorithm algorithm)
    {
        var token = MintToken(algorithm);
        HeaderAlg(token).Should().Be(JoseName(algorithm), "the issuer signs with the configured algorithm");

        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(algorithm));
        var (status, body) = await ProbeAsync(host, token);

        status.Should().Be(HttpStatusCode.OK, $"a {algorithm} token from the framework issuer must validate in-process ({body})");
    }

    // -- B1: each asymmetric algorithm validates through JWKS-forwarded validation --
    [Theory]
    [MemberData(nameof(AsymmetricAlgorithms))]
    public async Task TokenSignedWithEachAsymmetricAlgorithm_ValidatesThroughJwksForwarding(JwtSigningAlgorithm algorithm)
    {
        var key = DefaultKeyFor(algorithm);
        var token = MintToken(algorithm, key, keyId: "current");
        var jwks = algorithm == JwtSigningAlgorithm.ES384
            ? new JwksSettings { Enabled = true, KeyId = "current", EcPublicKeyPem = key.PublicKeyPem }
            : new JwksSettings { Enabled = true, KeyId = "current", RsaPublicKeyPem = key.PublicKeyPem };

        using var identity = await StartIdentityHostAsync(IssuerSettings(algorithm, key), jwks);
        using var service = await StartForwardedValidatorAsync(identity);
        var (status, body) = await ProbeAsync(service, token);

        status.Should().Be(HttpStatusCode.OK, $"a {algorithm} token must validate against the published JWKS key ({body})");
    }

    // -- B1: an HS256 token is refused by an asymmetric validator --
    [Theory]
    [MemberData(nameof(AsymmetricAlgorithms))]
    public async Task Hs256TokenForgedWithThePublicKey_IsRefusedInProcess(JwtSigningAlgorithm algorithm)
    {
        var key = DefaultKeyFor(algorithm);
        var forged = MintHs256Token(Utf8(key.PublicKeyPem));

        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(algorithm, key));
        var (status, _) = await ProbeAsync(host, forged);

        status.Should().Be(HttpStatusCode.Unauthorized, "an asymmetric validator never accepts HS256");
    }

    [Fact]
    public async Task Hs256Token_IsRefusedByTheForwardedValidator()
    {
        var key = Rsa3072A;
        using var identity = await StartIdentityHostAsync(
            IssuerSettings(JwtSigningAlgorithm.RS256, key),
            new JwksSettings { Enabled = true, KeyId = "current", RsaPublicKeyPem = key.PublicKeyPem });
        using var service = await StartForwardedValidatorAsync(identity);

        var (forgedStatus, _) = await ProbeAsync(service, MintHs256Token(Utf8(key.PublicKeyPem)));
        var (hmacStatus, _) = await ProbeAsync(service, MintToken(JwtSigningAlgorithm.HS256));

        forgedStatus.Should().Be(HttpStatusCode.Unauthorized, "the JWKS path accepts only the asymmetric algorithms");
        hmacStatus.Should().Be(HttpStatusCode.Unauthorized, "an HMAC token never validates against a published key set");
    }

    // -- B1: and vice versa, an asymmetric token is refused by the HMAC validator --
    [Theory]
    [MemberData(nameof(AsymmetricAlgorithms))]
    public async Task AsymmetricToken_IsRefusedByTheHmacValidator(JwtSigningAlgorithm algorithm)
    {
        var token = MintToken(algorithm);

        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(JwtSigningAlgorithm.HS256));
        var (status, _) = await ProbeAsync(host, token);

        status.Should().Be(HttpStatusCode.Unauthorized, $"the HMAC validator accepts HS256 only, never {algorithm}");
    }

    [Fact]
    public async Task Hs256Token_ValidatesAtTheHmacValidator()
    {
        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(JwtSigningAlgorithm.HS256));
        var (status, body) = await ProbeAsync(host, MintToken(JwtSigningAlgorithm.HS256));

        status.Should().Be(HttpStatusCode.OK, $"the HMAC path still validates its own HS256 tokens ({body})");
    }

    // -- B1: rotation RS256 current -> PS256 current with the RS256 key kept as an additional key --
    [Fact]
    public async Task RotationFromRs256ToPs256_InProcess_ValidatesTokensFromBothKeys()
    {
        var (oldToken, newToken) = MintRotationTokens();
        HeaderAlg(oldToken).Should().Be("RS256");
        HeaderAlg(newToken).Should().Be("PS256");

        var config = LocalValidatorConfig(JwtSigningAlgorithm.PS256, Rsa3072B);
        config["Jwks:KeyId"] = "new";
        config["Jwks:AdditionalKeys:0:KeyId"] = "old";
        config["Jwks:AdditionalKeys:0:Algorithm"] = "RS256";
        config["Jwks:AdditionalKeys:0:RsaPublicKeyPem"] = Rsa3072A.PublicKeyPem;

        using var host = await StartLocalValidatorAsync(config);
        var (oldStatus, oldBody) = await ProbeAsync(host, oldToken);
        var (newStatus, newBody) = await ProbeAsync(host, newToken);

        oldStatus.Should().Be(HttpStatusCode.OK, $"the previous RS256 key stays a validation key ({oldBody})");
        newStatus.Should().Be(HttpStatusCode.OK, $"the new PS256 key signs current tokens ({newBody})");
    }

    [Fact]
    public async Task RotationFromRs256ToPs256_ThroughJwksForwarding_ValidatesTokensFromBothKeys()
    {
        var (oldToken, newToken) = MintRotationTokens();

        using var identity = await StartIdentityHostAsync(
            IssuerSettings(JwtSigningAlgorithm.PS256, Rsa3072B),
            new JwksSettings
            {
                Enabled = true,
                KeyId = "new",
                RsaPublicKeyPem = Rsa3072B.PublicKeyPem,
                AdditionalKeys = [RotatedOutKey()],
            });
        using var service = await StartForwardedValidatorAsync(identity);
        var (oldStatus, oldBody) = await ProbeAsync(service, oldToken);
        var (newStatus, newBody) = await ProbeAsync(service, newToken);

        oldStatus.Should().Be(HttpStatusCode.OK, $"the JWKS document still publishes the previous RS256 key ({oldBody})");
        newStatus.Should().Be(HttpStatusCode.OK, $"the JWKS document publishes the new PS256 key ({newBody})");
    }

    private static JwksAdditionalKey RotatedOutKey() => new()
    {
        KeyId = "old",
        Algorithm = JwtSigningAlgorithm.RS256,
        RsaPublicKeyPem = Rsa3072A.PublicKeyPem,
    };

    private static (string OldToken, string NewToken) MintRotationTokens() =>
    (
        MintToken(JwtSigningAlgorithm.RS256, Rsa3072A, keyId: "old"),
        MintToken(JwtSigningAlgorithm.PS256, Rsa3072B, keyId: "new", additionalKeys: [RotatedOutKey()])
    );
}
