using System.Collections;
using System.Globalization;
using System.Resources;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Resources;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Tests.Infrastructure;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.OAuth;

/// <summary>
/// The code step on <c>/auth/oauth-complete</c>, for an external sign-in to an account with a second factor.
/// It appears only when the exchange answers <c>Authentication.TwoFactorRequired</c>, with the texts and the
/// behavior of the sign-in page's step; the second call carries the page's own completion code and proof-key
/// verifier plus the typed code; an attempt that has ended offers the way back to sign-in.
/// </summary>
public sealed class OAuthCompleteSecondFactorTests : BunitTestBase
{
    private const string CodeField = "input[autocomplete='one-time-code']";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";

    // SharedResource.resx values, the ones the sign-in page shows.
    private const string PromptText = "Enter the code from your authenticator app, or one of your recovery codes.";
    private const string InvalidCodeText = "That code did not work. Check the time on your phone and try again, or use a recovery code.";
    private const string GeneralFailureText = "An error occurred during login. Please try again.";
    private const string EmptyCodeText = "Enter the code from your authenticator app.";

    private static readonly AuthenticationResponse Signed = new("access", "refresh", DateTime.UtcNow.AddMinutes(15));

    private readonly Mock<IAuthUIService> _auth = new();
    private readonly OAuthFlowStateStore _flowState = new(new FakeLocalCacheStore());
    private readonly List<(string Code, string? Verifier, string? TwoFactorCode)> _exchanges = [];

    /// <summary>The exchange: no code asks for one, 123456 signs in, anything else is wrong.</summary>
    private Func<string?, Result<AuthenticationResponse>> _answer = twoFactorCode => twoFactorCode switch
    {
        null or "" => Refused(AuthErrorCodes.TwoFactorRequired, "This account requires a second authentication factor."),
        "123456" => Result.Success(Signed),
        _ => Refused(AuthErrorCodes.TwoFactorInvalid, "The two-factor code is invalid or has expired."),
    };

