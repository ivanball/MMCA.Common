using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Application.Auth.EmailConfirmation;

/// <summary>
/// The failures the email-confirmation workflow returns, declared once so the sign-in gate, the
/// confirm handler and a client all match on the same literals.
/// </summary>
public static class EmailConfirmationErrors
{
    /// <summary>Code returned at sign-in when the account's address has not been confirmed.</summary>
    public const string EmailNotConfirmedCode = "Authentication.EmailNotConfirmed";

    /// <summary>Code returned when a confirmation token is unknown, expired, mismatched or spent.</summary>
    public const string InvalidTokenCode = "Authentication.InvalidConfirmationToken";

    /// <summary>
    /// Code returned when a valid token would confirm an account that holds a password, and the caller
    /// proved neither the account (signed in as it, or its current password) nor a claim on it (a new
    /// password). Nothing was changed and the token is still redeemable.
    /// </summary>
    public const string PasswordRequiredCode = AuthErrorCodes.EmailConfirmationPasswordRequired;

    /// <summary>The sign-in refusal for an unconfirmed address.</summary>
    /// <param name="source">The reporting member, for the error payload.</param>
    /// <returns>An unauthorized error.</returns>
    /// <remarks>
    /// Distinct from <c>Auth.InvalidCredentials</c> so the UI can offer to resend the link, and
    /// reachable only after the password has been proved, so it tells the account owner rather than
    /// an address sweeper.
    /// </remarks>
    public static Error EmailNotConfirmed(string? source = null) => Error.Unauthorized(
        EmailNotConfirmedCode,
        "Confirm your email address before signing in. Request a new confirmation link if you no longer have it.",
        source);

    /// <summary>
    /// The refusal for a valid token on an account that holds a password, when the request carried no
    /// proof of the account.
    /// </summary>
    /// <param name="source">The reporting member, for the error payload.</param>
    /// <returns>An unauthorized error.</returns>
    /// <remarks>
    /// Reachable only with a valid token, so it tells the mailbox owner, never an address sweeper, that
    /// the account has a password. The client offers the current password or a new one.
    /// </remarks>
    public static Error PasswordRequired(string? source = null) => Error.Unauthorized(
        PasswordRequiredCode,
        "This account has a password. Enter it to confirm your address, or set a new password to claim the account.",
        source);

    /// <summary>The single rejection every failing redemption collapses to.</summary>
    /// <param name="source">The reporting member, for the error payload.</param>
    /// <returns>An unauthorized error.</returns>
    public static Error InvalidToken(string? source = null) => Error.Unauthorized(
        InvalidTokenCode,
        "The confirmation link is invalid or has expired. Please request a new one.",
        source);
}
