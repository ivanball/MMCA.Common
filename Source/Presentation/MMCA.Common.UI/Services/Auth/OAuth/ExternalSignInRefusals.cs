using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.UI.Services.Auth.OAuth;

/// <summary>
/// The words and the recovery step for a refused external sign-in, kept out of the sign-in page's
/// code-behind. Matched on the error code, which is never shown.
/// </summary>
internal static class ExternalSignInRefusals
{
    /// <summary>
    /// Maps the machine error code to words. Any code other than the three transport-level ones is a
    /// domain refusal of the account. A refusal whose code carries a recovery path of its own (a locked
    /// account, an email already linked to another sign-in, an unverified provider email, an unconfirmed
    /// account address) has a resource <c>Auth.Login.ExternalError.{code}</c>; every other code (for
    /// example an invalid name) falls back to the generic refusal.
    /// </summary>
    /// <param name="errorCode">The code from the query string or the broker, or null when there is none.</param>
    /// <param name="localizer">The shared localizer.</param>
    /// <returns>The localized message, or null when nothing failed.</returns>
    internal static string? Describe(string? errorCode, IStringLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);

        return errorCode switch
        {
            null or "" => null,
            "oauth_failed" => localizer["Auth.Login.ExternalError.Failed"].Value,
            "missing_claims" => localizer["Auth.Login.ExternalError.MissingClaims"].Value,
            "oauth_throttled" => localizer["Auth.Login.ExternalError.Throttled"].Value,
            _ => DescribeDomainRefusal(errorCode, localizer),
        };
    }

    /// <summary>Whether the refusal is an unconfirmed address, which the confirmation page resolves.</summary>
    /// <param name="errorCode">The code from the query string or the broker, or null when there is none.</param>
    /// <returns><see langword="true"/> for the unconfirmed-address code only.</returns>
    internal static bool OffersEmailConfirmation(string? errorCode) =>
        string.Equals(errorCode, AuthErrorCodes.EmailNotConfirmed, StringComparison.Ordinal);

    private static string DescribeDomainRefusal(string errorCode, IStringLocalizer localizer)
    {
        var specific = localizer["Auth.Login.ExternalError." + errorCode];
        return specific.ResourceNotFound ? localizer["Auth.Login.ExternalError.Refused"].Value : specific.Value;
    }
}
