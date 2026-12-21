using System.Web;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Services.Preferences;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.ReturnAddress;

/// <summary>
/// A visitor sent to sign in with a return address who creates an account instead still comes back
/// to it: the Create Account link on <c>/login</c> carries the return address (sanitised as sign-in
/// sanitises it), and a registration that opens a session lands there, as a sign-in does.
/// </summary>
public sealed class RegisterReturnAddressTests : BunitTestBase
{
    private const string ReturnAddress = "/orders?page=2";

    private readonly Mock<IAuthUIService> _auth = new();

    public RegisterReturnAddressTests()
    {
        Services.AddSingleton(_auth.Object);
        Services.AddSingleton(new OAuthFlowStateStore(new Mock<ILocalCacheStore>().Object));
        Services.AddSingleton(new Mock<IOAuthUISettings>().Object);
        Services.AddSingleton(Options.Create(new ApiSettings()));
        Services.AddSingleton(new Mock<IUserPreferenceReader>().Object);
    }

    [Fact]
    public void Login_TheCreateAccountLink_CarriesTheReturnAddress()
    {
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/login?returnUrl=" + Uri.EscapeDataString(ReturnAddress));

        var cut = RenderUnderTest<Login>(_ => { });

        var href = cut.Find("a[href^=\"/register\"]").GetAttribute("href")!;
        var link = new Uri(new Uri("http://localhost"), href);
        link.AbsolutePath.Should().Be("/register");
        HttpUtility.ParseQueryString(link.Query)["returnUrl"].Should().Be(
            ReturnAddress,
            "a visitor who registers instead of signing in must not lose the page they were sent from");
    }

    [Fact]
    public void Register_ACompletedRegistration_LandsOnTheReturnAddress()
    {
        _auth
            .Setup(x => x.RegisterAsync(It.IsAny<RegisterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new AuthenticationResponse(
                "access-token",
                "refresh-token",
                new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc))));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/register?returnUrl=" + Uri.EscapeDataString(ReturnAddress));

        var cut = RenderUnderTest<Register>(_ => { });
        cut.Find("input[autocomplete='given-name']").Input("Ada");
        cut.Find("input[autocomplete='family-name']").Input("Lovelace");
        cut.Find("input[autocomplete='email']").Input("ada@example.com");
        cut.FindAll("input[autocomplete='new-password']")[0].Input("Str0ng!Passw0rd");
        cut.FindAll("input[autocomplete='new-password']")[1].Input("Str0ng!Passw0rd");
        cut.ClickButtonByText("Create Account");

        cut.WaitForAssertion(() => new Uri(navigation.Uri).PathAndQuery.Should().Be(
            ReturnAddress,
            "a registration that opens a session lands where sign-in would have"));
    }
}
