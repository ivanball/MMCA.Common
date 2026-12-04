using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Auth;
using static MMCA.Common.API.Tests.Startup.Auth.JwtSigningTestSupport;

namespace MMCA.Common.API.Tests.Startup.Auth;

/// <summary>
/// Key-size floor (security spec 2026-12-03, B2): outside Development, host startup refuses an RSA key
/// under <c>Jwt:MinimumRsaKeySizeBits</c> (default 3072) for signing, validation or any JWKS key, and
/// any EC key not on P-384, with a failure naming the setting; in Development the same shortfall logs
/// one warning and the host starts. The host is a real <c>HostBuilder</c> start with
/// <c>AddCommonAuthentication</c>, so the failure is the one <c>ValidateOnStart</c> raises.
/// </summary>
public sealed class JwtKeyStrengthStartupTests
{
    private const string FloorSetting = "Jwt:MinimumRsaKeySizeBits";

    [Fact]
    public async Task Rsa2048SigningKey_InProduction_FailsStartupNamingTheFloorSetting()
    {
        var failure = await StartupFailureAsync(LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa2048));

        failure.Should().NotBeNull("a 2048-bit key is below the default 3072-bit floor outside Development");
        AllMessages(failure!).Should().Contain(FloorSetting);
        AllMessages(failure!).Should().Contain(nameof(OptionsValidationException));
    }

    [Fact]
    public async Task Rsa2048ValidationKeyOnly_InProduction_FailsStartupNamingTheFloorSetting()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwt:RsaPublicKeyPem"] = Rsa2048.PublicKeyPem;

        var failure = await StartupFailureAsync(config);

        failure.Should().NotBeNull("the validation key is held to the same floor as the signing key");
        AllMessages(failure!).Should().Contain(FloorSetting);
        AllMessages(failure!).Should().Contain("Jwt:RsaPublicKeyPem");
    }

    [Fact]
    public async Task Rsa3072Key_InProduction_Starts()
    {
        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A));
        var (status, body) = await ProbeAsync(host, MintToken(JwtSigningAlgorithm.RS256, Rsa3072A));

        status.Should().Be(HttpStatusCode.OK, $"a 3072-bit key meets the floor and its tokens validate ({body})");
    }

    [Fact]
    public async Task Rsa2048Key_InDevelopment_StartsAndLogsOneWarning()
    {
        using var logs = new CapturingLoggerProvider();

        using var host = await StartLocalValidatorAsync(
            LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa2048),
            Environments.Development,
            logs);

        var warnings = logs.Entries
            .Where(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("2048", StringComparison.Ordinal))
            .ToList();
        warnings.Should().ContainSingle("Development downgrades the floor to exactly one warning");
        logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task Rsa2048JwksAdditionalKey_InProduction_FailsStartupNamingTheFloorSetting()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwks:AdditionalKeys:0:KeyId"] = "previous";
        config["Jwks:AdditionalKeys:0:RsaPublicKeyPem"] = Rsa2048.PublicKeyPem;

        var failure = await StartupFailureAsync(config, bindJwksOptions: true);

        failure.Should().NotBeNull("every JWKS key is held to the floor");
        AllMessages(failure!).Should().Contain(FloorSetting);
    }

    [Fact]
    public async Task Rsa2048JwksCurrentKey_InProduction_FailsStartupNamingTheFloorSetting()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwks:Enabled"] = "true";
        config["Jwks:RsaPublicKeyPem"] = Rsa2048.PublicKeyPem;

        var failure = await StartupFailureAsync(config, bindJwksOptions: true);

        failure.Should().NotBeNull("the published current key is held to the floor");
        AllMessages(failure!).Should().Contain(FloorSetting);
    }

    [Fact]
    public async Task FloorSetBelow2048_IsRejected()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config[FloorSetting] = "1024";

        var failure = await StartupFailureAsync(config);

        failure.Should().NotBeNull("values below 2048 are rejected");
        AllMessages(failure!).Should().Contain(nameof(JwtSettings.MinimumRsaKeySizeBits));
    }

    [Fact]
    public async Task FloorLoweredTo2048_AcceptsA2048BitKeyInProduction()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa2048);
        config[FloorSetting] = "2048";

        using var host = await StartLocalValidatorAsync(config);

        host.Should().NotBeNull("the floor is the setting's value, not a constant");
    }

    [Fact]
    public async Task EcP256Key_InProduction_IsRefused()
    {
        var failure = await StartupFailureAsync(LocalValidatorConfig(JwtSigningAlgorithm.ES384, EcP256));

        failure.Should().NotBeNull("ES384 accepts only a P-384 key");
        AllMessages(failure!).Should().Contain("P-384");
    }

    [Fact]
    public async Task EcP256JwksAdditionalKey_InProduction_IsRefused()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwks:AdditionalKeys:0:KeyId"] = "ec-previous";
        config["Jwks:AdditionalKeys:0:Algorithm"] = "ES384";
        config["Jwks:AdditionalKeys:0:EcPublicKeyPem"] = EcP256.PublicKeyPem;

        var failure = await StartupFailureAsync(config, bindJwksOptions: true);

        failure.Should().NotBeNull("an EC JWKS key not on P-384 is refused");
        AllMessages(failure!).Should().Contain("P-384");
    }

    [Fact]
    public async Task EcP384Key_InProduction_IsAccepted()
    {
        using var host = await StartLocalValidatorAsync(LocalValidatorConfig(JwtSigningAlgorithm.ES384, EcP384));
        var (status, body) = await ProbeAsync(host, MintToken(JwtSigningAlgorithm.ES384, EcP384));

        status.Should().Be(HttpStatusCode.OK, $"a P-384 key meets the floor and its tokens validate ({body})");
    }

    private static async Task<Exception?> StartupFailureAsync(
        Dictionary<string, string?> config,
        bool bindJwksOptions = false)
    {
        try
        {
            using var host = await StartLocalValidatorAsync(config, Environments.Production, bindJwksOptions: bindJwksOptions);
            return null;
        }
#pragma warning disable CA1031 // The test inspects whatever startup threw.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return ex;
        }
    }
}
