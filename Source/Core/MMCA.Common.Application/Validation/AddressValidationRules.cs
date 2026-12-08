using System.Globalization;
using System.Linq.Expressions;
using FluentValidation;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Validation;

/// <summary>
/// Composite FluentValidation validator for the <see cref="Address"/> value object.
/// Includes individual field rule sets so they can be reused independently when
/// validating request DTOs that embed address fields without an <see cref="Address"/> wrapper.
/// Every rule answers under its own <c>Address.{Field}.{Rule}</c> code
/// (<c>Address.AddressLine1.Required</c>, <c>Address.City.MaxLength</c>), whatever property the
/// address sits under, so a host localizes each message by code.
/// </summary>
public sealed class AddressValidator : AbstractValidator<Address>
{
    public AddressValidator()
    {
        Include(new AddressLine1Rules<Address>(p => p.AddressLine1, codePrefix: "Address.AddressLine1"));
        Include(new AddressLine2Rules<Address>(p => p.AddressLine2, codePrefix: "Address.AddressLine2"));
        Include(new CityRules<Address>(p => p.City, codePrefix: "Address.City"));
        Include(new StateRules<Address>(p => p.State, codePrefix: "Address.State"));
        Include(new ZipCodeRules<Address>(p => p.ZipCode, codePrefix: "Address.ZipCode"));
        Include(new CountryRules<Address>(p => p.Country, codePrefix: "Address.Country"));
    }
}

/// <summary>
/// Reusable validation rules for AddressLine1. Accepts a selector expression so the same
/// rules can apply to any parent type containing an address line 1 field. With a
/// <c>codePrefix</c> the rules answer under <c>{codePrefix}.Required</c> and
/// <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class AddressLine1Rules<T>
    : AbstractValidator<T>
{
    public AddressLine1Rules(Expression<Func<T, string>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .NotEmpty().WithMessage("You must enter an Address Line 1").WithRuleCode(null, codePrefix, "Required")
            .MaximumLength(AddressInvariants.AddressLine1MaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Address Line 1 cannot be longer than {AddressInvariants.AddressLine1MaxLength} characters")).WithRuleCode(null, codePrefix, "MaxLength");
}

/// <summary>
/// Reusable validation rules for AddressLine2 (optional field, max-length only). With a
/// <c>codePrefix</c> the rule answers under <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class AddressLine2Rules<T>
    : AbstractValidator<T>
{
    public AddressLine2Rules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .MaximumLength(AddressInvariants.AddressLine2MaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Address Line 2 cannot be longer than {AddressInvariants.AddressLine2MaxLength} characters")).WithRuleCode(null, codePrefix, "MaxLength");
}

/// <summary>
/// Reusable validation rules for City (optional field, max-length only). With a
/// <c>codePrefix</c> the rule answers under <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class CityRules<T>
    : AbstractValidator<T>
{
    public CityRules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .MaximumLength(AddressInvariants.CityMaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"City cannot be longer than {AddressInvariants.CityMaxLength} characters")).WithRuleCode(null, codePrefix, "MaxLength");
}

/// <summary>
/// Reusable validation rules for State (optional field, max-length only). With a
/// <c>codePrefix</c> the rule answers under <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class StateRules<T>
    : AbstractValidator<T>
{
    public StateRules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .MaximumLength(AddressInvariants.StateMaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"State cannot be longer than {AddressInvariants.StateMaxLength} characters")).WithRuleCode(null, codePrefix, "MaxLength");
}

/// <summary>
/// Reusable validation rules for ZipCode (optional field, max-length only). With a
/// <c>codePrefix</c> the rule answers under <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class ZipCodeRules<T>
    : AbstractValidator<T>
{
    public ZipCodeRules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .MaximumLength(AddressInvariants.ZipCodeMaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Zip Code cannot be longer than {AddressInvariants.ZipCodeMaxLength} characters")).WithRuleCode(null, codePrefix, "MaxLength");
}

/// <summary>
/// Reusable validation rules for Country (optional field, max-length only). With a
/// <c>codePrefix</c> the rule answers under <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the address field.</typeparam>
public sealed class CountryRules<T>
    : AbstractValidator<T>
{
    public CountryRules(Expression<Func<T, string?>> selector, string? codePrefix = null)
        => RuleFor(selector)
            .MaximumLength(AddressInvariants.CountryMaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Country cannot be longer than {AddressInvariants.CountryMaxLength} characters")).WithRuleCode(null, codePrefix, "MaxLength");
}
