using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Tests.Infrastructure;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.StoredPreferences;

/// <summary>The stored-preference facts after an external sign-in, completed on <c>/auth/oauth-complete</c>.</summary>
public sealed class OAuthCompleteStoredPreferencesTests : StoredPreferencesAfterSignInTestsBase
{
    private readonly OAuthFlowStateStore _flowState = new(new FakeLocalCacheStore());

    public OAuthCompleteStoredPreferencesTests()
    {
        var auth = new Mock<IAuthUIService>();
        auth.Setup(a => a.ExchangeOAuthCodeAsync("c-1", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SignedIn());
        Services.AddSingleton(auth.Object);
        Services.AddSingleton(_flowState);
    }

    protected override string Destination => "/orders?page=2";

    protected override async Task<IRenderedComponent<IComponent>> CompleteSignInAsync(Action beforeCompleting)
    {
        var state = await _flowState.BeginAsync(Xunit.TestContext.Current.CancellationToken);
        Navigation.NavigateTo($"/auth/oauth-complete?code=c-1&state={state}&returnUrl={Uri.EscapeDataString(Destination)}");
        beforeCompleting();
        return RenderUnderTest<OAuthComplete>(_ => { });
    }
}
