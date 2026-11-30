using AwesomeAssertions;
using FluentValidation;
using MMCA.Common.Application.Validation;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Tests.Validation;

/// <summary>
/// The US address rule classes (<see cref="UsCityRules{T}"/>, <see cref="UsStateRules{T}"/>,
/// <see cref="UsZipCodeRules{T}"/>) composed over an <see cref="Address"/> the way an app composes
/// them: a US address needs a city, state and ZIP code; the state must be a USPS region code and the
/// ZIP code 5 digits or ZIP+4; an empty field reports only that it is required; a code prefix gives
/// each rule its own code; and the plain <see cref="AddressValidator"/> is unchanged.
/// </summary>
public sealed class UsAddressValidationRulesTests
{
    private readonly UsAddressProbeValidator _validator = new(codePrefix: null);

    [Fact]
    public void CompleteUsAddress_IsValid() =>
        _validator.Validate(Address("3320 Rose Rd", "Douglasville", "GA", "30135")).IsValid.Should().BeTrue();

    [Theory]
    [InlineData("PR", "00901")]
    [InlineData("AE", "09001-1234")]
    [InlineData("dc", "20001")]
    public void TerritoryMilitaryAndLowerCaseCodes_AreValid(string state, string zip) =>
        _validator.Validate(Address("1 Main St", "Anytown", state, zip)).IsValid.Should().BeTrue();

    [Fact]
    public void MissingCityStateAndZip_AreEachRequired()
    {
        var result = _validator.Validate(Address("1 Main St", city: null, state: null, zip: null));

        result.Errors.Select(e => e.PropertyName).Should().BeEquivalentTo("City", "State", "ZipCode");
        result.Errors.Should().OnlyContain(e => e.ErrorMessage.StartsWith("You must enter", StringComparison.Ordinal),
            "an empty field reports only that it is required, not also that its format is wrong");
    }

    [Fact]
    public void UnknownState_IsRefused()
    {
        var result = _validator.Validate(Address("1 Main St", "Anytown", "Georgia", "30135"));

        result.Errors.Should().ContainSingle(e => e.PropertyName == "State");
    }

    [Theory]
    [InlineData("3013")]
    [InlineData("30135-12")]
    [InlineData("ABCDE")]
    public void MalformedZip_IsRefused(string zip)
    {
        var result = _validator.Validate(Address("1 Main St", "Anytown", "GA", zip));

        result.Errors.Should().ContainSingle(e => e.PropertyName == "ZipCode");
    }

    [Fact]
    public void TheGeneralAddressValidator_IsUnchanged() =>
        new AddressValidator().Validate(Address("1 Main St", city: null, state: null, zip: null)).IsValid.Should().BeTrue(
            "the plain validator keeps city, state and ZIP optional for apps that are not US-only");

    // ── Code prefix (G6-2): the codes Store's checkout ships today ──
    [Fact]
    public void WithCodePrefix_UnknownStateAndMalformedZip_CarryPrefixedCodes()
    {
        var validator = new UsAddressProbeValidator(codePrefix: "Checkout.Shipping");

        var result = validator.Validate(Address("1 Main St", "Anytown", "Georgia", "3013"));

        result.Errors.Select(e => e.ErrorCode).Should().BeEquivalentTo(
            "Checkout.Shipping.State.Unknown", "Checkout.Shipping.ZipCode.Invalid");
    }

    [Fact]
    public void WithCodePrefix_MissingFields_CarryPrefixedRequiredCodes()
    {
        var validator = new UsAddressProbeValidator(codePrefix: "Checkout.Shipping");

        var result = validator.Validate(Address("1 Main St", city: null, state: null, zip: null));

        result.Errors.Select(e => e.ErrorCode).Should().BeEquivalentTo(
            "Checkout.Shipping.City.Required", "Checkout.Shipping.State.Required", "Checkout.Shipping.ZipCode.Required");
    }

    private static Address Address(string line1, string? city, string? state, string? zip) =>
        MMCA.Common.Shared.ValueObjects.Contact.Address.Create(line1, null, city, state, zip, "United States").Value!;

    /// <summary>The US rule classes composed over an address, as an app composes them.</summary>
    private sealed class UsAddressProbeValidator : AbstractValidator<Address>
    {
        public UsAddressProbeValidator(string? codePrefix)
        {
            Include(new UsCityRules<Address>(p => p.City, codePrefix is null ? null : $"{codePrefix}.City"));
            Include(new UsStateRules<Address>(p => p.State, codePrefix is null ? null : $"{codePrefix}.State"));
            Include(new UsZipCodeRules<Address>(p => p.ZipCode, codePrefix is null ? null : $"{codePrefix}.ZipCode"));
        }
    }
}
