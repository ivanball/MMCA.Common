using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Shared.Tests.ValueObjects.Contact;

public class AddressInvariantsTests
{
    // ── EnsureAddressIsValid ──
    [Fact]
    public void EnsureAddressIsValid_WithNull_ReturnsSuccess()
    {
        var result = AddressInvariants.EnsureAddressIsValid(null, "Test");
        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void EnsureAddressIsValid_WithValidAddress_ReturnsSuccess()
    {
        var address = Address.Create("123 Main St", null, null, null, null, null).Value!;
        var result = AddressInvariants.EnsureAddressIsValid(address, "Test");
        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void EnsureAddressIsValid_WithEmptyLine1_ReturnsFailure()
    {
        // Create an address with null AddressLine1 by using reflection or a valid one and checking invariants directly
        var result = AddressInvariants.EnsureAddressLine1IsValid(string.Empty, "Test");
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Code == "Address.Line1.Empty");
    }

    // == Lengths ==
    // The columns are this long, so a longer value must be refused here and not by the database. The JSON
    // constructor builds the value object without Create, which is how an address arrives in a request body.
    [Theory]
    [InlineData(nameof(Address.AddressLine1), 200, "Address.AddressLine1.MaxLength")]
    [InlineData(nameof(Address.AddressLine2), 200, "Address.AddressLine2.MaxLength")]
    [InlineData(nameof(Address.City), 100, "Address.City.MaxLength")]
    [InlineData(nameof(Address.State), 100, "Address.State.MaxLength")]
    [InlineData(nameof(Address.ZipCode), 20, "Address.ZipCode.MaxLength")]
    [InlineData(nameof(Address.Country), 100, "Address.Country.MaxLength")]
    public void EnsureAddressIsValid_WithAFieldOverItsMaximum_ReturnsThatFieldsCode(string field, int maxLength, string code)
    {
        var address = FromJson((field, new string('a', maxLength + 1)));

        var result = AddressInvariants.EnsureAddressIsValid(address, "MySource");

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Which;
        error.Code.Should().Be(code);
        error.Source.Should().Be("MySource");
        error.Type.Should().Be(ErrorType.Invariant);
        error.Message.Should().Contain(maxLength.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void EnsureAddressIsValid_WithSeveralFieldsOverTheirMaximum_ReportsEachOne()
    {
        var address = FromJson((nameof(Address.City), new string('a', 101)), (nameof(Address.ZipCode), new string('1', 21)));

        var result = AddressInvariants.EnsureAddressIsValid(address, "Test");

        result.Errors.Select(e => e.Code).Should().BeEquivalentTo("Address.City.MaxLength", "Address.ZipCode.MaxLength");
    }

    [Fact]
    public void EnsureAddressIsValid_WithEveryFieldAtItsMaximum_ReturnsSuccess()
    {
        var address = FromJson(
            (nameof(Address.AddressLine1), new string('a', 200)),
            (nameof(Address.AddressLine2), new string('a', 200)),
            (nameof(Address.City), new string('a', 100)),
            (nameof(Address.State), new string('a', 100)),
            (nameof(Address.ZipCode), new string('1', 20)),
            (nameof(Address.Country), new string('a', 100)));

        AddressInvariants.EnsureAddressIsValid(address, "Test").IsSuccess.Should().BeTrue();
    }

    private static Address FromJson(params (string Field, string Value)[] fields)
    {
        var json = new JsonObject { [nameof(Address.AddressLine1)] = "123 Main St" };
        foreach (var (field, value) in fields)
        {
            json[field] = value;
        }

        return json.Deserialize<Address>()!;
    }

    // ── EnsureAddressLine1IsValid ──
    [Fact]
    public void EnsureAddressLine1IsValid_WithValue_ReturnsSuccess()
    {
        var result = AddressInvariants.EnsureAddressLine1IsValid("123 Main St", "Test");
        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void EnsureAddressLine1IsValid_WithWhitespace_ReturnsFailure()
    {
        var result = AddressInvariants.EnsureAddressLine1IsValid("   ", "Test");
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Code == "Address.Line1.Empty");
    }

    [Fact]
    public void EnsureAddressLine1IsValid_SetsSourceOnError()
    {
        var result = AddressInvariants.EnsureAddressLine1IsValid(string.Empty, "MySource");
        result.Errors.Should().Contain(e => e.Source == "MySource");
    }
}
