using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.StoredPreferences;

/// <summary>The stored-preference facts after a password sign-in on <c>/login</c>, landing on its return address.</summary>
public sealed class LoginStoredPreferencesTests : StoredPreferencesAfterSignInTestsBase
{
    public LoginStoredPreferencesTests()
    {
        var auth = new Mock<IAuthUIService>();
        auth.Setup(a => a.LoginAsync(It.IsAny<LoginRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(SignedIn());
        Services.AddSingleton(auth.Object);
    }

    protected override string Destination => "/orders?page=2";

    protected override async Task<IRenderedComponent<IComponent>> CompleteSignInAsync(Action beforeCompleting)
    {
        Navigation.NavigateTo($"/login?returnUrl={Uri.EscapeDataString(Destination)}");
        beforeCompleting();
        var cut = RenderUnderTest<Login>(_ => { });
        await cut.Find("input[autocomplete^='email']").InputAsync(new ChangeEventArgs { Value = "ada@example.com" });
        await cut.Find("input[autocomplete='current-password']").InputAsync(new ChangeEventArgs { Value = "Str0ng!Passw0rd" });
        await cut.Find("form").SubmitAsync();
        return cut;
    }
}
