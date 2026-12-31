global using MauiCultureStore = MMCA.Common.UI.Tests.Services.Culture.FakeMauiCultureStore;

using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Maui.Globalization;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Culture;
using MMCA.Common.UI.Services.Preferences;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Culture;

/// <summary>
/// The MAUI head's <see cref="ICultureApplier"/>. Its callers hand it the whole job of leaving the page,
/// so it lands on the return path whether or not it switched: a language the app does not have changes
/// nothing and saves nothing. The type ships in the MAUI-TFM package and reaches MAUI only through its
/// culture store, so the test project compiles it as linked source over
/// <see cref="FakeMauiCultureStore"/>.
/// </summary>
public sealed class MauiCultureApplierTests : BunitTestBase
{
    public MauiCultureApplierTests() => FakeMauiCultureStore.Steps.Clear();

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    [Theory]
    [InlineData("fr", "/orders?page=2", "/orders?page=2")]
    [InlineData("not a culture", "/orders", "/orders")]
    [InlineData("fr", "", "/")]
    [InlineData("fr", "   ", "/")]
    public async Task AnUnsupportedCulture_ChangesAndSavesNothing_AndStillLandsOnTheReturnPath(string culture, string returnPath, string expected)
    {
        await new MauiCultureApplier(Navigation).ApplyAsync(culture, returnPath, Xunit.TestContext.Current.CancellationToken);

        AssertNoSwitch();
        var landing = Navigation.History.Should().ContainSingle("the caller navigates no further").Which;
        landing.Uri.Should().Be(expected);
        landing.Options.ForceLoad.Should().BeTrue("every component re-reads the state the caller changed");
        landing.Options.ReplaceHistoryEntry.Should().BeTrue("Back must not show the sign-in form again");
    }

    [Fact]
    public async Task SigningIn_WithAnUnsupportedStoredLanguage_LeavesTheLoginPage()
    {
        Services.AddUIShared(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["Api:ApiEndpoint"] = "https://api.test/" })
            .Build());
        var auth = new Mock<IAuthUIService>();
        auth.Setup(a => a.LoginAsync(It.IsAny<LoginRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new AuthenticationResponse("access", "refresh", DateTime.UtcNow.AddMinutes(15))));
        var reader = new Mock<IUserPreferenceReader>();
        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new UserPreferences("fr", null));
        Services.AddSingleton(auth.Object);
        Services.AddSingleton(reader.Object);
        Services.AddScoped<ICultureApplier, MauiCultureApplier>();
        Navigation.NavigateTo("/login?returnUrl=%2Forders");

        var cut = RenderUnderTest<Login>(_ => { });
        await cut.Find("input[autocomplete^='email']").InputAsync(new ChangeEventArgs { Value = "ada@example.com" });
        await cut.Find("input[autocomplete='current-password']").InputAsync(new ChangeEventArgs { Value = "Str0ng!Passw0rd" });
        await cut.Find("form").SubmitAsync();

        await EventuallyAsync(() => Navigation.Uri.Should().EndWith("/orders"));
        AssertNoSwitch();
    }

    // Control: a language the app has.
    [Fact]
    public async Task ASupportedCulture_IsSavedAndActive_BeforeTheReload()
    {
        Navigation.LocationChanged += (_, _) => FakeMauiCultureStore.Steps.Add("left the page");

        await new MauiCultureApplier(Navigation).ApplyAsync("es", "/orders", Xunit.TestContext.Current.CancellationToken);

        FakeMauiCultureStore.Steps.Should().Equal("saved es", "active es", "left the page");
        Navigation.History.Should().ContainSingle().Which.Uri.Should().Be("/orders");
    }

    private static void AssertNoSwitch() => FakeMauiCultureStore.Steps.Should().BeEmpty("the language stays as it was, now and at the next start");
}

/// <summary>Stands in for the store that writes the device preference and the process culture: what it was asked to do.</summary>
internal static class FakeMauiCultureStore
{
    public static List<string> Steps { get; } = [];

    public static void Save(string culture) => Steps.Add($"saved {culture}");

    public static void ApplyToProcess(string culture) => Steps.Add($"active {culture}");
}
