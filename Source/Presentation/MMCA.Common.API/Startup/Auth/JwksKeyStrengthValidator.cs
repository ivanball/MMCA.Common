using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Auth;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.API.Startup.Auth;

/// <summary>
/// Holds every JWKS key to the same strength floor as <see cref="JwtKeyStrengthValidator"/>: the
/// current key while publishing is enabled (read as the signing algorithm's key type) and every
/// <see cref="JwksSettings.AdditionalKeys"/> entry (read by its own algorithm). Outside Development a
/// shortfall fails options validation naming the key and <c>Jwt:MinimumRsaKeySizeBits</c>; in
/// Development it logs one warning.
/// </summary>
/// <param name="jwtOptions">The JWT settings, read for the floor and the current key's algorithm.</param>
/// <param name="logger">Receives the Development warning.</param>
/// <param name="environment">The host environment; when absent the floor is enforced.</param>
internal sealed class JwksKeyStrengthValidator(
    IOptions<JwtSettings> jwtOptions,
    ILogger<JwksKeyStrengthValidator> logger,
    IHostEnvironment? environment = null) : IValidateOptions<JwksSettings>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, JwksSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var jwtSettings = jwtOptions.Value;
        var floor = jwtSettings.MinimumRsaKeySizeBits;
        var shortfalls = new List<string>();

        if (options.Enabled)
        {
            var currentAlgorithm = JwtAlgorithms.IsAsymmetric(jwtSettings.SigningAlgorithm)
                ? jwtSettings.SigningAlgorithm
                : JwtSigningAlgorithm.RS256;
            var (setting, pem) = Material(
                "Jwks:", currentAlgorithm, options.RsaPublicKeyPem, options.RsaPublicKeyPath, options.EcPublicKeyPem);
            JwtKeyStrengthValidator.AddShortfall(shortfalls, setting, currentAlgorithm, pem, floor);
        }

        for (var i = 0; i < options.AdditionalKeys.Count; i++)
        {
            var key = options.AdditionalKeys[i];
            if (!JwtAlgorithms.IsAsymmetric(key.Algorithm))
            {
                continue;
            }

            var (setting, pem) = Material(
                string.Create(CultureInfo.InvariantCulture, $"Jwks:AdditionalKeys:{i}:"),
                key.Algorithm,
                key.RsaPublicKeyPem,
                key.RsaPublicKeyPath,
                key.EcPublicKeyPem);
            JwtKeyStrengthValidator.AddShortfall(shortfalls, setting, key.Algorithm, pem, floor);
        }

        return JwtKeyStrengthValidator.Outcome(shortfalls, environment, logger);
    }

    /// <summary>
    /// The setting and PEM a key's algorithm reads: the EC PEM for ES384, otherwise the inline RSA PEM
    /// when set, else the RSA file's contents (an inline PEM wins, as the loader rules).
    /// </summary>
    private static (string Setting, string? Pem) Material(
        string prefix,
        JwtSigningAlgorithm algorithm,
        string? rsaPem,
        string? rsaPath,
        string? ecPem)
    {
        if (JwtAlgorithms.UsesEcKey(algorithm))
        {
            return (prefix + nameof(JwksSettings.EcPublicKeyPem), ecPem);
        }

        return string.IsNullOrWhiteSpace(rsaPem)
            ? (prefix + nameof(JwksSettings.RsaPublicKeyPath), ReadIfPresent(rsaPath))
            : (prefix + nameof(JwksSettings.RsaPublicKeyPem), rsaPem);
    }

    /// <summary>
    /// Reads a key file for measuring. A file that cannot be read is left to the loader, which fails
    /// on it with its own message (at startup for an additional key, at first use for the current one).
    /// </summary>
    private static string? ReadIfPresent(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
