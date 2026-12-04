using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Testing.UI.Pages;
using MMCA.Common.UI.Services.Capabilities;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth;

/// <summary>
/// Runs the shared <see cref="ConfirmEmailPageTestsBase"/> facts over the framework's own
/// <c>/confirm-email</c> page, so the base the consumers subclass is exercised in this repo's CI.
/// The facts added here drive the URL-fragment path the base leaves out: the capabilities module is
/// registered and its <c>locationHashTake</c> export answers with the fragment the emailed link carried.
/// </summary>
public sealed class ConfirmEmailPageTests : ConfirmEmailPageTestsBase
{
    private const string CapabilitiesModulePath = "./_content/MMCA.Common.UI/capabilities-interop.js";

    // Run 19 N1: type=email refuses an internationalized local part in the browser, so the resend
    // form's email is a text input that still asks for the email keyboard.
    [Fact]
    public void EmailField_IsATextInputWithTheEmailKeyboard()
    {
        var cut = RenderPage(Email, token: null);

        cut.WaitForAssertion(() => cut.Find("input[data-testid=confirm-email-address]"));
        var input = cut.Find("input[data-testid=confirm-email-address]");
        input.GetAttribute("type").Should().Be("text");
        input.GetAttribute("inputmode").Should().Be("email");
    }

