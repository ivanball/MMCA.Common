using System.Globalization;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Shared.ValueObjects.Contact;

/// <summary>
/// Invariant checks and field length constraints for <see cref="Address"/> value objects.
/// The max-length values are the one home of these limits: the checks here, EF entity configurations,
/// FluentValidation validators and form fields all read them.
/// </summary>
public static class AddressInvariants
{
    /// <summary>Maximum length for <see cref="Address.AddressLine1"/>.</summary>
    public static readonly int AddressLine1MaxLength = 200;

    /// <summary>Maximum length for <see cref="Address.AddressLine2"/>.</summary>
    public static readonly int AddressLine2MaxLength = 200;

    /// <summary>Maximum length for <see cref="Address.City"/>.</summary>
    public static readonly int CityMaxLength = 100;

    /// <summary>Maximum length for <see cref="Address.State"/>.</summary>
    public static readonly int StateMaxLength = 100;

    /// <summary>Maximum length for <see cref="Address.ZipCode"/>.</summary>
    public static readonly int ZipCodeMaxLength = 20;

    /// <summary>Maximum length for <see cref="Address.Country"/>.</summary>
    public static readonly int CountryMaxLength = 100;

    /// <summary>
    /// Validates an address: <see cref="Address.AddressLine1"/> is not empty or whitespace, and no
    /// field is longer than its maximum. Every violated rule is reported. Null addresses are
    /// considered valid (address is optional on many entities).
    /// </summary>
    /// <param name="address">The address to validate, or <see langword="null"/>.</param>
    /// <param name="source">The calling method name, attached to any error for diagnostics.</param>
    /// <returns>A success result if valid, or a failure with invariant errors.</returns>
    public static Result EnsureAddressIsValid(Address? address, string source)
        => address is null
            ? Result.Success()
            : EnsureFieldsAreValid(
                address.AddressLine1, address.AddressLine2, address.City, address.State, address.ZipCode, address.Country, source);

    /// <summary>
    /// Validates that address line 1 is not empty or whitespace.
    /// </summary>
    /// <param name="addressLine1">The address line 1 value to validate.</param>
    /// <param name="source">The calling method name, attached to any error for diagnostics.</param>
    /// <returns>A success result if valid, or a failure with an invariant error.</returns>
    public static Result EnsureAddressLine1IsValid(string addressLine1, string source)
        => string.IsNullOrWhiteSpace(addressLine1)
            ? Result.Failure(Error.Invariant(
                code: "Address.Line1.Empty",
                message: "Address Line 1 cannot be empty.",
                source: source,
                target: nameof(addressLine1)))
            : Result.Success();

    /// <summary>The rules of an address, over its fields.</summary>
    /// <param name="addressLine1">The address line 1 value to validate.</param>
    /// <param name="addressLine2">The address line 2 value to validate.</param>
    /// <param name="city">The city value to validate.</param>
    /// <param name="state">The state value to validate.</param>
    /// <param name="zipCode">The ZIP code value to validate.</param>
    /// <param name="country">The country value to validate.</param>
    /// <param name="source">The calling method name, attached to any error for diagnostics.</param>
    /// <returns>A success result if valid, or a failure with every violated rule.</returns>
    internal static Result EnsureFieldsAreValid(
        string? addressLine1, string? addressLine2, string? city, string? state, string? zipCode, string? country, string source)
        => Result.Combine(
            EnsureAddressLine1IsValid(addressLine1 ?? string.Empty, source),
            EnsureMaxLength(addressLine1, AddressLine1MaxLength, "Address.AddressLine1.MaxLength", "Address Line 1", source, nameof(addressLine1)),
            EnsureMaxLength(addressLine2, AddressLine2MaxLength, "Address.AddressLine2.MaxLength", "Address Line 2", source, nameof(addressLine2)),
            EnsureMaxLength(city, CityMaxLength, "Address.City.MaxLength", "City", source, nameof(city)),
            EnsureMaxLength(state, StateMaxLength, "Address.State.MaxLength", "State", source, nameof(state)),
            EnsureMaxLength(zipCode, ZipCodeMaxLength, "Address.ZipCode.MaxLength", "Zip Code", source, nameof(zipCode)),
            EnsureMaxLength(country, CountryMaxLength, "Address.Country.MaxLength", "Country", source, nameof(country)));

    private static Result EnsureMaxLength(string? value, int maxLength, string code, string field, string source, string target)
        => value?.Length > maxLength
            ? Result.Failure(Error.Invariant(
                code: code,
                message: string.Create(CultureInfo.InvariantCulture, $"{field} cannot be longer than {maxLength} characters"),
                source: source,
                target: target))
            : Result.Success();
}
