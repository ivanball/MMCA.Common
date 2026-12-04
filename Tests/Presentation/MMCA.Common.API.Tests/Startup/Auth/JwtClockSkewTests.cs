using System.Net;
using AwesomeAssertions;
using MMCA.Common.Infrastructure.Auth;
using static MMCA.Common.API.Tests.Startup.Auth.JwtSigningTestSupport;

namespace MMCA.Common.API.Tests.Startup.Auth;

/// <summary>
/// Clock skew (security spec 2026-12-03, B3): every bearer validator the framework configures allows
/// 30 seconds past expiry instead of the library's five minutes, so a token 60 seconds past its
/// <c>exp</c> is refused. Covers the in-process validator on both key families and the JWKS-forwarded
/// validator; the gRPC service-token validator is covered by
/// <c>ServiceTokenAuthenticationTests.ServiceTokenExpiredAMinuteAgo_OnAnInternalCallerEndpoint_IsRejected</c>.
/// </summary>
public sealed class JwtClockSkewTests
{
    private static readonly TimeSpan SixtySeconds = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(JwtSigningAlgorithm.RS256)]
    [InlineData(JwtSigningAlgorithm.HS256)]
    public async Task TokenSixtySecondsPastExpiry_IsRefusedInProcess(JwtSigningAlgorithm algorithm)
    {
        var token = MintToken(algorithm, expiredBy: SixtySeconds);

        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(algorithm));
        var (status, _) = await ProbeAsync(host, token);

        status.Should().Be(HttpStatusCode.Unauthorized, "60 s past expiry is outside a 30 s skew");
    }

    [Fact]
    public async Task TokenSixtySecondsPastExpiry_IsRefusedThroughJwksForwarding()
    {
        var token = MintToken(JwtSigningAlgorithm.RS256, Rsa3072A, keyId: "current", expiredBy: SixtySeconds);

        using var identity = await StartIdentityHostAsync(
            IssuerSettings(JwtSigningAlgorithm.RS256, Rsa3072A),
            new JwksSettings { Enabled = true, KeyId = "current", RsaPublicKeyPem = Rsa3072A.PublicKeyPem });
        using var service = await StartForwardedValidatorAsync(identity);
        var (status, _) = await ProbeAsync(service, token);

        status.Should().Be(HttpStatusCode.Unauthorized, "60 s past expiry is outside a 30 s skew");
    }

    // Control: the same host accepts a token inside the skew, so the refusal above is the skew
    // window and not some other rejection of a back-dated token.
    [Fact]
    public async Task TokenTenSecondsPastExpiry_IsStillAcceptedInProcess()
    {
        var token = MintToken(JwtSigningAlgorithm.RS256, expiredBy: TimeSpan.FromSeconds(10));

        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(JwtSigningAlgorithm.RS256));
        var (status, body) = await ProbeAsync(host, token);

        status.Should().Be(HttpStatusCode.OK, $"10 s past expiry is inside a 30 s skew ({body})");
    }
}
