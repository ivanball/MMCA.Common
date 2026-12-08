using System.Globalization;
using FluentValidation;
using MMCA.Common.Application.Validation;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Auth.Validation;

/// <summary>
/// Validates a request for a fresh confirmation email. Only the address shape is checked: whether the
/// address belongs to an account is deliberately not a validation concern, because a 400 there would
/// be the enumeration oracle the always-accepted response exists to close.
/// </summary>
public class SendEmailConfirmationRequestValidator : AbstractValidator<SendEmailConfirmationRequest>
{
    /// <summary>Initializes the validator.</summary>
    public SendEmailConfirmationRequestValidator() =>
        RuleFor(x => x.Email)
            .NotEmpty().WithMessage("Email is required.").WithErrorCode("SendEmailConfirmation.Email.Required")
            .EmailAddress().WithMessage("A valid email address is required.").WithErrorCode("SendEmailConfirmation.Email.Invalid");
}

/// <summary>
/// Validates a confirmation redemption. Shape only, matching
/// <see cref="ResetPasswordRequestValidator"/>: an unknown or expired token is the handler's single
/// generic rejection, not a 400 that would tell a caller their token was at least well formed. A
/// supplied <see cref="ConfirmEmailRequest.NewPassword"/> goes through the same
/// <see cref="StrongPasswordRules{T}"/> a reset does, a supplied
/// <see cref="ConfirmEmailRequest.CurrentPassword"/> through the sign-in length cap, and the two are
/// never combined.
/// </summary>
public class ConfirmEmailRequestValidator : AbstractValidator<ConfirmEmailRequest>
{
    /// <summary>Initializes the validator.</summary>
    public ConfirmEmailRequestValidator()
    {
        RuleFor(x => x.Email)
            .NotEmpty().WithMessage("Email is required.").WithErrorCode("ConfirmEmail.Email.Required")
            .EmailAddress().WithMessage("A valid email address is required.").WithErrorCode("ConfirmEmail.Email.Invalid");

        RuleFor(x => x.Token)
            .NotEmpty().WithMessage("A confirmation token is required.").WithErrorCode("ConfirmEmail.Token.Required");

        RuleFor(x => x.CurrentPassword)
            .MaximumLength(LoginRequestValidator.PasswordMaxLength)
            .WithMessage(string.Create(CultureInfo.InvariantCulture, $"Password cannot be longer than {LoginRequestValidator.PasswordMaxLength} characters.")).WithErrorCode("ConfirmEmail.CurrentPassword.MaxLength")
            .When(x => x.CurrentPassword is not null);

        RuleFor(x => x.NewPassword)
            .Empty().WithMessage("Enter either your current password or a new password, not both.").WithErrorCode("ConfirmEmail.NewPassword.NotAllowed")
            .When(x => !string.IsNullOrEmpty(x.CurrentPassword));

        When(
            x => !string.IsNullOrEmpty(x.NewPassword) && string.IsNullOrEmpty(x.CurrentPassword),
            () => Include(new StrongPasswordRules<ConfirmEmailRequest>(x => x.NewPassword!, codePrefix: "ConfirmEmail.NewPassword")));
    }
}