    [Fact]
    public void Fragment_CarryingBothValues_IsRedeemedDecoded()
    {
        UseFragment("email=grace%40example.com&token=tok%2B1%3D");

        var cut = RenderPage(email: null, token: null);

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailAsync("grace@example.com", "tok+1=", It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public void Fragment_SkipsMalformedAndUnknownPairs_AndMatchesNamesExactly()
    {
        UseFragment("=orphan&novalue&Email=wrong%40example.com&lang=en&email=grace%40example.com&token=t-9");

        var cut = RenderPage(email: null, token: null);

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailAsync("grace@example.com", "t-9", It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public void Fragment_OnlyFillsEmptyFields_SoTheQueryAndTheFirstPairWin()
    {
        UseFragment("email=fragment%40example.com&token=first&token=second");

        var cut = RenderPage(Email, token: null);

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailAsync(Email, "first", It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public void Fragment_WithOnlyOneValue_LandsOnTheFormWithoutPosting()
    {
        UseFragment("email=grace%40example.com");

        var cut = RenderPage(email: null, token: null);

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-submit]"));
        cut.Find("input[data-testid=confirm-email-address]").GetAttribute("value").Should().Be("grace@example.com");
        Confirmation.Verify(
            x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankFragment_FallsBackToTheQueryValues(string fragment)
    {
        UseFragment(fragment);

        var cut = RenderPage(Email, "tok-123");

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailAsync(Email, "tok-123", It.IsAny<CancellationToken>()),
            Times.Once());
    }

    // Store Run 5 D3: a new link opened in a tab already on /confirm-email (after "link expired, send me
    // a new one") only changes the fragment, so the page is not rebuilt. It must be read, replace the
    // stale values, be redeemed once and be scrubbed, exactly like a fresh tab.
    [Fact]
    public async Task NewLinkOnTheOpenPage_ReplacesTheStaleValues_AndIsRedeemedOnce()
    {
        Confirmation
            .Setup(x => x.ConfirmEmailAsync("old@example.com", "expired-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Unauthorized("Authentication.InvalidConfirmationToken", "Invalid token.", "Test")));
        var take = UseFragmentHandler("email=old%40example.com&token=expired-1");
        var cut = RenderPage(email: null, token: null);
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-error]"));

        take.SetResult("email=grace%40example.com&token=new-1");
        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/confirm-email#email=grace%40example.com&token=new-1"));

        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailAsync("grace@example.com", "new-1", It.IsAny<CancellationToken>()),
            Times.Once());
        JSInterop.Invocations.Count(i => i.Identifier == "locationHashTake").Should().Be(2, "taking the new fragment is what scrubs it");
    }

    [Fact]
    public async Task NewLinkOnTheOpenPage_CarryingOnlyTheAddress_ClearsTheOldTokenAndPostsNothing()
    {
        Confirmation
            .Setup(x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Unauthorized("Authentication.InvalidConfirmationToken", "Invalid token.", "Test")));
        var take = UseFragmentHandler("email=old%40example.com&token=expired-1");
        var cut = RenderPage(email: null, token: null);
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-error]"));

        take.SetResult("email=grace%40example.com");
        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/confirm-email#email=grace%40example.com"));

        await cut.WaitForAssertionAsync(() =>
            cut.Find("input[data-testid=confirm-email-address]").GetAttribute("value").Should().Be("grace@example.com"));
        cut.Find("input[data-testid=confirm-email-token]").GetAttribute("value").Should().BeNullOrEmpty("the old link's token must not linger");
        Confirmation.Verify(
            x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task NavigationWithoutAFragment_TakesNothing()
    {
        UseFragment("email=grace%40example.com&token=t-1");
        var cut = RenderPage(email: null, token: null);
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-success]"));

        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/confirm-email"));

        JSInterop.Invocations.Count(i => i.Identifier == "locationHashTake").Should().Be(1);
    }

    // Store Run 5 R6b: a new link that differs only in its QUERY STRING, opened on the page already
    // showing, must be read like a new fragment: its values replace the stale ones, it is redeemed once,
    // and its email and token leave the address bar (other parameters stay).
    [Fact]
    public async Task NewLinkInAChangedQuery_OnTheOpenPage_ReplacesTheStaleValues_IsRedeemedOnce_AndLeavesTheAddressBar()
    {
        Confirmation
            .Setup(x => x.ConfirmEmailAsync("old@example.com", "expired-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Unauthorized("Authentication.InvalidConfirmationToken", "Invalid token.", "Test")));
        var cut = RenderPage("old@example.com", "expired-1");
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-error]"));
        var navigation = Services.GetRequiredService<NavigationManager>();

        await cut.InvokeAsync(() => navigation.NavigateTo("/confirm-email?email=grace%40example.com&token=new-1&x=1"));

        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailAsync("grace@example.com", "new-1", It.IsAny<CancellationToken>()),
            Times.Once());
        Confirmation.Verify(
            x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2),
            "the stale link was redeemed once on the first render and the new one once, nothing more");
        var query = new Uri(navigation.Uri).Query;
        query.Should().NotContain("email=").And.NotContain("token=").And.NotContain("new-1");
        query.Should().Contain("x=1", "only the link's own parameters are taken out of the address bar");
    }

    [Fact]
    public async Task NewLinkInAChangedQuery_CarryingOnlyTheAddress_ClearsTheOldTokenAndPostsNothing()
    {
        Confirmation
            .Setup(x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Unauthorized("Authentication.InvalidConfirmationToken", "Invalid token.", "Test")));
        var cut = RenderPage("old@example.com", "expired-1");
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-error]"));
        var navigation = Services.GetRequiredService<NavigationManager>();

        await cut.InvokeAsync(() => navigation.NavigateTo("/confirm-email?email=grace%40example.com"));

        await cut.WaitForAssertionAsync(() =>
            cut.Find("input[data-testid=confirm-email-address]").GetAttribute("value").Should().Be("grace@example.com"));
        cut.Find("input[data-testid=confirm-email-token]").GetAttribute("value").Should().BeNullOrEmpty("the old link's token must not linger");
        Confirmation.Verify(
            x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once());
        new Uri(navigation.Uri).Query.Should().NotContain("email=");
    }

    [Fact]
    public async Task LocationChange_WithNeitherAFragmentNorALinkPairInTheQuery_DoesNothing()
    {
        Confirmation
            .Setup(x => x.ConfirmEmailAsync("old@example.com", "expired-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Unauthorized("Authentication.InvalidConfirmationToken", "Invalid token.", "Test")));
        var cut = RenderPage("old@example.com", "expired-1");
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-error]"));
        var navigation = Services.GetRequiredService<NavigationManager>();

        await cut.InvokeAsync(() => navigation.NavigateTo("/confirm-email?x=2"));
        await cut.InvokeAsync(() => { });

        Confirmation.Verify(
            x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once());
        cut.Find("[data-testid=confirm-email-error]");
        cut.Find("input[data-testid=confirm-email-token]").GetAttribute("value").Should().Be("expired-1", "nothing replaced the form's values");
        navigation.Uri.Should().EndWith("/confirm-email?x=2", "nothing was taken out of the address bar");
    }

    // ConfirmWithPasswordAsync: an account that already holds a password answers the first confirm with
    // EmailConfirmation.PasswordRequired. The token is still unspent, so the page asks for the current
    // password (or a new one that claims the account) and posts the same address and token again with it.
    [Fact]
    public void PasswordRequired_ShowsThePasswordStep_WithoutPostingAPassword()
    {
        RequirePassword();

        var cut = RenderPage(Email, "tok-123");

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-password-required]"));
        cut.Find("input[data-testid=confirm-email-current-password]").GetAttribute("type").Should().Be("password");
        cut.FindAll("[data-testid=confirm-email-error]").Should().BeEmpty("the password step is a prompt, not a refusal");
        cut.FindAll("[data-testid=confirm-email-success]").Should().BeEmpty();
        Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Fact]
    public void CurrentPassword_IsPostedWithTheSameAddressAndToken_AndConfirms()
    {
        RequirePassword();
        PasswordAnswers(Result.Success());
        var cut = RenderPasswordStep();

        cut.Find("input[data-testid=confirm-email-current-password]").Input("Curr3nt!Pass");
        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-success]"));
        cut.FindAll("[data-testid=confirm-email-password-required]").Should().BeEmpty();
        Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(
                It.Is<ConfirmEmailRequest>(r => r.Email == Email && r.Token == "tok-123"
                    && r.CurrentPassword == "Curr3nt!Pass" && r.NewPassword == null),
                It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public void NewPassword_AfterSwitchingProof_IsPostedAsNewPassword_AndConfirms()
    {
        RequirePassword();
        PasswordAnswers(Result.Success());
        var cut = RenderPasswordStep();

        cut.Find("[data-testid=confirm-email-switch-proof]").Click();
        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-new-password-hint]"));
        cut.FindAll("input[data-testid=confirm-email-current-password]").Should().BeEmpty("one proof is asked for at a time");
        cut.Find("input[data-testid=confirm-email-new-password]").Input("N3w!Passw0rd");
        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(
                It.Is<ConfirmEmailRequest>(r => r.Email == Email && r.Token == "tok-123"
                    && r.NewPassword == "N3w!Passw0rd" && r.CurrentPassword == null),
                It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public void EmptyCurrentPassword_SaysItIsRequired_AndPostsNothing()
    {
        RequirePassword();
        PasswordAnswers(Result.Success());
        var cut = RenderPasswordStep();

        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-error]").TextContent.Should().Contain("Password is required"));
        cut.Find("[data-testid=confirm-email-password-required]");
        Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    // The proof on screen is the one checked: a current password typed before switching to "set a new
    // one" does not stand in for the empty new-password field.
    [Fact]
    public void EmptyNewPassword_AfterSwitchingProof_SaysItIsRequired_AndPostsNothing()
    {
        RequirePassword();
        PasswordAnswers(Result.Success());
        var cut = RenderPasswordStep();
        cut.Find("input[data-testid=confirm-email-current-password]").Input("Curr3nt!Pass");

        cut.Find("[data-testid=confirm-email-switch-proof]").Click();
        cut.WaitForAssertion(() => cut.Find("input[data-testid=confirm-email-new-password]"));
        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-error]").TextContent.Should().Contain("Password is required"));
        Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Fact]
    public void RefusedPassword_ShowsTheApisMessage_AndKeepsThePasswordStep()
    {
        RequirePassword();
        PasswordAnswers(Result.Failure(Error.Unauthorized("Authentication.InvalidCredentials", "Wrong password.", "Test")));
        var cut = RenderPasswordStep();

        cut.Find("input[data-testid=confirm-email-current-password]").Input("wr0ng");
        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-error]").TextContent.Should().Contain("Wrong password."));
        cut.Find("[data-testid=confirm-email-password-required]");
        cut.Find("input[data-testid=confirm-email-current-password]");
        cut.Find("[data-testid=confirm-email-password-submit]").HasAttribute("disabled").Should().BeFalse("the visitor can try again");
        cut.FindAll("[data-testid=confirm-email-success]").Should().BeEmpty();
        cut.FindAll("[data-testid=confirm-email-resend]").Should().BeEmpty("the token is still good, so no new link is offered");
        Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public void RefusedToken_AtThePasswordStep_ReturnsToTheFormWithTheMessageAndAResend()
    {
        RequirePassword();
        PasswordAnswers(Result.Failure(Error.Unauthorized("Authentication.InvalidConfirmationToken", "Invalid token.", "Test")));
        var cut = RenderPasswordStep();

        cut.Find("input[data-testid=confirm-email-current-password]").Input("Curr3nt!Pass");
        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-resend]"));
        cut.Find("[data-testid=confirm-email-error]").TextContent.Should().Contain("Invalid token.");
        cut.Find("[data-testid=confirm-email-submit]");
        cut.FindAll("[data-testid=confirm-email-password-required]").Should().BeEmpty("a spent token cannot be redeemed with any password");
    }

    [Fact]
    public void RefusalWithNoMessage_ShowsTheGenericError()
    {
        RequirePassword();
        PasswordAnswers(Result.Failure(Error.Unauthorized("Authentication.Unknown", string.Empty, "Test")));
        var cut = RenderPasswordStep();

        cut.Find("input[data-testid=confirm-email-current-password]").Input("Curr3nt!Pass");
        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-error]").TextContent.Should().Contain("That code could not be used"));
        cut.Find("[data-testid=confirm-email-password-required]");
    }

    [Fact]
    public void CancelledCall_ShowsNoError_AndLeavesThePasswordStepUsable()
    {
        RequirePassword();
        Confirmation
            .Setup(x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var cut = RenderPasswordStep();

        cut.Find("input[data-testid=confirm-email-current-password]").Input("Curr3nt!Pass");
        cut.Find("[data-testid=confirm-email-password-submit]").Click();

        cut.WaitForAssertion(() => Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()),
            Times.Once()));
        cut.WaitForAssertion(() => cut.Find("[data-testid=confirm-email-password-submit]").HasAttribute("disabled").Should().BeFalse());
        cut.FindAll("[data-testid=confirm-email-error]").Should().BeEmpty("a cancellation is not a refusal");
        cut.FindAll("[data-testid=confirm-email-success]").Should().BeEmpty();
        cut.Find("[data-testid=confirm-email-password-required]");
    }

