namespace MMCA.Common.Shared.Auth.Requests;

/// <summary>
/// Request payload for asking that a fresh confirmation link be emailed to an address.
/// </summary>
/// <remarks>
/// Anonymous by necessity (an unconfirmed account may not be able to sign in at all), and answered
/// identically whether or not the address holds an account, for the same anti-enumeration reason the
/// forgot-password endpoint is.
/// </remarks>
/// <param name="Email">The address to send the confirmation link to.</param>
public readonly record struct SendEmailConfirmationRequest(string Email);

/// <summary>
/// Request payload for redeeming a single-use email-confirmation token.
/// </summary>
/// <remarks>
/// For an unconfirmed account that holds a password, the token alone is refused with
/// <c>EmailConfirmation.PasswordRequired</c> unless the caller is signed in as that account; the client
/// then posts again with <see cref="CurrentPassword"/> or <see cref="NewPassword"/>. Both are
/// init-only properties rather than positional parameters, the <see cref="LoginRequest.TwoFactorCode"/>
/// precedent, so the constructor, the deconstruction and the JSON shape of every existing caller are
/// unchanged.
/// </remarks>
/// <param name="Email">The address the token was issued for.</param>
/// <param name="Token">The single-use token from the confirmation email.</param>
public readonly record struct ConfirmEmailRequest(
    string Email,
    string Token)
{
    /// <summary>
    /// The account's current password, proving the caller owns the account as well as the mailbox
    /// (transmitted over TLS, never logged). Confirms without changing the password.
    /// </summary>
    public string? CurrentPassword { get; init; }

    /// <summary>
    /// A new password for the account: the mailbox owner claims the account. The password is replaced,
    /// every signed-in session is revoked and any second factor is removed before the address is
    /// confirmed (transmitted over TLS, never logged). Not combined with <see cref="CurrentPassword"/>.
    /// </summary>
    public string? NewPassword { get; init; }
}
