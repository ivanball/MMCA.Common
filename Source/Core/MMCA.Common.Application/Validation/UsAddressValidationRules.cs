using System.Linq.Expressions;
using FluentValidation;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Validation;

/// <summary>
/// Reusable rule: a US address's city is required. With a <c>codePrefix</c> the rule answers under
/// <c>{codePrefix}.Required</c>.
/// </summary>
/// <remarks>
/// The US rule classes are composed by an app that takes US addresses, on top of the length rules
/// every address gets (<see cref="AddressValidator"/>) and under whatever country condition the app
/// applies: the rules do not check the country.
/// </remarks>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class UsCityRules<T>
    : AbstractValidator<T>
{
    public UsCityRules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .NotEmpty().WithMessage("You must enter a City").WithRuleCode(null, codePrefix, "Required");
}

/// <summary>
/// Reusable rule: a US address's state is required and must be a USPS region code. With a
/// <c>codePrefix</c> the rules answer under <c>{codePrefix}.Required</c> and <c>{codePrefix}.Unknown</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class UsStateRules<T>
    : AbstractValidator<T>
{
    public UsStateRules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("You must enter a State").WithRuleCode(null, codePrefix, "Required")
            .Must(UsPostalRegions.IsKnownCode).WithMessage("State must be a two-letter US state, territory or military region code").WithRuleCode(null, codePrefix, "Unknown");
}

/// <summary>
/// Reusable rule: a US address's ZIP code is required and must be 5 digits or ZIP+4. With a
/// <c>codePrefix</c> the rules answer under <c>{codePrefix}.Required</c> and <c>{codePrefix}.Invalid</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class UsZipCodeRules<T>
    : AbstractValidator<T>
{
    public UsZipCodeRules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("You must enter a Zip Code").WithRuleCode(null, codePrefix, "Required")
            .Must(UsPostalRegions.IsValidZipCode).WithMessage("Zip Code must be 5 digits or ZIP+4 (12345-6789)").WithRuleCode(null, codePrefix, "Invalid");
}