    [Fact]
    public async Task WhileThePasswordCallIsInFlight_TheSubmitIsDisabled_AndASecondClickPostsNothing()
    {
        RequirePassword();
        var pending = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        Confirmation
            .Setup(x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderPasswordStep();

        await cut.Find("input[data-testid=confirm-email-current-password]").InputAsync(new ChangeEventArgs { Value = "Curr3nt!Pass" });

        // Not awaited yet: each dispatch completes only when the page's handler does, which is after
        // the pending call is answered below.
        var firstClick = cut.Find("[data-testid=confirm-email-password-submit]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() =>
        {
            var submit = cut.Find("[data-testid=confirm-email-password-submit]");
            submit.HasAttribute("disabled").Should().BeTrue();
            submit.GetAttribute("aria-busy").Should().Be("true");
        });
        cut.Find("[data-testid=confirm-email-switch-proof]").HasAttribute("disabled").Should().BeTrue("the proof cannot change mid-call");
        var secondClick = cut.Find("[data-testid=confirm-email-password-submit]").ClickAsync(new MouseEventArgs());

        pending.SetResult(Result.Success());
        await firstClick;
        await secondClick;
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-success]"));
        Confirmation.Verify(
            x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    private void RequirePassword() =>
        Confirmation
            .Setup(x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Unauthorized(
                AuthErrorCodes.EmailConfirmationPasswordRequired, "This account needs its password.", "Test")));

    private void PasswordAnswers(Result result) =>
        Confirmation
            .Setup(x => x.ConfirmEmailWithPasswordAsync(It.IsAny<ConfirmEmailRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private IRenderedComponent<MMCA.Common.UI.Pages.Auth.ConfirmEmail> RenderPasswordStep()
    {
        var cut = RenderPage(Email, "tok-123");
        cut.WaitForAssertion(() => cut.Find("input[data-testid=confirm-email-current-password]"));
        return cut;
    }

    private JSRuntimeInvocationHandler<string?> UseFragmentHandler(string fragment)
    {
        Services.AddScoped<CapabilitiesJsModule>();
        var handler = JSInterop.SetupModule(CapabilitiesModulePath).Setup<string?>("locationHashTake");
        handler.SetResult(fragment);
        return handler;
    }

    private void UseFragment(string fragment)
    {
        Services.AddScoped<CapabilitiesJsModule>();
        JSInterop.SetupModule(CapabilitiesModulePath).Setup<string?>("locationHashTake").SetResult(fragment);
    }
}
