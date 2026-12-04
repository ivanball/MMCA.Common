using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.API.Startup.Endpoints;
using MMCA.Common.API.Tests.Startup.Auth;
using MMCA.Common.Infrastructure.Auth;
using static MMCA.Common.API.Tests.Startup.Auth.JwtSigningTestSupport;

namespace MMCA.Common.API.Tests.Startup.Endpoints;

/// <summary>
/// The published key set carries each key's own algorithm (security spec 2026-12-03, B1): a JWKS
/// holding one RSA key and one EC key publishes both, each with the right <c>alg</c>, <c>kty</c> and
/// key-type members (<c>n</c>/<c>e</c> for RSA, <c>crv</c>/<c>x</c>/<c>y</c> for EC) and nothing of
/// the other type. Read over HTTP from the real <c>/.well-known/jwks.json</c> endpoint.
/// </summary>
public sealed class JwksMixedKeyTypeTests
{
    [Fact]
    public async Task RsaCurrentKeyWithEcAdditionalKey_PublishesBothWithTheirOwnAlgorithm()
    {
        var jwt = IssuerSettings(JwtSigningAlgorithm.RS256, Rsa3072A);
        var jwks = new JwksSettings
        {
            Enabled = true,
            KeyId = "rsa-current",
            RsaPublicKeyPem = Rsa3072A.PublicKeyPem,
            AdditionalKeys =
            [
                new JwksAdditionalKey { KeyId = "ec-additional", Algorithm = JwtSigningAlgorithm.ES384, EcPublicKeyPem = EcP384.PublicKeyPem },
            ],
        };

        var keys = await GetKeysAsync(jwt, jwks);

        keys.Should().HaveCount(2);
        AssertRsaKey(keys[0], "rsa-current", "RS256", Rsa3072A);
        AssertEcKey(keys[1], "ec-additional", EcP384);
    }

    [Fact]
    public async Task EcCurrentKeyWithPs256AdditionalKey_PublishesBothWithTheirOwnAlgorithm()
    {
        var jwt = IssuerSettings(JwtSigningAlgorithm.ES384, EcP384);
        var jwks = new JwksSettings
        {
            Enabled = true,
            KeyId = "ec-current",
            EcPublicKeyPem = EcP384.PublicKeyPem,
            AdditionalKeys =
            [
                new JwksAdditionalKey { KeyId = "rsa-additional", Algorithm = JwtSigningAlgorithm.PS256, RsaPublicKeyPem = Rsa3072B.PublicKeyPem },
            ],
        };

        var keys = await GetKeysAsync(jwt, jwks);

        keys.Should().HaveCount(2);
        AssertEcKey(keys[0], "ec-current", EcP384);
        AssertRsaKey(keys[1], "rsa-additional", "PS256", Rsa3072B);
    }

    private static void AssertRsaKey(JsonElement key, string keyId, string alg, TestKeyPair pair)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pair.PublicKeyPem);
        var parameters = rsa.ExportParameters(includePrivateParameters: false);

        key.GetProperty("kid").GetString().Should().Be(keyId);
        key.GetProperty("kty").GetString().Should().Be("RSA");
        key.GetProperty("alg").GetString().Should().Be(alg);
        key.GetProperty("use").GetString().Should().Be("sig");
        key.GetProperty("n").GetString().Should().Be(Base64UrlEncoder.Encode(parameters.Modulus));
        key.GetProperty("e").GetString().Should().Be(Base64UrlEncoder.Encode(parameters.Exponent));
        key.TryGetProperty("crv", out _).Should().BeFalse("an RSA key carries no curve");
        key.TryGetProperty("x", out _).Should().BeFalse();
        key.TryGetProperty("y", out _).Should().BeFalse();
        key.TryGetProperty("d", out _).Should().BeFalse("no private member is ever published");
    }

    private static void AssertEcKey(JsonElement key, string keyId, TestKeyPair pair)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pair.PublicKeyPem);
        var parameters = ecdsa.ExportParameters(includePrivateParameters: false);

        key.GetProperty("kid").GetString().Should().Be(keyId);
        key.GetProperty("kty").GetString().Should().Be("EC");
        key.GetProperty("alg").GetString().Should().Be("ES384");
        key.GetProperty("use").GetString().Should().Be("sig");
        key.GetProperty("crv").GetString().Should().Be("P-384");
        key.GetProperty("x").GetString().Should().Be(Base64UrlEncoder.Encode(parameters.Q.X));
        key.GetProperty("y").GetString().Should().Be(Base64UrlEncoder.Encode(parameters.Q.Y));
        key.TryGetProperty("n", out _).Should().BeFalse("an EC key carries no modulus");
        key.TryGetProperty("e", out _).Should().BeFalse();
        key.TryGetProperty("d", out _).Should().BeFalse("no private member is ever published");
    }

    private static async Task<IReadOnlyList<JsonElement>> GetKeysAsync(JwtSettings jwt, JwksSettings jwks)
    {
        using IHost host = await StartIdentityHostAsync(jwt, jwks);
        using HttpClient client = host.GetTestClient();
        using var response = await client.GetAsync(new Uri(JwksEndpointExtensions.DefaultJwksPath, UriKind.Relative));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return [.. document.RootElement.GetProperty("keys").EnumerateArray().Select(element => element.Clone())];
    }
}
