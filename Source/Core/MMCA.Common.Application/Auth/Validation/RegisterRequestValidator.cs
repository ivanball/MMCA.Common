using FluentValidation;
using MMCA.Common.Application.Validation;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Auth.Validation;

/// <summary>
/// Validates registration requests before the authentication service creates the user: a
/// well-formed email (the same check the <c>Email</c> value object's factory runs), the
/// <see cref="StrongPasswordRules{T}"/> complexity policy, required first and last names, and the
/// optional address. Every rule answers under its own <c>Register.{Field}.{Rule}</c> code
/// (<c>Register.Email.Invalid</c>, <c>Register.Password.Uppercase</c>, <c>Register.FirstName.MaxLength</c>),
/// so a host localizes each message by code.
/// </summary>
/// <remarks>
/// Registered by <c>AddApplication()</c> with the other framework request validators. The
/// <c>AcceptedTerms</c> flag is not validated here: whether it is required depends on the host's
/// configured terms version, which the authentication service checks.
/// </remarks>
public sealed class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    /// <summary>The longest email address a registration accepts.</summary>
    public const int EmailMaxLength = 100;

    /// <summary>The longest first or last name a registration accepts.</summary>
    public const int NameMaxLength = 100;

    /// <summary>Initializes the validator with the registration rules.</summary>
    public RegisterRequestValidator()
    {
        Include(new EmailRules<RegisterRequest>(x => x.Email, "Email", EmailMaxLength, codePrefix: "Register.Email"));
        Include(new StrongPasswordRules<RegisterRequest>(x => x.Password, codePrefix: "Register.Password"));
        Include(new RequiredStringRules<RegisterRequest>(x => x.FirstName, "First name", NameMaxLength, codePrefix: "Register.FirstName"));
        Include(new RequiredStringRules<RegisterRequest>(x => x.LastName, "Last name", NameMaxLength, codePrefix: "Register.LastName"));

        RuleFor(x => x.Address)
            .SetValidator(new AddressValidator()!)
            .When(x => x.Address is not null);
    }
}
