using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Shared.Tests.ValueObjects.Contact;

public class AddressTests
{
    // ── Create ──
    [Fact]
    public void Create_WithValidAddressLine1_ReturnsSuccess()
    {
        var result = Address.Create("123 Main St", null, "City", "ST", "12345", "US");

        result.IsSuccess.Should().BeTrue();
        result.Value!.AddressLine1.Should().Be("123 Main St");
        result.Value.City.Should().Be("City");
        result.Value.Country.Should().Be("US");
    }

    [Fact]
    public void Create_WithAllFields_ReturnsSuccess()
    {
        var result = Address.Create("123 Main St", "Apt 4", "City", "ST", "12345", "US");

        result.IsSuccess.Should().BeTrue();
        result.Value!.AddressLine2.Should().Be("Apt 4");
    }

    [Fact]
    public void Create_WithEmptyAddressLine1_ReturnsFailure()
    {
        var result = Address.Create(string.Empty, null, null, null, null, null);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Code == "Address.Line1.Empty");
    }

    [Fact]
    public void Create_WithWhitespaceAddressLine1_ReturnsFailure()
    {
        var result = Address.Create("   ", null, null, null, null, null);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Code == "Address.Line1.Empty");
    }

    [Theory]
    [InlineData(201, 0, 0, 0, 0, 0, "Address.AddressLine1.MaxLength")]
    [InlineData(10, 201, 0, 0, 0, 0, "Address.AddressLine2.MaxLength")]
    [InlineData(10, 0, 101, 0, 0, 0, "Address.City.MaxLength")]
    [InlineData(10, 0, 0, 101, 0, 0, "Address.State.MaxLength")]
    [InlineData(10, 0, 0, 0, 21, 0, "Address.ZipCode.MaxLength")]
    [InlineData(10, 0, 0, 0, 0, 101, "Address.Country.MaxLength")]
    public void Create_WithAFieldOverItsMaximum_ReturnsThatFieldsCode(
        int line1, int line2, int city, int state, int zipCode, int country, string code)
    {
        var result = OfLengths(line1, line2, city, state, zipCode, country);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(code);
    }

    [Fact]
    public void Create_WithNoLine1AndALongCity_ReportsBoth()
    {
        var result = OfLengths(line1: 0, line2: 0, city: 101, state: 0, zipCode: 0, country: 0);

        result.IsFailure.Should().BeTrue();
        result.Errors.Select(e => e.Code).Should().BeEquivalentTo("Address.Line1.Empty", "Address.City.MaxLength");
    }

    [Fact]
    public void Create_WithEveryFieldAtItsMaximum_ReturnsSuccess() =>
        OfLengths(200, 200, 100, 100, 20, 100).IsSuccess.Should().BeTrue();

    private static Result<Address> OfLengths(int line1, int line2, int city, int state, int zipCode, int country) =>
        Address.Create(
            new string('a', line1), new string('a', line2), new string('a', city),
            new string('a', state), new string('1', zipCode), new string('a', country));

    // ── ToString ──
    [Fact]
    public void ToString_WithAllFields_ReturnsCommaSeparatedParts()
    {
        var address = Address.Create("123 Main St", "Apt 4", "City", "ST", "12345", "US").Value!;

        var result = address.ToString();

        result.Should().Be("123 Main St, Apt 4, City, ST, 12345, US");
    }

    [Fact]
    public void ToString_WithNullOptionalFields_OmitsEmptyParts()
    {
        var address = Address.Create("123 Main St", null, "City", null, "12345", "US").Value!;

        var result = address.ToString();

        result.Should().Be("123 Main St, City, 12345, US");
    }

    // ── Equality ──
    [Fact]
    public void Equality_SameValues_AreEqual()
    {
        var a = Address.Create("123 Main St", null, "City", null, null, null).Value!;
        var b = Address.Create("123 Main St", null, "City", null, null, null).Value!;

        a.Should().Be(b);
    }

    [Fact]
    public void Equality_DifferentValues_AreNotEqual()
    {
        var a = Address.Create("123 Main St", null, null, null, null, null).Value!;
        var b = Address.Create("456 Oak Ave", null, null, null, null, null).Value!;

        a.Should().NotBe(b);
    }
}
