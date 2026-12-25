using System.Globalization;
using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.RegistrationAddress;

/// <summary>
/// An address the value object refuses stops the registration, and the person reads the reason in their
/// own language: the page looks the error up by its code, since the value object's message is English.
/// </summary>
public sealed class RegisterAddressErrorTests : BunitTestBase
{
    private const string Line1 = "address-line1";
    private const string Line2 = "address-line2";
    private const string City = "address-level2";
    private const string State = "address-level1";
    private const string ZipCode = "postal-code";
    private const string Country = "country-name";

    private readonly Mock<IAuthUIService> _auth = new();

    public RegisterAddressErrorTests()
    {
        Services.AddSingleton(_auth.Object);
        _auth
            .Setup(x => x.RegisterAsync(It.IsAny<RegisterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new AuthenticationResponse(
                "access-token",
                "refresh-token",
                new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc))));
    }

    [Theory]
    [InlineData("en-US", "Address Line 1 cannot be empty.")]
    [InlineData("es", "La línea 1 de la dirección no puede estar vacía.")]
    public void AnAddressWithoutItsFirstLine_IsRefused_InThePersonsLanguage(string culture, string expected) =>
        SubmitWith(culture, expected, (City, "Atlanta"));

    [Theory]
    [InlineData("en-US", Line1, 201, "Address Line 1 cannot be longer than 200 characters")]
    [InlineData("en-US", Line2, 201, "Address Line 2 cannot be longer than 200 characters")]
    [InlineData("en-US", City, 101, "City cannot be longer than 100 characters")]
    [InlineData("en-US", State, 101, "State cannot be longer than 100 characters")]
    [InlineData("en-US", ZipCode, 21, "Zip Code cannot be longer than 20 characters")]
    [InlineData("en-US", Country, 101, "Country cannot be longer than 100 characters")]
    [InlineData("es", Line1, 201, "La línea 1 de la dirección no puede superar los 200 caracteres")]
    [InlineData("es", Line2, 201, "La línea 2 de la dirección no puede superar los 200 caracteres")]
    [InlineData("es", City, 101, "La ciudad no puede superar los 100 caracteres")]
    [InlineData("es", State, 101, "El estado no puede superar los 100 caracteres")]
    [InlineData("es", ZipCode, 21, "El código postal no puede superar los 20 caracteres")]
    [InlineData("es", Country, 101, "El país no puede superar los 100 caracteres")]
    public void AnAddressFieldOverItsMaximum_IsRefused_InThePersonsLanguage(string culture, string field, int length, string expected) =>
        SubmitWith(culture, expected, (Line1, "1 Main St"), (field, new string('a', length)));

    [Fact]
    public void AnAddressAtItsMaximums_Registers()
    {
        var cut = Submit((Line1, new string('a', 200)), (City, new string('a', 100)), (ZipCode, new string('1', 20)));

        cut.WaitForAssertion(() => _auth.Verify(
            x => x.RegisterAsync(It.Is<RegisterRequest>(r => r.Address!.City!.Length == 100), It.IsAny<CancellationToken>()),
            Times.Once()));
    }

    private void SubmitWith(string culture, string expected, params (string Field, string Value)[] address)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            var cut = Submit(address);

            cut.WaitForAssertion(() => cut.FindAll(".mud-alert").Should().ContainSingle()
                .Which.TextContent.Trim().Should().Be(expected));
            _auth.Verify(x => x.RegisterAsync(It.IsAny<RegisterRequest>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private IRenderedComponent<Register> Submit(params (string Field, string Value)[] address)
    {
        var cut = RenderUnderTest<Register>(_ => { });
        cut.Find("input[autocomplete='given-name']").Input("Ada");
        cut.Find("input[autocomplete='family-name']").Input("Lovelace");
        cut.Find("input[autocomplete='email']").Input("ada@example.com");
        cut.FindAll("input[autocomplete='new-password']")[0].Input("Str0ng!Passw0rd");
        cut.FindAll("input[autocomplete='new-password']")[1].Input("Str0ng!Passw0rd");
        foreach (var (field, value) in address)
        {
            cut.Find($"input[autocomplete='{field}']").Change(value);
        }

        cut.Find("button[type='submit']").Click();
        return cut;
    }
}
