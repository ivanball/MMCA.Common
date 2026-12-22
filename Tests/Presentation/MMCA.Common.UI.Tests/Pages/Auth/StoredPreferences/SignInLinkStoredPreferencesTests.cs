using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Pages.Auth.SignInLinks;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Capabilities;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.StoredPreferences;

/// <summary>The stored-preference facts after an emailed link is redeemed on <c>/auth/sign-in-link</c>.</summary>
public sealed class SignInLinkStoredPreferencesTests : StoredPreferencesAfterSignInTestsBase
{
    public SignInLinkStoredPreferencesTests()
    {
        var links = new Mock<ISignInLinkUIService>();
        links.Setup(l => l.RedeemSignInLinkAsync("ada@example.com", "tok-1", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SignedIn());
        Services.AddSingleton(links.Object);
        Services.AddSingleton(Options.Create(new SignInSettings { SignInLinkLandingPath = Destination }));
        Services.AddScoped<CapabilitiesJsModule>();
        JSInterop.SetupModule("./_content/MMCA.Common.UI/capabilities-interop.js")
            .Setup<string?>("locationHashTake", _ => true)
            .SetResult("email=ada%40example.com&token=tok-1");
    }

    protected override string Destination => "/my-schedule";

    protected override async Task<IRenderedComponent<IComponent>> CompleteSignInAsync(Action beforeCompleting)
    {
        const string continueButton = "[data-testid=sign-in-link-continue]";
        Navigation.NavigateTo("/auth/sign-in-link");
        beforeCompleting();
        var cut = RenderUnderTest<SignInLink>(_ => { });
        await cut.WaitForAssertionAsync(() => cut.Find(continueButton));
        await cut.Find(continueButton).ClickAsync();
        return cut;
    }
}
