using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Services.Preferences;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.Lifetime;

/// <summary>
/// Store run 7 D8: submitting an account form before its page was interactive posted the raw form, which no
/// endpoint accepts (HTTP 400). The server-rendered submit is disabled, and enabled once the page is live.
/// </summary>
public sealed class AuthSubmitBeforeInteractiveTests : BunitTestBase
{
    public AuthSubmitBeforeInteractiveTests()
    {
        Services.AddSingleton(new Mock<IAuthUIService>().Object);
        Services.AddSingleton(new OAuthFlowStateStore(new Mock<ILocalCacheStore>().Object));
        Services.AddSingleton(new Mock<IOAuthUISettings>().Object);
        Services.AddSingleton(Options.Create(new ApiSettings()));
        Services.AddSingleton(new Mock<IUserPreferenceReader>().Object);
    }

    [Theory]
    [InlineData(typeof(Login))]
    [InlineData(typeof(Register))]
    [InlineData(typeof(ForgotPassword))]
    [InlineData(typeof(ResetPassword))]
    public void Submit_IsDisabledWhileTheServerRendersThePage(Type page) =>
        SubmitIsDisabled(page, isInteractive: false).Should().BeTrue();

    [Theory]
    [InlineData(typeof(Login))]
    [InlineData(typeof(Register))]
    [InlineData(typeof(ForgotPassword))]
    [InlineData(typeof(ResetPassword))]
    public void Submit_IsEnabledOnceThePageIsInteractive(Type page) =>
        SubmitIsDisabled(page, isInteractive: true).Should().BeFalse();

    private bool SubmitIsDisabled(Type page, bool isInteractive)
    {
        // After every Services.Add call: SetRendererInfo freezes the service provider.
        SetRendererInfo(new RendererInfo(isInteractive ? "Server" : "Static", isInteractive));
        var cut = RenderUnderTest<DynamicComponent>(p => p.Add(c => c.Type, page));
        return cut.Find("button[type='submit']").HasAttribute("disabled");
    }
}
