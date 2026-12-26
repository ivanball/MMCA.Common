using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Auth;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.API.Startup.Auth;

/// <summary>
/// Checks at startup that the JWT signing and validation keys of <see cref="JwtSettings"/> can be read
/// and are strong enough. A failure fails options validation (so <c>ValidateOnStart</c> stops the host)
/// with a message naming the key setting, never its value. Only the keys the selected algorithm reads
/// are checked; HS256 has none, and a key that is not configured is not judged.
/// <list type="bullet">
///   <item>An EC key on a curve other than P-384 fails in every environment: ES384 cannot sign or verify with it.</item>
///   <item>A key that cannot be read (a placeholder, a damaged PEM, a key of the other type) fails outside
///   Development. In Development it logs a warning, so a fresh clone and a build step that starts the host
///   run with the placeholders still in place.</item>
///   <item>An RSA key below <see cref="JwtSettings.MinimumRsaKeySizeBits"/> bits fails outside Development,
///   naming <c>Jwt:MinimumRsaKeySizeBits</c> too; in Development it logs a warning.</item>
/// </list>
/// </summary>
/// <param name="logger">Receives the Development warning.</param>
/// <param name="environment">
/// The host environment. Optional so a bare service collection still validates; when absent every
/// check is enforced (a missing environment is never treated as Development).
/// </param>
internal sealed partial class JwtKeyStrengthValidator(
    ILogger<JwtKeyStrengthValidator> logger,
    IHostEnvironment? environment = null) : IValidateOptions<JwtSettings>
{
    /// <summary>The configuration key that sets the RSA floor, named in every failure.</summary>
    internal const string MinimumRsaKeySizeBitsKey = "Jwt:MinimumRsaKeySizeBits";

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, JwtSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var algorithm = options.SigningAlgorithm;
        if (!JwtAlgorithms.IsAsymmetric(algorithm))
        {
            return ValidateOptionsResult.Success;
        }

        var findings = new Findings();
        if (JwtAlgorithms.UsesEcKey(algorithm))
        {
            Check(findings, "Jwt:EcPrivateKeyPem", algorithm, options.EcPrivateKeyPem, options.MinimumRsaKeySizeBits);
            Check(findings, "Jwt:EcPublicKeyPem", algorithm, options.EcPublicKeyPem, options.MinimumRsaKeySizeBits);
        }
        else
        {
            Check(findings, "Jwt:RsaPrivateKeyPem", algorithm, options.RsaPrivateKeyPem, options.MinimumRsaKeySizeBits);
            Check(findings, "Jwt:RsaPublicKeyPem", algorithm, options.RsaPublicKeyPem, options.MinimumRsaKeySizeBits);
        }

        return Outcome(findings, environment, logger);
    }

    /// <summary>
    /// Records what is wrong with one key, worded with the setting that holds it and what to supply,
    /// never with its value. A key that is not configured has nothing to check.
    /// </summary>
    /// <param name="findings">The findings the message is added to.</param>
    /// <param name="setting">The configuration key holding the PEM (<c>Jwt:RsaPrivateKeyPem</c>).</param>
    /// <param name="algorithm">The algorithm the key serves.</param>
    /// <param name="pem">The PEM, or <see langword="null"/> when unset.</param>
    /// <param name="minimumRsaKeySizeBits">The RSA floor in bits.</param>
    internal static void Check(
        Findings findings,
        string setting,
        JwtSigningAlgorithm algorithm,
        string? pem,
        int minimumRsaKeySizeBits)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            return;
        }

        var usesEcKey = JwtAlgorithms.UsesEcKey(algorithm);
        string? shortfall;
        try
        {
            shortfall = JwtKeyMaterial.StrengthShortfall(algorithm, pem, minimumRsaKeySizeBits);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            // The exception is dropped on purpose: the setting may hold a key, and the message must not
            // depend on what a platform quotes.
            var keyType = usesEcKey ? "EC" : "RSA";
            findings.Shortfalls.Add(
                $"{setting} gives no readable {keyType} key; supply a PEM-encoded {(usesEcKey ? "P-384 EC" : "RSA")} key for {algorithm}, or remove the setting if this host does not use it.");
            return;
        }

        if (shortfall is null)
        {
            return;
        }

        if (usesEcKey)
        {
            findings.Unusable.Add($"{setting} {shortfall}; {algorithm} requires a P-384 key.");
        }
        else
        {
            findings.Shortfalls.Add($"{setting} {shortfall} set by {MinimumRsaKeySizeBitsKey}.");
        }
    }

    /// <summary>
    /// Turns the findings into the options result: success when there are none, one warning and
    /// success in Development when only shortfalls were found, otherwise a failure carrying every message.
    /// </summary>
    /// <param name="findings">What is wrong with the configured keys.</param>
    /// <param name="environment">The host environment, or <see langword="null"/> when unknown.</param>
    /// <param name="logger">Receives the Development warning.</param>
    /// <returns>The validation result.</returns>
    internal static ValidateOptionsResult Outcome(
        Findings findings,
        IHostEnvironment? environment,
        ILogger logger)
    {
        if (findings.Unusable.Count == 0 && findings.Shortfalls.Count == 0)
        {
            return ValidateOptionsResult.Success;
        }

        if (findings.Unusable.Count == 0 && environment?.IsDevelopment() == true)
        {
            LogKeyToleratedInDevelopment(logger, string.Join(" ", findings.Shortfalls));
            return ValidateOptionsResult.Success;
        }

        return ValidateOptionsResult.Fail([.. findings.Unusable, .. findings.Shortfalls]);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "JWT key unreadable or below the strength floor, tolerated only because the environment is Development: {Shortfalls} Outside Development this fails startup.")]
    private static partial void LogKeyToleratedInDevelopment(ILogger logger, string shortfalls);

    /// <summary>What is wrong with the configured keys, by whether Development tolerates it.</summary>
    internal sealed class Findings
    {
        /// <summary>Gets the messages that fail startup in every environment.</summary>
        internal List<string> Unusable { get; } = [];

        /// <summary>Gets the messages that fail startup outside Development and are one warning in it.</summary>
        internal List<string> Shortfalls { get; } = [];
    }
}
