using System.Globalization;
using FluentValidation;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Auth.Validation;

/// <summary>
/// Validates login requests. Intentionally minimal: a non-empty, well-formed email and a non-empty
/// password, each bounded in length, plus a bound on the optional second-factor code. Detailed
/// credential verification happens in the authentication service to avoid leaking information about
/// which field was wrong.
/// </summary>
/// <remarks>
/// The length bounds keep an oversized body from reaching the password hasher, whose cost grows with
/// the input, and the user lookup. They are deliberately no tighter than what an account can hold:
/// the email bound is the registration bound, and the password bound sits well above
/// <see cref="PasswordComplexity.MaximumLength"/>, so no password a user could ever set is refused
/// here.
/// </remarks>
public class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    /// <summary>The longest email a login accepts: the registration bound.</summary>
    public const int EmailMaxLength = RegisterRequestValidator.EmailMaxLength;

    /// <summary>
    /// The longest password a login accepts: well above <see cref="PasswordComplexity.MaximumLength"/>,
    /// so it bounds the hashing cost without refusing any settable password.
    /// </summary>
    public const int PasswordMaxLength = 1024;

    public LoginRequestValidator()
    {
        RuleFor(x => x.Email)
            .NotEmpty().WithMessage("Email is required.").WithErrorCode("Login.Email.Required")
            .MaximumLength(EmailMaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Email cannot be longer than {EmailMaxLength} characters.")).WithErrorCode("Login.Email.MaxLength")
            .EmailAddress().WithMessage("A valid email address is required.").WithErrorCode("Login.Email.Invalid");

        RuleFor(x => x.Password)
            .NotEmpty().WithMessage("Password is required.").WithErrorCode("Login.Password.Required")
            .MaximumLength(PasswordMaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Password cannot be longer than {PasswordMaxLength} characters.")).WithErrorCode("Login.Password.MaxLength");

        RuleFor(x => x.TwoFactorCode)
            .MaximumLength(TwoFactorCodeRequestValidator.MaxCodeLength).WithMessage("The two-factor code is not valid.").WithErrorCode("Login.TwoFactorCode.MaxLength");
    }
}