    public OAuthCompleteSecondFactorTests()
    {
        Services.AddSingleton(_auth.Object);
        Services.AddSingleton(_flowState);
        _auth
            .Setup(a => a.ExchangeOAuthCodeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string code, string? verifier, string? twoFactorCode, CancellationToken _) =>
            {
                _exchanges.Add((code, verifier, twoFactorCode));
                return _answer(twoFactorCode);
            });
    }

    private NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();

    private string CurrentPathAndQuery => new Uri(Navigation.Uri).PathAndQuery;

    [Fact]
    public async Task ASecondFactorIsRequired_ShowsTheCodeStep_AndNoFailure()
    {
        var cut = await RenderAtTheCodeStepAsync();

        var prompt = cut.FindAll("[role='status']").Should().ContainSingle(e => e.TextContent.Trim() == PromptText).Subject;
        prompt.Should().NotBeNull();
        cut.FindAll("[role='alert']").Should().BeEmpty("the provider sign-in worked; the code is the expected next step");
        cut.FindAll("[role='progressbar']").Should().BeEmpty("the page waits for the user, not the other way round");
        cut.Find("button[type='submit']").TextContent.Should().Contain("Verify and sign in");
        cut.Find("label").TextContent.Should().Contain("Authentication code");
    }

    [Fact]
    public async Task TheCodeStep_TakesFocus()
    {
        var cut = await RenderAtTheCodeStepAsync();

        var codeInput = cut.Find(CodeField).GetAttribute("blazor:elementReference");
        codeInput.Should().NotBeNullOrEmpty("precondition: the code input is a captured element");
        await cut.WaitForAssertionAsync(() => JSInterop.Invocations.Should().Contain(i =>
            i.Identifier.Contains("focus", StringComparison.OrdinalIgnoreCase)
            && i.Arguments.OfType<ElementReference>().Any(r => r.Id == codeInput)));
    }

    [Fact]
    public async Task TheCodeStep_LeavesTheAddressAlone()
    {
        var cut = await RenderAtTheCodeStepAsync();
        var before = CurrentPathAndQuery;

        await SubmitCodeAsync(cut, "000000");
        await cut.WaitForAssertionAsync(() => cut.FindAll("[role='alert']").Should().ContainSingle());

        CurrentPathAndQuery.Should().Be(before);
    }

    [Fact]
    public async Task TheRightCode_SignsIn_AndGoesToTheReturnAddress()
    {
        var cut = await RenderAtTheCodeStepAsync("&returnUrl=%2Forders%3Fpage%3D2");

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => CurrentPathAndQuery.Should().Be("/orders?page=2"));
        _exchanges.Should().HaveCount(2);
    }

    [Fact]
    public async Task TheRightCode_WithAnOffSiteReturnAddress_LandsOnTheRoot()
    {
        var cut = await RenderAtTheCodeStepAsync("&returnUrl=https%3A%2F%2Fevil.example%2F");

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => CurrentPathAndQuery.Should().Be("/"));
    }

    [Fact]
    public async Task TheSecondCall_CarriesTheSameCompletionCode_TheVerifier_AndTheTrimmedCode()
    {
        var state = await _flowState.BeginWithCodeVerifierAsync(Verifier, Xunit.TestContext.Current.CancellationToken);
        var cut = RenderAt($"/auth/oauth-complete?code=c-1&state={state}");
        await cut.WaitForAssertionAsync(() => cut.FindAll(CodeField).Should().ContainSingle());

        await SubmitCodeAsync(cut, "  123456  ");

        await cut.WaitForAssertionAsync(() => _exchanges.Should().HaveCount(2));
        _exchanges.Should().Equal(("c-1", Verifier, null), ("c-1", Verifier, "123456"));
    }

    [Fact]
    public async Task AWrongCode_KeepsTheStep_SaysSo_AndTakesAnother()
    {
        var cut = await RenderAtTheCodeStepAsync();

        await SubmitCodeAsync(cut, "000000");

        await cut.WaitForAssertionAsync(() => cut.Find("[role='alert']").TextContent.Trim().Should().Be(InvalidCodeText));
        cut.FindAll(CodeField).Should().ContainSingle("a wrong code keeps the user on the code step");
        cut.Find(CodeField).GetAttribute("value").Should().BeNullOrEmpty("the refused code is cleared for the next try");

        await SubmitCodeAsync(cut, "123456");
        await cut.WaitForAssertionAsync(() => CurrentPathAndQuery.Should().Be("/"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task AnEmptyCode_IsNotSent(string? typed)
    {
        var cut = await RenderAtTheCodeStepAsync();

        await SubmitCodeAsync(cut, typed);

        await cut.WaitForAssertionAsync(() => cut.Find("[role='alert']").TextContent.Trim().Should().Be(EmptyCodeText));
        cut.FindAll(CodeField).Should().ContainSingle();
        _exchanges.Should().ContainSingle();
    }

    [Fact]
    public async Task AnAttemptThatEnded_DropsTheStep_AndOffersTheWayBackToSignIn()
    {
        var cut = await RenderAtTheCodeStepAsync();
        _answer = _ => Refused("Http.400", "The sign-in code is invalid or has expired.", Error.Validation);

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() =>
            cut.Find("[role='alert']").TextContent.Should().Contain("The sign-in code is invalid or has expired."));
        cut.FindAll(CodeField).Should().BeEmpty("no code can complete an attempt that has ended");
        cut.FindAll("a[href='/login']").Should().ContainSingle();
        CurrentPathAndQuery.Should().StartWith("/auth/oauth-complete");
    }

    [Fact]
    public async Task ALockedAccount_SaysSo_AndKeepsTheStep()
    {
        var cut = await RenderAtTheCodeStepAsync();
        _answer = _ => Refused("Auth.TooManyAttempts", "Too many failed login attempts. Please try again later.", Error.TooManyRequests);

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => cut.FindAll("[role='alert']").Should().ContainSingle());
        cut.FindAll(CodeField).Should().ContainSingle("the attempt is still waiting on the server");
    }

    [Fact]
    public async Task AnyOtherRefusal_DropsTheStep_AndOffersTheWayBackToSignIn()
    {
        var cut = await RenderAtTheCodeStepAsync();
        _answer = _ => Refused("Auth.AccountDeactivated", "This account is deactivated.", Error.Forbidden);

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => cut.Find("[role='alert']").TextContent.Should().Contain("This account is deactivated."));
        cut.FindAll(CodeField).Should().BeEmpty("the server ended the attempt with this refusal");
        cut.FindAll("a[href='/login']").Should().ContainSingle();
    }

    // What the client reports when the call itself failed: no connection, a timeout, a 5xx without a
    // problem body, and a 5xx with one.
    [Theory]
    [InlineData("Http.TransportFailure", false)]
    [InlineData("Http.Timeout", false)]
    [InlineData("Http.500", false)]
    [InlineData("Http.503", true)]
    [InlineData("Test.StoreDown", true)]
    public async Task ACallThatFailed_KeepsTheStep_SaysSo_AndCanBeTriedAgain(string errorCode, bool unavailable)
    {
        var cut = await RenderAtTheCodeStepAsync();
        var answer = _answer;
        _answer = _ => Refused(errorCode, "What the client reports.", unavailable ? Error.Unavailable : Error.Unexpected);

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => cut.Find("[role='alert']").TextContent.Trim().Should().Be(GeneralFailureText));
        cut.FindAll(CodeField).Should().ContainSingle("the attempt is still waiting on the server");
        _answer = answer;
        await SubmitCodeAsync(cut, "123456");
        await cut.WaitForAssertionAsync(() => CurrentPathAndQuery.Should().Be("/"));
        _exchanges[^1].Code.Should().Be("c-1");
    }

    [Fact]
    public async Task ACallThatThrew_KeepsTheStep_SaysSo_AndCanBeTriedAgain()
    {
        var cut = await RenderAtTheCodeStepAsync();
        var answer = _answer;
        _answer = _ => throw new InvalidOperationException("Test failure.");

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => cut.Find("[role='alert']").TextContent.Trim().Should().Be(GeneralFailureText));
        _answer = answer;
        await SubmitCodeAsync(cut, "123456");
        await cut.WaitForAssertionAsync(() => CurrentPathAndQuery.Should().Be("/"));
    }

    // The server has completed the sign-in here, so the attempt is spent, though the client reports a fault.
    [Theory]
    [InlineData(AuthUIService.TokenStorageUnavailableCode, "The session could not be stored on this device. Try again.")]
    [InlineData(AuthUIService.MissingAccessTokenCode, "The sign-in response carried no access token.")]
    public async Task ASignInThisDeviceCouldNotKeep_DropsTheStep_SaysSo_AndOffersTheWayBackToSignIn(string errorCode, string message)
    {
        var cut = await RenderAtTheCodeStepAsync();
        _answer = _ => Refused(errorCode, message, Error.Unexpected);

        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => cut.Find("[role='alert']").TextContent.Should().Contain(message));
        cut.FindAll(CodeField).Should().BeEmpty("the code was spent, so trying again could only fail");
        cut.FindAll("a[href='/login']").Should().ContainSingle();
    }

    [Fact]
    public async Task ALateAnswerToTheAttemptBefore_LeavesTheNewAttemptAlone()
    {
        var cut = await RenderAtTheCodeStepAsync();
        var late = new TaskCompletionSource<Result<AuthenticationResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth
            .Setup(a => a.ExchangeOAuthCodeAsync("c-1", It.IsAny<string?>(), "000000", It.IsAny<CancellationToken>()))
            .Returns(late.Task);
        await cut.Find(CodeField).InputAsync("000000");
        var submit = cut.Find("form").SubmitAsync();
        var state = await _flowState.BeginAsync(Xunit.TestContext.Current.CancellationToken);
        Navigation.NavigateTo($"/auth/oauth-complete?code=c-2&state={state}");
        await cut.WaitForAssertionAsync(() => _exchanges.Should().HaveCount(2));
        await cut.WaitForAssertionAsync(() => cut.FindAll(CodeField).Should().ContainSingle());
        await cut.Find(CodeField).InputAsync("123456");

        late.SetResult(Refused("Http.400", "The sign-in code is invalid or has expired.", Error.Validation));
        await submit;

        cut.FindAll("[role='alert']").Should().BeEmpty("the answer is about the attempt this page has left");
        cut.Find(CodeField).GetAttribute("value").Should().Be("123456");
        await cut.Find("form").SubmitAsync();
        await cut.WaitForAssertionAsync(() => CurrentPathAndQuery.Should().Be("/"));
        _exchanges[^1].Should().Be(("c-2", null, "123456"));
    }

    // The words are the page's own; that they come from the language's own resources is not.
    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    public async Task TheCodeStep_HasItsOnePageHeading_InTheUsersLanguage(string culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            var cut = await RenderAtTheCodeStepAsync();

            var heading = cut.FindAll("h1").Should().ContainSingle().Subject.TextContent.Trim();
            heading.Should().NotBeEmpty();
            TextsOf(culture).Should().Contain(heading);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task TheCodeStep_OffersTheWayBackToSignIn()
    {
        var cut = await RenderAtTheCodeStepAsync();

        cut.FindAll("a[href='/login']").Should().ContainSingle("someone without their code can sign in another way");
    }

    [Fact]
    public async Task ALaterRender_AtTheCodeStep_DoesNotExchangeAgain()
    {
        var cut = await RenderAtTheCodeStepAsync();

        cut.Render();
        await cut.Find(CodeField).InputAsync("12");
        cut.Render();

        cut.FindAll(CodeField).Should().ContainSingle();
        _exchanges.Should().ContainSingle();
    }

    [Fact]
    public async Task ANewCompletionAddress_AtTheCodeStep_StartsOver_WithTheNewCode()
    {
        // A native head re-delivers a completion deep link to the page already showing.
        var cut = await RenderAtTheCodeStepAsync();
        await cut.Find(CodeField).InputAsync("99");
        var state = await _flowState.BeginAsync(Xunit.TestContext.Current.CancellationToken);

        Navigation.NavigateTo($"/auth/oauth-complete?code=c-2&state={state}");
        await cut.WaitForAssertionAsync(() => _exchanges.Should().HaveCount(2));
        await cut.WaitForAssertionAsync(() => cut.FindAll(CodeField).Should().ContainSingle());
        cut.Find(CodeField).GetAttribute("value").Should().BeNullOrEmpty("the half-typed code belonged to the attempt before");
        await SubmitCodeAsync(cut, "123456");

        await cut.WaitForAssertionAsync(() => _exchanges.Should().HaveCount(3));
        _exchanges[^1].Should().Be(("c-2", null, "123456"));
    }

    [Fact]
    public async Task InSpanish_TheStepSpeaksSpanish()
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("es");
        try
        {
            var cut = await RenderAtTheCodeStepAsync();

            cut.Markup.Should().Contain("Introduzca el c\u00f3digo de su aplicaci\u00f3n de autenticaci\u00f3n o uno de sus c\u00f3digos de recuperaci\u00f3n.");
            cut.Find("button[type='submit']").TextContent.Should().Contain("Verificar e iniciar sesi\u00f3n");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task Control_AnAccountWithoutASecondFactor_NeverSeesTheStep()
    {
        _answer = _ => Result.Success(Signed);
        var state = await _flowState.BeginAsync(Xunit.TestContext.Current.CancellationToken);

        var cut = RenderAt($"/auth/oauth-complete?code=c-1&state={state}&returnUrl=%2Forders");

        await cut.WaitForAssertionAsync(() => CurrentPathAndQuery.Should().Be("/orders"));
        cut.FindAll(CodeField).Should().BeEmpty();
        _exchanges.Should().Equal(("c-1", null, null));
    }

    // The resource values of exactly this language: English is the neutral file, Spanish a satellite.
    private static IEnumerable<string?> TextsOf(string culture)
    {
        var language = string.Equals(culture, "en", StringComparison.Ordinal) ? CultureInfo.InvariantCulture : new CultureInfo(culture);
        return new ResourceManager(typeof(SharedResource))
            .GetResourceSet(language, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>()
            .Select(static e => e.Value as string);
    }

    private static Result<AuthenticationResponse> Refused(
        string code,
        string message,
        Func<string, string, string?, string?, Error>? type = null) =>
        Result.Failure<AuthenticationResponse>((type ?? Error.Unauthorized)(code, message, "Exchange", null));

    private async Task<IRenderedComponent<OAuthComplete>> RenderAtTheCodeStepAsync(string extraQuery = "")
    {
        var state = await _flowState.BeginAsync(Xunit.TestContext.Current.CancellationToken);
        var cut = RenderAt($"/auth/oauth-complete?code=c-1&state={state}{extraQuery}");
        await cut.WaitForAssertionAsync(() => cut.FindAll(CodeField).Should().ContainSingle("the exchange answered that a second factor is required"));
        return cut;
    }

    private IRenderedComponent<OAuthComplete> RenderAt(string relativeUri)
    {
        Navigation.NavigateTo(relativeUri);
        return RenderUnderTest<OAuthComplete>(_ => { });
    }

    private static async Task SubmitCodeAsync(IRenderedComponent<OAuthComplete> cut, string? typed)
    {
        if (typed is not null)
        {
            await cut.Find(CodeField).InputAsync(typed);
        }

        await cut.Find("form").SubmitAsync();
    }
}
