using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Auth;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.API.Startup.Auth;

/// <summary>
/// Holds the JWT signing and validation keys of <see cref="JwtSettings"/> to the strength floor: an
/// RSA key needs at least <see cref="JwtSettings.MinimumRsaKeySizeBits"/> bits and an EC key must be
/// on P-384. Outside Development a shortfall fails options validation (so <c>ValidateOnStart</c>
/// stops the host) with a message naming the key setting and <c>Jwt:MinimumRsaKeySizeBits</c>; in
/// Development it logs one warning and passes. Only the keys the selected algorithm reads are
/// checked; HS256 has none.
/// </summary>
/// <param name="logger">Receives the Development warning.</param>
/// <param name="environment">
/// The host environment. Optional so a bare service collection still validates; when absent the
/// floor is enforced (a missing environment is never treated as Development).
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

        var shortfalls = new List<string>();
        if (JwtAlgorithms.UsesEcKey(algorithm))
        {
            AddShortfall(shortfalls, "Jwt:EcPrivateKeyPem", algorithm, options.EcPrivateKeyPem, options.MinimumRsaKeySizeBits);
            AddShortfall(shortfalls, "Jwt:EcPublicKeyPem", algorithm, options.EcPublicKeyPem, options.MinimumRsaKeySizeBits);
        }
        else
        {
            AddShortfall(shortfalls, "Jwt:RsaPrivateKeyPem", algorithm, options.RsaPrivateKeyPem, options.MinimumRsaKeySizeBits);
            AddShortfall(shortfalls, "Jwt:RsaPublicKeyPem", algorithm, options.RsaPublicKeyPem, options.MinimumRsaKeySizeBits);
        }

        return Outcome(shortfalls, environment, logger);
    }

    /// <summary>
    /// Records one key's shortfall, worded with the setting that holds it and the floor setting.
    /// A key that is not configured has nothing to measure.
    /// </summary>
    /// <param name="shortfalls">The list the message is added to.</param>
    /// <param name="setting">The configuration key holding the PEM (<c>Jwt:RsaPrivateKeyPem</c>).</param>
    /// <param name="algorithm">The algorithm the key serves.</param>
    /// <param name="pem">The PEM, or <see langword="null"/> when unset.</param>
    /// <param name="minimumRsaKeySizeBits">The RSA floor in bits.</param>
    internal static void AddShortfall(
        List<string> shortfalls,
        string setting,
        JwtSigningAlgorithm algorithm,
        string? pem,
        int minimumRsaKeySizeBits)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            return;
        }

        if (JwtKeyMaterial.StrengthShortfall(algorithm, pem, minimumRsaKeySizeBits) is { } shortfall)
        {
            shortfalls.Add(JwtAlgorithms.UsesEcKey(algorithm)
                ? $"{setting} {shortfall}; {algorithm} requires a P-384 key."
                : $"{setting} {shortfall} set by {MinimumRsaKeySizeBitsKey}.");
        }
    }

    /// <summary>
    /// Turns the shortfalls into the options result: success when there are none, one warning and
    /// success in Development, otherwise a failure carrying every message.
    /// </summary>
    /// <param name="shortfalls">The shortfall messages.</param>
    /// <param name="environment">The host environment, or <see langword="null"/> when unknown.</param>
    /// <param name="logger">Receives the Development warning.</param>
    /// <returns>The validation result.</returns>
    internal static ValidateOptionsResult Outcome(
        IReadOnlyList<string> shortfalls,
        IHostEnvironment? environment,
        ILogger logger)
    {
        if (shortfalls.Count == 0)
        {
            return ValidateOptionsResult.Success;
        }

        if (environment?.IsDevelopment() == true)
        {
            LogWeakKeyInDevelopment(logger, string.Join(" ", shortfalls));
            return ValidateOptionsResult.Success;
        }

        return ValidateOptionsResult.Fail(shortfalls);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "JWT key below the strength floor, accepted only because the environment is Development: {Shortfalls} Outside Development this fails startup.")]
    private static partial void LogWeakKeyInDevelopment(ILogger logger, string shortfalls);
}
