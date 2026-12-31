using System.Text.Json;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Passkeys;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Capabilities.Auth;
using MMCA.Common.UI.Services.Preferences;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.StoredPreferences;

/// <summary>
/// The sign-in page once the user is signed in, by password or by passkey: a preference read that
/// fails lands them on the return address like any other sign-in, because the tokens are already
/// stored and an error would tell a signed-in user the sign-in failed.
/// </summary>
public sealed class LoginFailingPreferenceReadTests : BunitTestBase
{
    private static readonly Result<AuthenticationResponse> SignedIn =
        Result.Success(new AuthenticationResponse("access", "refresh", new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc)));

    private readonly Mock<IAuthUIService> _auth = new();

    public LoginFailingPreferenceReadTests()
    {
        // Composed as a head composes the shared UI; the doubles are registered after it.
        Services.AddUIShared(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["Api:ApiEndpoint"] = "https://api.test/" })
            .Build());
        var reader = new Mock<IUserPreferenceReader>();
        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("network down"));
        Services.AddSingleton(reader.Object);
        Services.AddSingleton(_auth.Object);
    }

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    [Fact]
    public async Task PasswordSignIn_StillLandsOnTheReturnAddress_WithNoError()
    {
        _auth.Setup(a => a.LoginAsync(It.IsAny<LoginRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(SignedIn);
        var cut = RenderLogin();

        await cut.Find("input[autocomplete^='email']").InputAsync(new ChangeEventArgs { Value = "ada@example.com" });
        await cut.Find("input[autocomplete='current-password']").InputAsync(new ChangeEventArgs { Value = "Str0ng!Passw0rd" });
        await cut.Find("form").SubmitAsync();

        AssertLandedOnOrders(cut);
    }

    [Fact]
    public async Task PasskeySignIn_StillLandsOnTheReturnAddress_WithNoError()
    {
        var passkeys = new Mock<IPasskeyUIService>();
        passkeys.Setup(p => p.BeginSignInAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new PasskeyOptionsResponse("flow-1", JsonSerializer.SerializeToElement(new { challenge = "abc" }))));
        passkeys.Setup(p => p.SignInAsync(It.IsAny<PasskeySignInRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(SignedIn);
        var capability = new Mock<IPasskeyCapability>();
        capability.SetupGet(c => c.IsAvailable).Returns(true);
        capability.Setup(c => c.GetAsync(It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonSerializer.SerializeToElement(new { id = "cred" }));
        Services.AddSingleton(passkeys.Object);
        Services.AddSingleton(capability.Object);
        Services.AddSingleton(Options.Create(new SignInSettings { OfferPasskeys = true }));
        var cut = RenderLogin();

        await cut.Find("[data-testid='login-passkey-sign-in']").ClickAsync();

        AssertLandedOnOrders(cut);
    }

    private IRenderedComponent<Login> RenderLogin()
    {
        Navigation.NavigateTo("/login?returnUrl=%2Forders");
        return RenderUnderTest<Login>(_ => { });
    }

    private void AssertLandedOnOrders(IRenderedComponent<Login> cut)
    {
        cut.WaitForAssertion(() => new Uri(Navigation.Uri).AbsolutePath.Should().Be("/orders"));
        Navigation.History.First().Options.ForceLoad.Should().BeTrue("every component re-reads the new auth state");
        Navigation.History.First().Options.ReplaceHistoryEntry.Should().BeTrue("Back must not show the sign-in form again");
        cut.FindAll("[role='alert']").Should().BeEmpty("the user is signed in; preferences are best effort");
    }
}
