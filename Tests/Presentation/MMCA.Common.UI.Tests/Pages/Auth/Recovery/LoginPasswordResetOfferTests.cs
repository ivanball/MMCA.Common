using System.Globalization;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Services.Navigation;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.Recovery;

/// <summary>
/// <see cref="SignInSettings.OfferPasswordReset"/>: an app whose API has no password recovery shows no
/// way there on the sign-in page, neither as a link, nor as a button, nor in the words of the notice for
/// an address that already has an account. By default both ways are there.
/// </summary>
public sealed class LoginPasswordResetOfferTests : BunitTestBase
{
    private const string Email = "ada@example.com";
    private const string LinkSelector = "a[href='/forgot-password']";
    private const string ButtonSelector = "[data-testid='login-reset-password']";
    private const string NoticeSelector = "[data-testid='login-existing-account']";

    public LoginPasswordResetOfferTests()
    {
        Services.AddSingleton(new Mock<IAuthUIService>().Object);
        Services.AddSingleton(new OAuthFlowStateStore(new Mock<ILocalCacheStore>().Object));
        Services.AddSingleton(new Mock<IOAuthUISettings>().Object);
        Services.AddSingleton(Options.Create(new ApiSettings()));
    }

    [Theory]
    [InlineData("en-US", "You already have an account with ada@example.com. Sign in.")]
    [InlineData("es-ES", "Ya tiene una cuenta con ada@example.com. Inicie sesi\u00F3n.")]
    public void Off_TheExistingAccountNotice_SpeaksOfSigningInOnly(string culture, string expected)
    {
        Offer(false);

        var cut = RenderForAnExistingAccount(culture);

        cut.Find(NoticeSelector).TextContent.Trim().Should().Be(expected);
        cut.FindAll(ButtonSelector).Should().BeEmpty();
        cut.FindAll(LinkSelector).Should().BeEmpty();
    }

    [Fact]
    public void Off_APlainVisit_HasNoWayToForgotPassword()
    {
        Offer(false);

        var cut = RenderUnderTest<Login>(_ => { });

        cut.Find("button[type='submit']").Should().NotBeNull("the page itself still signs people in");
        cut.Markup.Should().NotContain("forgot-password").And.NotContain("Forgot your password?");
    }

    [Theory]
    [InlineData("en-US", true, "Forgot your password?", "Reset password", "reset your password")]
    [InlineData("en-US", null, "Forgot your password?", "Reset password", "reset your password")]
    [InlineData("es-ES", true, "\u00BFOlvid\u00F3 su contrase\u00F1a?", "Restablecer contrase\u00F1a", "restablezca su contrase\u00F1a")]
    [InlineData("es-ES", null, "\u00BFOlvid\u00F3 su contrase\u00F1a?", "Restablecer contrase\u00F1a", "restablezca su contrase\u00F1a")]
    public void OnOrLeftAtItsDefault_BothWaysAreThere(string culture, bool? offered, string link, string button, string notice)
    {
        Offer(offered);

        var cut = RenderForAnExistingAccount(culture);

        cut.Find(LinkSelector).TextContent.Trim().Should().Be(link);
        cut.Find(ButtonSelector).TextContent.Trim().Should().Be(button);
        cut.Find(NoticeSelector).TextContent.Should().Contain(Email).And.Contain(notice);
    }

    // Null leaves the settings unregistered: the default an app gets that never names the key.
    private void Offer(bool? offered)
    {
        if (offered is { } value)
        {
            Services.AddSingleton(Options.Create(new SignInSettings { OfferPasswordReset = value }));
        }
    }

    private IRenderedComponent<Login> RenderForAnExistingAccount(string culture)
    {
        AuthEmailPrefill.NavigateWithEmail(
            Services.GetRequiredService<BunitNavigationManager>(), "/login", Email, existingAccount: true);
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return RenderUnderTest<Login>(_ => { });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
