using FluentValidation;
using FluentValidation.Results;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.ValidationCodeFixtures;

/// <summary>
/// Compiled validation code shapes for <c>ValidationErrorCodeFitnessTests</c>: a validator that
/// returns FluentValidation's raw default code by hand, one with a proper code, a converter that
/// forwards the raw FluentValidation code instead of going through <c>ToErrors</c>, a failure built
/// with a raw default code, and an error constructed with a code that reads as a validator name.
/// </summary>
internal sealed record SignUpRequest(string Email);

/// <summary>Returns the raw FluentValidation default code: the shape the rule exists to catch.</summary>
internal sealed class RawDefaultCodeValidator : AbstractValidator<SignUpRequest>
{
    internal RawDefaultCodeValidator() => RuleFor(r => r.Email).NotEmpty().WithErrorCode("NotEmptyValidator");
}

/// <summary>Carries a proper wire code: the rule must stay silent about it.</summary>
internal sealed class WellCodedValidator : AbstractValidator<SignUpRequest>
{
    internal WellCodedValidator() => RuleFor(r => r.Email).NotEmpty().WithErrorCode("SignUp.Email.Required");
}

/// <summary>Forwards each failure's raw code to the wire, bypassing the synthesis in ToErrors.</summary>
internal static class RawCodeForwarder
{
    internal static IEnumerable<Error> Forward(ValidationResult result) =>
        result.Errors.Select(f => Error.Validation(f.ErrorCode, f.ErrorMessage));
}

/// <summary>Builds a failure by hand with a raw default code.</summary>
internal static class HandBuiltFailures
{
    internal static ValidationFailure Missing() =>
        new("Email", "Email is required") { ErrorCode = "NotNullValidator" };
}

/// <summary>Constructs an error whose code reads as a FluentValidation validator name.</summary>
internal static class ValidatorNamedErrors
{
    internal static Error Bad() => Error.Validation("Tickets.EmailValidator", "Reads as a validator class name");
}
