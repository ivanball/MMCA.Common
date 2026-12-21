using System.Web;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Navigation;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.ReturnAddress;

/// <summary>
/// A visitor who arrives on <c>/register</c> with a return address and goes back to sign-in still has
/// it: every route from the Register page to <c>/login</c> carries <c>returnUrl</c>, and keeps what it
/// carries today (the address handed over in history state, the existing-account flag).
/// </summary>
public sealed class RegisterBackToSignInReturnAddressTests : BunitTestBase
{
    private const string ReturnAddress = "/orders?page=2";
    private const string Email = "ada@example.com";
    private const string Pending = "[data-testid='register-pending']";

    private readonly Mock<IAuthUIService> _auth = new();

    public RegisterBackToSignInReturnAddressTests()
    {
        Services.AddSingleton(_auth.Object);
        Services.AddSingleton(new Mock<IEmailConfirmationUIService>().Object);
    }

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    [Fact]
    public void TheSignInLink_CarriesTheReturnAddress()
    {
        Navigation.NavigateTo(RegisterWithReturnAddress());

        var cut = RenderUnderTest<Register>(_ => { });

        var target = Target(cut.Find("a[href^=\"/login\"]").GetAttribute("href")!);
        target.AbsolutePath.Should().Be("/login");
        HttpUtility.ParseQueryString(target.Query)["returnUrl"].Should().Be(
            ReturnAddress,
            "a visitor who already has an account goes back to sign in without losing the page they came from");
    }

    [Fact]
    public void AnAddressThatAlreadyHasAnAccount_LandsOnSignIn_WithTheAddress_TheFlag_AndTheReturnAddress()
    {
        _auth
            .Setup(x => x.RegisterAsync(It.IsAny<RegisterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<AuthenticationResponse>(
                Error.Conflict(AuthErrorCodes.EmailAlreadyExists, "An account with this email already exists.")));
        Navigation.NavigateTo(RegisterWithReturnAddress());
        var cut = RenderUnderTest<Register>(_ => { });

        Submit(cut);

        cut.WaitForAssertion(() => new Uri(Navigation.Uri).AbsolutePath.Should().Be("/login"));
        AuthEmailPrefill.Read(Navigation, out var existingAccount).Should().Be(Email, "the address still travels in history state");
        existingAccount.Should().BeTrue("the existing-account notice still shows");
        Navigation.Uri.Should().NotContain(Email, "the address stays out of the URL");
        HttpUtility.ParseQueryString(new Uri(Navigation.Uri).Query)["returnUrl"].Should().Be(
            ReturnAddress,
            "signing in to the existing account must still land on the page the visitor came from");
    }

    [Fact]
    public void GoToSignIn_FromCheckYourEmail_LandsOnSignIn_WithTheAddress_AndTheReturnAddress()
    {
        _auth
            .Setup(x => x.RegisterAsync(It.IsAny<RegisterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(RegistrationOutcome.ConfirmationPending));
        Navigation.NavigateTo(RegisterWithReturnAddress());
        var cut = RenderUnderTest<Register>(_ => { });
        Submit(cut);
        cut.WaitForAssertion(() => cut.FindAll(Pending).Should().ContainSingle());

        cut.Find("[data-testid='register-pending-go-to-sign-in']").Click();

        new Uri(Navigation.Uri).AbsolutePath.Should().Be("/login");
        AuthEmailPrefill.Read(Navigation, out var existingAccount).Should().Be(Email, "the address still travels in history state");
        existingAccount.Should().BeFalse("the account is new; there is no existing-account notice");
        Navigation.Uri.Should().NotContain(Email, "the address stays out of the URL");
        HttpUtility.ParseQueryString(new Uri(Navigation.Uri).Query)["returnUrl"].Should().Be(
            ReturnAddress,
            "signing in once the address is confirmed must still land on the page the visitor came from");
    }

    private static string RegisterWithReturnAddress() => "/register?returnUrl=" + Uri.EscapeDataString(ReturnAddress);

    private static Uri Target(string href) => new(new Uri("http://localhost"), href);

    private static void Submit(IRenderedComponent<Register> cut)
    {
        cut.Find("input[autocomplete='given-name']").Input("Ada");
        cut.Find("input[autocomplete='family-name']").Input("Lovelace");
        cut.Find("input[autocomplete='email']").Input(Email);
        cut.FindAll("input[autocomplete='new-password']")[0].Input("Str0ng!Passw0rd");
        cut.FindAll("input[autocomplete='new-password']")[1].Input("Str0ng!Passw0rd");
        cut.ClickButtonByText("Create Account");
    }
}
