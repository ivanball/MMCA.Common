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

    /// <summary>What an app ships in place of a key, to be overridden by user secrets.</summary>
    private const string Placeholder = "SET-VIA-USER-SECRETS";

    /// <summary>Text framed as a key whose content is not one.</summary>
    private const string BrokenPem = "-----BEGIN PUBLIC KEY-----\nbm90IGEga2V5\n-----END PUBLIC KEY-----";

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

    // -- A key that cannot be read --
    // The placeholder an app ships in place of a key, and a key of the other type: neither can sign or
    // verify a token, so a deployed host must not start with one.
    [Theory]
    [InlineData("Jwt:RsaPrivateKeyPem", nameof(Placeholder))]
    [InlineData("Jwt:RsaPrivateKeyPem", nameof(BrokenPem))]
    [InlineData("Jwt:RsaPrivateKeyPem", nameof(EcP384))]
    [InlineData("Jwt:RsaPublicKeyPem", nameof(Placeholder))]
    [InlineData("Jwt:RsaPublicKeyPem", nameof(BrokenPem))]
    [InlineData("Jwt:RsaPublicKeyPem", nameof(EcP384))]
    public async Task UnreadableRsaKey_InProduction_FailsStartupNamingTheSetting(string setting, string content)
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config[setting] = ContentOf(content);

        AssertUnreadable(await StartupFailureAsync(config), setting, ContentOf(content));
    }

    [Theory]
    [InlineData("Jwt:EcPrivateKeyPem", nameof(Placeholder))]
    [InlineData("Jwt:EcPrivateKeyPem", nameof(BrokenPem))]
    [InlineData("Jwt:EcPrivateKeyPem", nameof(Rsa3072A))]
    [InlineData("Jwt:EcPublicKeyPem", nameof(Placeholder))]
    [InlineData("Jwt:EcPublicKeyPem", nameof(BrokenPem))]
    [InlineData("Jwt:EcPublicKeyPem", nameof(Rsa3072A))]
    public async Task UnreadableEcKey_InProduction_FailsStartupNamingTheSetting(string setting, string content)
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.ES384, EcP384);
        config[setting] = ContentOf(content);

        AssertUnreadable(await StartupFailureAsync(config), setting, ContentOf(content));
    }

    [Fact]
    public async Task UnreadableJwksCurrentKey_InProduction_FailsStartupNamingTheSetting()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwks:Enabled"] = "true";
        config["Jwks:RsaPublicKeyPem"] = Placeholder;

        AssertUnreadable(await StartupFailureAsync(config, bindJwksOptions: true), "Jwks:RsaPublicKeyPem", Placeholder);
    }

    // A fresh clone runs in Development with the placeholders still in place.
    [Fact]
    public async Task PlaceholderKeys_InDevelopment_StartAndAreNamedInAWarning()
    {
        using var logs = new CapturingLoggerProvider();
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwt:RsaPrivateKeyPem"] = Placeholder;
        config["Jwt:RsaPublicKeyPem"] = Placeholder;
        config["Jwks:Enabled"] = "true";
        config["Jwks:RsaPublicKeyPem"] = Placeholder;

        using var host = await StartLocalValidatorAsync(config, Environments.Development, logs, bindJwksOptions: true);

        var warnings = logs.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();
        warnings.Should().Contain(message => message.Contains("Jwt:RsaPrivateKeyPem", StringComparison.Ordinal));
        warnings.Should().Contain(message => message.Contains("Jwt:RsaPublicKeyPem", StringComparison.Ordinal));
        warnings.Should().Contain(message => message.Contains("Jwks:RsaPublicKeyPem", StringComparison.Ordinal));
        warnings.Should().NotContain(message => message.Contains(Placeholder, StringComparison.Ordinal), "a setting that may hold a key is never echoed");
    }

    // -- ES384 has one curve --
    // Below the RSA floor a key still signs, so Development accepts it with a warning. An EC key on
    // another curve cannot sign or verify ES384 at all, so there is nothing to accept.
    [Theory]
    [InlineData("Jwt:EcPrivateKeyPem")]
    [InlineData("Jwt:EcPublicKeyPem")]
    public async Task EcP256Key_InDevelopment_FailsStartupNamingTheCurve(string setting)
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.ES384, EcP384);
        config[setting] = setting == "Jwt:EcPrivateKeyPem" ? EcP256.PrivateKeyPem : EcP256.PublicKeyPem;

        var failure = await StartupFailureAsync(config, environmentName: Environments.Development);

        failure.Should().NotBeNull("a P-256 key cannot sign or verify an ES384 token in any environment");
        AllMessages(failure!).Should().Contain(nameof(OptionsValidationException)).And.Contain(setting).And.Contain("P-384");
    }

    [Fact]
    public async Task EcP256JwksCurrentKey_InDevelopment_FailsStartupNamingTheCurve()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.ES384, EcP384);
        config["Jwks:Enabled"] = "true";
        config["Jwks:EcPublicKeyPem"] = EcP256.PublicKeyPem;

        var failure = await StartupFailureAsync(config, bindJwksOptions: true, Environments.Development);

        failure.Should().NotBeNull("a verifier could not use the published key");
        AllMessages(failure!).Should().Contain(nameof(OptionsValidationException)).And.Contain("Jwks:EcPublicKeyPem").And.Contain("P-384");
    }

    // -- Controls: the settings refuse an additional key they cannot load, in every environment --
    [Theory]
    [InlineData("RS256", "RsaPublicKeyPem", "Production")]
    [InlineData("RS256", "RsaPublicKeyPem", "Development")]
    [InlineData("ES384", "EcPublicKeyPem", "Production")]
    [InlineData("ES384", "EcPublicKeyPem", "Development")]
    public async Task UnreadableJwksAdditionalKey_FailsStartup(string algorithm, string member, string environmentName)
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwks:AdditionalKeys:0:KeyId"] = "previous";
        config["Jwks:AdditionalKeys:0:Algorithm"] = algorithm;
        config[$"Jwks:AdditionalKeys:0:{member}"] = BrokenPem;

        AssertUnreadable(await StartupFailureAsync(config, bindJwksOptions: true, environmentName), "AdditionalKeys", BrokenPem);
    }

    [Fact]
    public async Task EcP256JwksAdditionalKey_InDevelopment_FailsStartupNamingTheCurve()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwks:AdditionalKeys:0:KeyId"] = "ec-previous";
        config["Jwks:AdditionalKeys:0:Algorithm"] = "ES384";
        config["Jwks:AdditionalKeys:0:EcPublicKeyPem"] = EcP256.PublicKeyPem;

        var failure = await StartupFailureAsync(config, bindJwksOptions: true, Environments.Development);

        failure.Should().NotBeNull();
        AllMessages(failure!).Should().Contain(nameof(OptionsValidationException)).And.Contain("P-384");
    }

    // -- Controls: a key nothing reads is not judged --
    [Fact]
    public async Task PlaceholderJwksKey_WithPublishingOff_StartsInProduction()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.RS256, Rsa3072A);
        config["Jwks:Enabled"] = "false";
        config["Jwks:RsaPublicKeyPem"] = Placeholder;

        (await StartupFailureAsync(config, bindJwksOptions: true)).Should().BeNull();
    }

    [Fact]
    public async Task PlaceholderRsaKeys_WithASharedSecret_StartInProduction()
    {
        var config = LocalValidatorConfig(JwtSigningAlgorithm.HS256);
        config["Jwt:RsaPrivateKeyPem"] = Placeholder;
        config["Jwt:RsaPublicKeyPem"] = Placeholder;

        (await StartupFailureAsync(config)).Should().BeNull();
    }

    private static string ContentOf(string name) => name switch
    {
        nameof(Placeholder) => Placeholder,
        nameof(BrokenPem) => BrokenPem,
        nameof(EcP384) => EcP384.PrivateKeyPem,
        nameof(Rsa3072A) => Rsa3072A.PrivateKeyPem,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static void AssertUnreadable(Exception? failure, string setting, string value)
    {
        failure.Should().NotBeNull("{0} holds no key a host could use", setting);
        var messages = AllMessages(failure);
        messages.Should().Contain(nameof(OptionsValidationException)).And.Contain(setting);
        messages.Should().NotContain(value, "a setting that may hold a key is never echoed");
        messages.Should().NotContain(FloorSetting, "no floor makes the key readable");
    }

    private static async Task<Exception?> StartupFailureAsync(
        Dictionary<string, string?> config,
        bool bindJwksOptions = false,
        string? environmentName = null)
    {
        try
        {
            using var host = await StartLocalValidatorAsync(config, environmentName ?? Environments.Production, bindJwksOptions: bindJwksOptions);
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
