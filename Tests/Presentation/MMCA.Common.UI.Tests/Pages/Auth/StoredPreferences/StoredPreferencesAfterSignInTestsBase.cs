using System.Globalization;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Services.Culture;
using MMCA.Common.UI.Services.Preferences;
using MMCA.Common.UI.Theme;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.StoredPreferences;

/// <summary>
/// What a returning user gets after a completed sign-in, whichever page completed it (ADR-027/028):
/// the stored theme is in force before the page is left, a stored language that differs is switched
/// through the head's <see cref="ICultureApplier"/> with that page's destination, and anything else
/// (the same language, none, a failed read) lands on the destination with a full page load. One
/// subclass per page.
/// </summary>
public abstract class StoredPreferencesAfterSignInTestsBase : BunitTestBase
{
    private readonly CultureInfo _originalUICulture = CultureInfo.CurrentUICulture;
    private readonly Mock<IUserPreferenceReader> _reader = new();
    private readonly RecordingCultureApplier _applier = new();

    protected StoredPreferencesAfterSignInTestsBase()
    {
        // Composed as a head composes the shared UI, so the page resolves whatever it needs from the
        // real registrations; the doubles below are registered after it (last registration wins).
        Services.AddUIShared(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["Api:ApiEndpoint"] = "https://api.test/" })
            .Build());
        Services.AddSingleton(_reader.Object);
        Services.AddSingleton<ICultureApplier>(_applier);
    }

    /// <summary>Gets the path and query this page lands a signed-in user on.</summary>
    protected abstract string Destination { get; }

    protected BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    private ThemeService Theme => Services.GetRequiredService<ThemeService>();

    [Fact]
    public async Task StoredTheme_IsInForceBeforeThePageIsLeft()
    {
        Stored(culture: null, theme: "dark");
        bool? darkWhenLeaving = null;

        await SignInAsync(beforeCompleting: () => Navigation.LocationChanged += (_, _) => darkWhenLeaving = Theme.IsDarkMode);

        AssertLandedOnTheDestination();
        darkWhenLeaving.Should().BeTrue("a full page load discards a theme that is not stored yet");
    }

    [Fact]
    public async Task StoredCultureThatDiffers_IsHandedToTheApplierWithThisPagesDestination()
    {
        Stored(culture: "es", theme: "dark");

        await SignInAsync();

        await WaitUntilAsync(() => _applier.Calls.Should().Equal(("es", Destination)));
        Theme.IsDarkMode.Should().BeTrue("the language switch leaves the page, so the theme goes first");
        FullPageLoads().Should().BeEmpty("the applier owns landing on the destination; a second navigation would race it");
        Alerts().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("en-US")]
    [InlineData("EN-us")]
    public async Task SameOrAbsentCulture_LandsOnTheDestination_WithTheThemeApplied(string? culture)
    {
        Stored(culture, theme: "light");
        await Theme.SetDarkModeAsync(true);

        await SignInAsync();

        AssertLandedOnTheDestination();
        Theme.IsDarkMode.Should().BeFalse("the stored theme applies whether or not the language changes");
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(InvalidOperationException))]
    public async Task FailingPreferenceRead_StillLandsOnTheDestination_WithNoError(Type failure)
    {
        var asked = false;
        _reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .Callback(() => asked = true)
            .ThrowsAsync((Exception)Activator.CreateInstance(failure)!);

        await SignInAsync();

        AssertLandedOnTheDestination();
        asked.Should().BeTrue("a read that never happened proves nothing about a failing one");
    }

    [Fact]
    public async Task ThemeTheBrowserCannotStore_StillLandsOnTheDestination_WithNoError()
    {
        Stored(culture: null, theme: "dark");
        var store = ThemeStorageThatFails();

        await SignInAsync();

        AssertLandedOnTheDestination();
        store.Invocations.Should().NotBeEmpty("a theme nobody tried to store proves nothing about a failing store");
    }

    [Fact]
    public async Task ThemeTheBrowserCannotStore_StillSwitchesToTheStoredCulture()
    {
        Stored(culture: "es", theme: "dark");
        var store = ThemeStorageThatFails();

        await SignInAsync();

        await WaitUntilAsync(() => _applier.Calls.Should().Equal(("es", Destination)));
        store.Invocations.Should().NotBeEmpty("a theme nobody tried to store proves nothing about a failing store");
        FullPageLoads().Should().BeEmpty("the applier owns landing on the destination");
        Alerts().Should().BeEmpty("the user is signed in; preferences are best effort");
    }

    [Fact]
    public async Task ReaderThatReturnsNull_CountsAsNoStoredPreferences()
    {
        _reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync((UserPreferences)null!);

        await SignInAsync();

        AssertLandedOnTheDestination();
        _reader.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Once());
    }

    protected static Result<AuthenticationResponse> SignedIn() =>
        Result.Success(new AuthenticationResponse("access", "refresh", DateTime.UtcNow.AddMinutes(15)));

    /// <summary>Renders the page, completes the sign-in, and returns the rendered page.</summary>
    /// <param name="beforeCompleting">Runs once the page is at its own address, before the sign-in completes.</param>
    protected abstract Task<IRenderedComponent<IComponent>> CompleteSignInAsync(Action beforeCompleting);

    protected override void Dispose(bool disposing)
    {
        CultureInfo.CurrentUICulture = _originalUICulture;
        base.Dispose(disposing);
    }

    private IRenderedComponent<IComponent>? Page { get; set; }

    private void Stored(string? culture, string? theme) =>
        _reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new UserPreferences(culture, theme));

    /// <summary>Makes theme.js refuse to store a theme, as a browser with storage blocked does.</summary>
    private JSRuntimeInvocationHandler ThemeStorageThatFails()
    {
        var store = JSInterop.SetupModule("./_content/MMCA.Common.UI/theme.js").SetupVoid("set", _ => true);
        store.SetException(new JSException("SecurityError: storage is disabled"));
        return store;
    }

    private async Task SignInAsync(Action? beforeCompleting = null)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        Page = await CompleteSignInAsync(beforeCompleting ?? (() => { }));
    }

    private void AssertLandedOnTheDestination()
    {
        Page!.WaitForAssertion(() => FullPageLoads().Should().Equal(Destination));
        _applier.Calls.Should().BeEmpty("there is no language to switch to");
        Alerts().Should().BeEmpty("the user is signed in; preferences are best effort");
    }

    private Task WaitUntilAsync(Action assertion) => Page!.WaitForAssertionAsync(assertion);

    private IEnumerable<string> FullPageLoads() =>
        Navigation.History.Where(entry => entry.Options.ForceLoad).Select(entry => new Uri(Navigation.ToAbsoluteUri(entry.Uri).AbsoluteUri).PathAndQuery);

    private IEnumerable<string> Alerts() => Page!.FindAll("[role=alert]").Select(alert => alert.TextContent);

    /// <summary>Records the switches it was asked for and navigates nowhere, so a page that also navigates is seen.</summary>
    private sealed class RecordingCultureApplier : ICultureApplier
    {
        public List<(string Culture, string ReturnPath)> Calls { get; } = [];

        public Task ApplyAsync(string culture, string returnPath, CancellationToken cancellationToken = default)
        {
            Calls.Add((culture, returnPath));
            return Task.CompletedTask;
        }
    }
}
