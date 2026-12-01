using FluentValidation;
using MMCA.Common.Application.Validation;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Auth.Validation;

/// <summary>
/// Validates change-password requests: the current password is required, and the new one goes
/// through the same <see cref="StrongPasswordRules{T}"/> registration and password reset use, so a
/// change cannot be a way around the complexity policy. Every rule answers under its own code
/// (<c>ChangePassword.CurrentPassword.Required</c>, <c>ChangePassword.NewPassword.MinLength</c>, ...),
/// so a host localizes each message by code.
/// </summary>
/// <remarks>Registered by <c>AddApplication()</c> with the other framework request validators.</remarks>
public sealed class ChangePasswordRequestValidator : AbstractValidator<ChangePasswordRequest>
{
    /// <summary>Initializes the validator with the change-password rules.</summary>
    public ChangePasswordRequestValidator()
    {
        RuleFor(x => x.CurrentPassword)
            .NotEmpty().WithMessage("Current password is required.").WithErrorCode("ChangePassword.CurrentPassword.Required");

        Include(new StrongPasswordRules<ChangePasswordRequest>(x => x.NewPassword, codePrefix: "ChangePassword.NewPassword"));
    }
}
