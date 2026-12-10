using Microsoft.Extensions.Options;

namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// Fails startup on an origin signing configuration that would sign with nothing, sign with a key
/// nobody can find, or enforce with no key at all (every origin would then be refused).
/// </summary>
internal sealed class OriginSigningSettingsValidator : IValidateOptions<OriginSigningSettings>
{
    public ValidateOptionsResult Validate(string? name, OriginSigningSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> failures = [];

        foreach (var (keyId, key) in options.Keys)
        {
            if (!IsValidKeyId(keyId))
            {
                failures.Add($"{OriginSigningSettings.SectionName}:Keys: the key id '{keyId}' may hold only letters, digits, '-' and '_' (at most 64).");
            }

            if (key is null || key.Length < OriginSigningSettings.MinimumKeyLength)
            {
                failures.Add($"{OriginSigningSettings.SectionName}:Keys:{keyId} must be at least {OriginSigningSettings.MinimumKeyLength} characters.");
            }
        }

        if (options.Keys.Count > 0
            && (options.CurrentKeyId is not { Length: > 0 } current || !options.Keys.ContainsKey(current)))
        {
            failures.Add($"{OriginSigningSettings.SectionName}:CurrentKeyId must name one of the configured keys.");
        }

        if (options.Mode == OriginSigningMode.Enforce && options.Keys.Count == 0)
        {
            failures.Add($"{OriginSigningSettings.SectionName}:Mode is Enforce but no key is configured, so every origin would be refused. Configure {OriginSigningSettings.SectionName}:Keys and CurrentKeyId.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    internal static bool IsValidKeyId(string keyId) =>
        keyId is { Length: > 0 and <= 64 } && keyId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
