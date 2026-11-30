using System.Globalization;
using AngleSharp.Dom;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Navigation;
using MMCA.Common.UI.Tests.Services.Navigation;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth;

/// <summary>
/// bUnit tests for the signed-in devices page: the loaded/empty/failed render states, the two
/// deliberately different revoke paths (one row versus the whole account), and the busy lockout that
/// keeps a second click from racing the reload.
/// <para>
/// The row for the current device is the interesting one: it must carry the "this device" marker and
/// must NOT offer a per-row sign-out, because revoking it from a row would leave the app running on
/// a dead session until the access token expired.
/// </para>
/// </summary>
public sealed class SessionsTests : BunitTestBase
{
    private const string ChromeOnWindows =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private const string FirefoxOnMac =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10.15; rv:127.0) Gecko/20100101 Firefox/127.0";

    private const string CurrentDeviceButtonSelector = "button[aria-label=\"Sign out of Chrome on Windows\"]";
    private const string OtherDeviceButtonSelector = "button[aria-label=\"Sign out of Firefox on macOS\"]";

    private static readonly Guid CurrentSessionId =
        new(0x11111111, 0x1111, 0x1111, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11);
    private static readonly Guid OtherSessionId =
        new(0x22222222, 0x2222, 0x2222, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22);
    private static readonly DateTime CreatedAt = new(2026, 8, 1, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = new(2026, 9, 1, 9, 30, 0, DateTimeKind.Utc);

    private readonly Mock<IAuthUIService> _auth = new();
    private readonly Mock<IToastService> _toast = new();
    private readonly Mock<IAppDialogService> _dialogs = new();

    public SessionsTests()
    {
        Services.AddSingleton(_auth.Object);
        // Registered after the base class's default facade so this wins, and the page's toasts can
        // be counted without rendering a snackbar provider.
        Services.AddSingleton<IToastService>(_toast.Object);
        // Both revoke paths ask first. The double confirms by default so the revoke tests below
        // exercise the action itself; the confirm tests decline explicitly.
        Services.AddSingleton<IAppDialogService>(_dialogs.Object);
        _dialogs.Setup(d => d.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(true);

        _auth.Setup(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Loaded(CurrentDevice(), OtherDevice()));
        _auth.Setup(a => a.RevokeSessionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        _auth.Setup(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        // The sign-in history below the device list (T13) is empty by default, so it adds no table
        // and no row to the device-list assertions; the history tests arrange their own.
        _auth.Setup(a => a.GetSignInsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success<IReadOnlyList<SignInSummaryResponse>>([]));
    }

    private static RefreshSessionSummaryResponse CurrentDevice() =>
        new(CurrentSessionId, CreatedAt, ExpiresAt, "203.0.113.7", ChromeOnWindows, IsCurrent: true);

    private static RefreshSessionSummaryResponse OtherDevice(string? ipAddress = "198.51.100.4", string? userAgent = FirefoxOnMac) =>
        new(OtherSessionId, CreatedAt, ExpiresAt, ipAddress, userAgent, IsCurrent: false);

    private static Result<IReadOnlyList<RefreshSessionSummaryResponse>> Loaded(
        params RefreshSessionSummaryResponse[] sessions) =>
        Result.Success<IReadOnlyList<RefreshSessionSummaryResponse>>(sessions);

    // The message is not a resource key, so the localizer passes it through and the rendered text can
    // be asserted exactly.
    private static Result<IReadOnlyList<RefreshSessionSummaryResponse>> LoadFailure() =>
        Result.Failure<IReadOnlyList<RefreshSessionSummaryResponse>>(
            Error.Validation("Auth.Sessions.LoadFailed", "Your devices could not be loaded."));

    private IRenderedComponent<Sessions> RenderSessions() =>
        RenderAs<Sessions>(TestPrincipal.AuthenticatedUser(), _ => { });

    /// <summary>MudBlazor renders the boolean <c>Disabled</c> parameter as a bare <c>disabled</c> attribute.</summary>
    private static bool IsDisabled(IElement element) => element.HasAttribute("disabled");

    // The revoke-all button's accessible name is its visible text (WCAG 2.5.3 label in name), so it is found by that text.
    private static IElement SignOutEverywhere(IRenderedComponent<Sessions> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Contains("Sign out everywhere", StringComparison.Ordinal));

    private static string InZone(DateTime utcInstant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcInstant, DateTimeKind.Utc), zone)
            .ToString("g", CultureInfo.CurrentCulture);

    /// <summary>Makes the browser report <paramref name="zoneId"/> as the viewer's time zone.</summary>
    private void ArrangeBrowserTimeZone(string? zoneId) =>
        JSInterop.SetupModule("./_content/MMCA.Common.UI/time-zone.js")
            .Setup<string?>("getTimeZone")
            .SetResult(zoneId);

    // ==================== Loaded state ====================
    [Fact]
    public void WhenSessionsLoad_RendersOneRowPerDevice()
    {
        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        cut.Markup.Should().Contain("Chrome on Windows");
        cut.Markup.Should().Contain("Firefox on macOS");
        cut.Markup.Should().Contain("203.0.113.7");
        cut.Markup.Should().Contain("198.51.100.4");
    }

    // The sessions endpoint reports UTC; the page shows each instant on the VIEWER's browser clock,
    // never in UTC and never in the server's own zone.
    [Fact]
    public void WhenSessionsLoad_RendersTheSignedInAndExpiryInstantsInTheViewersTimeZone()
    {
        ArrangeBrowserTimeZone("Asia/Tokyo");
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain(InZone(CreatedAt, tokyo)));
        cut.Markup.Should().Contain(InZone(ExpiresAt, tokyo));
    }

    [Fact]
    public void WhenTheBrowserReportsNoTimeZone_RendersTheInstantsInUtc()
    {
        ArrangeBrowserTimeZone(null);

        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        cut.Markup.Should().Contain(InZone(CreatedAt, TimeZoneInfo.Utc));
        cut.Markup.Should().Contain(InZone(ExpiresAt, TimeZoneInfo.Utc));
    }

    [Fact]
    public void WhenASessionHasNoRecordedIpAddress_RendersTheNotRecordedWording()
    {
        _auth.Setup(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Loaded(CurrentDevice(), OtherDevice(ipAddress: null)));

        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Not recorded"));
    }

    [Fact]
    public void WhenAUserAgentIsUnrecognizable_RendersTheUnknownDeviceWording()
    {
        _auth.Setup(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Loaded(CurrentDevice(), OtherDevice(userAgent: null)));

        var cut = RenderSessions();

        // The raw header is never shown: it is neither readable nor localizable.
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Unrecognized device"));
    }

    [Fact]
    public void TheCurrentDeviceRow_CarriesTheThisDeviceChipAndOffersNoRevokeButton()
    {
        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.FindAll(".mmca-current-device").Should().ContainSingle());
        cut.FindAll(CurrentDeviceButtonSelector).Should().BeEmpty();
        cut.Markup.Should().Contain("This device");
        cut.Markup.Should().Contain("In use now");
    }

    [Fact]
    public void EveryOtherRow_RendersAnEnabledRevokeButton()
    {
        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.FindAll(OtherDeviceButtonSelector).Should().ContainSingle());
        IsDisabled(cut.Find(OtherDeviceButtonSelector)).Should().BeFalse();
        IsDisabled(SignOutEverywhere(cut)).Should().BeFalse();
    }

    // ==================== Empty and failed states ====================
    [Fact]
    public void WhenNoSessionsComeBack_RendersTheEmptyStateInsteadOfATable()
    {
        _auth.Setup(a => a.GetSessionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Loaded());

        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No other devices are signed in."));
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void WhenTheLoadFails_RendersTheErrorSummaryAndARetryButton()
    {
        _auth.Setup(a => a.GetSessionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LoadFailure());

        var cut = RenderSessions();

        // Inline, not a snackbar: an empty table and a failed load look identical once a toast expires.
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Your devices could not be loaded."));
        cut.FindAll(".mud-alert").Should().ContainSingle();
        cut.Markup.Should().Contain("Try again");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void WhenTheLoadFails_ClickingRetryAsksTheServiceAgain()
    {
        _auth.SetupSequence(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(LoadFailure())
            .ReturnsAsync(Loaded(CurrentDevice(), OtherDevice()));

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Try again"));

        cut.ClickButtonByText("Try again");

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        _auth.Verify(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        cut.Markup.Should().NotContain("Your devices could not be loaded.");
    }

    [Fact]
    public void WhenAReloadFails_TheStaleDeviceListIsNotLeftOnScreen()
    {
        _auth.SetupSequence(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Loaded(CurrentDevice(), OtherDevice()))
            .ReturnsAsync(LoadFailure());

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        // A failed read must not leave rows a user could act on.
        cut.WaitForAssertion(() => cut.FindAll("table").Should().BeEmpty());
        cut.Markup.Should().Contain("Your devices could not be loaded.");
    }

    // ==================== Sign-in history (T13) ====================
    [Fact]
    public void WhenTheHistoryLoads_ItRendersBelowTheDeviceList()
    {
        _auth.Setup(a => a.GetSignInsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success<IReadOnlyList<SignInSummaryResponse>>(
            [
                new(CurrentSessionId, CreatedAt, CreatedAt.AddHours(2), "203.0.113.7", ChromeOnWindows, null, null, IsCurrent: true),
                new(OtherSessionId, CreatedAt.AddDays(-2), CreatedAt.AddDays(-1), null, FirefoxOnMac, CreatedAt.AddDays(-1), SignInEndReasons.SignedOut, IsCurrent: false),
            ]));

        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.FindAll(".mmca-sign-in-status").Should().HaveCount(2));
        cut.FindAll("h2").Should().Contain(h => h.TextContent.Contains("Sign-in history", StringComparison.Ordinal));
        cut.FindAll("table").Should().HaveCount(2, "the device list and the history are separate tables");
        cut.Markup.Should().Contain("Signed out");
    }

    [Fact]
    public void WhenTheHistoryFailsToLoad_TheDeviceListStillRenders()
    {
        _auth.Setup(a => a.GetSignInsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<IReadOnlyList<SignInSummaryResponse>>(
                Error.Validation("Auth.SignIns.LoadFailed", "Your sign-in history could not be loaded.")));

        var cut = RenderSessions();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Your sign-in history could not be loaded."));
        cut.FindAll("tbody tr").Should().HaveCount(2, "a failed history read never hides the live devices");
    }

    [Fact]
    public void AfterARowsRevoke_TheHistoryIsReadAgain()
    {
        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        cut.WaitForAssertion(() =>
            _auth.Verify(a => a.GetSignInsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2)));
    }

    // ==================== Per-device revoke ====================
    [Fact]
    public void ClickingARowsRevokeButton_RevokesThatSessionThenReloadsAndConfirms()
    {
        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        cut.WaitForAssertion(() =>
            _auth.Verify(a => a.RevokeSessionAsync(OtherSessionId, It.IsAny<CancellationToken>()), Times.Once()));
        _auth.Verify(a => a.RevokeSessionAsync(CurrentSessionId, It.IsAny<CancellationToken>()), Times.Never());
        // Reloaded from the server rather than dropping the row locally: the server is the authority.
        _auth.Verify(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        _toast.Verify(t => t.Success("That device has been signed out."), Times.Once());
    }

    [Fact]
    public void WhenARevokeReportsNotFound_SaysItWasAlreadySignedOutAndStillReloads()
    {
        _auth.Setup(a => a.RevokeSessionAsync(OtherSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.NotFoundError("Auth.Session.NotFound", "No such session.")));

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        // The user's intent is satisfied, so this is not an error to shout about.
        cut.WaitForAssertion(() =>
            _toast.Verify(t => t.Info("That device was already signed out."), Times.Once()));
        _auth.Verify(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        _toast.Verify(t => t.Show("That device was already signed out.", ToastSeverity.Error), Times.Never());
    }

    [Fact]
    public void WhenARevokeFailsForAnyOtherReason_ShowsTheErrorAndDoesNotReload()
    {
        _auth.Setup(a => a.RevokeSessionAsync(OtherSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("Auth.Session.RevokeFailed", "That device could not be signed out.")));

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        cut.WaitForAssertion(() =>
            _toast.Verify(t => t.Show("That device could not be signed out.", ToastSeverity.Error), Times.Once()));
        _auth.Verify(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()), Times.Once());
        _toast.Verify(t => t.Success("That device has been signed out."), Times.Never());
    }

    [Fact]
    public void WhileARevokeIsInFlight_EveryButtonIsDisabled()
    {
        var pending = new TaskCompletionSource<Result>();
        _auth.Setup(a => a.RevokeSessionAsync(OtherSessionId, It.IsAny<CancellationToken>()))
            .Returns(pending.Task);

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        cut.WaitForAssertion(() =>
            IsDisabled(cut.Find(OtherDeviceButtonSelector)).Should().BeTrue());
        IsDisabled(SignOutEverywhere(cut)).Should().BeTrue();

        pending.SetResult(Result.Success());

        cut.WaitForAssertion(() =>
            IsDisabled(cut.Find(OtherDeviceButtonSelector)).Should().BeFalse());
    }

    [Fact]
    public void ClickingARowsRevokeButton_AsksForConfirmationNamingTheDevice()
    {
        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        cut.WaitForAssertion(() => _dialogs.Verify(
            d => d.ConfirmAsync(
                "Sign out this device?",
                "Firefox on macOS will be signed out and will have to sign in again.",
                "Sign out",
                "Cancel",
                true),
            Times.Once()));
    }

    [Fact]
    public void WhenARowsRevokeIsCancelled_NothingIsRevoked()
    {
        _dialogs.Setup(d => d.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(false);

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();

        cut.WaitForAssertion(() => _dialogs.Verify(
            d => d.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Once()));
        _auth.Verify(a => a.RevokeSessionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
        _auth.Verify(a => a.GetSessionsAsync(It.IsAny<CancellationToken>()), Times.Once());
        IsDisabled(cut.Find(OtherDeviceButtonSelector)).Should().BeFalse();
    }

    // ==================== Account-wide sign-out ====================
    [Fact]
    public void ClickingSignOutEverywhere_AsksForConfirmationFirst()
    {
        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        SignOutEverywhere(cut).Click();

        cut.WaitForAssertion(() => _dialogs.Verify(
            d => d.ConfirmAsync(
                "Sign out everywhere?",
                "Every device will be signed out, including this one, and you will have to sign in again.",
                "Sign out everywhere",
                "Cancel",
                true),
            Times.Once()));
    }

    [Fact]
    public void WhenSignOutEverywhereIsCancelled_NothingIsRevokedAndThePageStays()
    {
        _dialogs.Setup(d => d.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(false);
        var navigation = Services.GetRequiredService<NavigationManager>();

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        var uriBefore = navigation.Uri;

        SignOutEverywhere(cut).Click();

        cut.WaitForAssertion(() => _dialogs.Verify(
            d => d.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Once()));
        _auth.Verify(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>()), Times.Never());
        navigation.Uri.Should().Be(uriBefore);
    }

    [Fact]
    public void ClickingSignOutEverywhere_SignsOutThroughTheAuthServiceAndReturnsToLogin()
    {
        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        SignOutEverywhere(cut).Click();

        // One call does both halves: the account-wide server revoke AND (on success) the local
        // sign-out. M131: the reporting RevokeAllSessionsAsync, not the best-effort LogoutAsync.
        cut.WaitForAssertion(() => _auth.Verify(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>()), Times.Once()));
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/login");
    }

    [Fact]
    public void ClickingSignOutEverywhere_DoesNotCallThePerDeviceRevoke()
    {
        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        SignOutEverywhere(cut).Click();

        cut.WaitForAssertion(() => _auth.Verify(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>()), Times.Once()));
        _auth.Verify(a => a.RevokeSessionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public void WhenSignOutEverywhereFails_ShowsTheErrorAndStaysOnThePage()
    {
        // M131: the button promises every device is signed out, so a refused revoke must be said,
        // not papered over by the best-effort logout.
        _auth.Setup(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("Auth.Sessions.RevokeAllFailed", "Your other devices could not be signed out.")));
        var navigation = Services.GetRequiredService<NavigationManager>();

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        var uriBefore = navigation.Uri;

        SignOutEverywhere(cut).Click();

        cut.WaitForAssertion(() =>
            _toast.Verify(t => t.Show("Your other devices could not be signed out.", ToastSeverity.Error), Times.Once()));
        navigation.Uri.Should().Be(uriBefore);
        _auth.Verify(a => a.LogoutAsync(), Times.Never());
    }

    [Fact]
    public async Task SignOutEverywhere_EndsInOneForcedNavigationToLogin_NotTheRedirectsReturnUrl()
    {
        // The page is [Authorize]: the revoke's local sign-out re-rendered it into RedirectToLogin,
        // whose own navigation to /login?returnUrl=%2Fprofile%2Fsessions went first.
        var navigation = Services.GetRequiredService<BunitNavigationManager>();
        navigation.NavigateTo("/profile/sessions");
        var cut = RenderSessions();
        var page = ProtectedPageStandIn.Render(this, navigation, () => SetUser(Anonymous));
        _auth.Setup(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            await page.SignOutInFlightAsync();
            return Result.Success();
        });
        await cut.WaitForAssertionAsync(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        var click = SignOutEverywhere(cut).ClickAsync(new MouseEventArgs());

        var navigations = await page.CompleteSignOutAsync("/login");
        await click;
        navigations.Should().ContainSingle("RedirectToLogin stands down while the sign-out owns the navigation");
        navigations[0].Uri.Should().Be("/login");
        navigations[0].Options.ForceLoad.Should().BeTrue("a sign-out discards the session's in-memory state");
    }

    [Fact]
    public async Task WhenSignOutEverywhereFails_ReleasesTheNavigationClaim_AndNavigatesNowhere()
    {
        _auth.Setup(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("Auth.Sessions.RevokeAllFailed", "Your other devices could not be signed out.")));
        var navigation = Services.GetRequiredService<BunitNavigationManager>();
        navigation.NavigateTo("/profile/sessions");
        var cut = RenderSessions();
        await cut.WaitForAssertionAsync(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        var navigationsBefore = navigation.History.Count;

        await SignOutEverywhere(cut).ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() =>
            _toast.Verify(t => t.Show("Your other devices could not be signed out.", ToastSeverity.Error), Times.Once()));
        navigation.History.Should().HaveCount(navigationsBefore, "a refused revoke keeps the session, so nothing navigates");
        Services.GetRequiredService<SignOutNavigator>().IsSigningOut.Should().BeFalse(
            "the session stayed, so a later sign-in redirect must not stand down");
    }

    // ==================== Busy state behind a real (asynchronous) confirm dialog ====================
    // A-35 (local test run 7): a real confirm dialog completes asynchronously, so the click handler has
    // already yielded (and Blazor has already rendered once) by the time the user answers. The busy
    // flag is set only after that await and nothing re-renders before the long revoke call, so the
    // button showed no busy state for the whole revoke. The constructor's synchronous ConfirmAsync
    // double hides this, so these tests answer the dialog through a pending task instead.
    private static readonly TimeSpan BusyRenderTimeout = TimeSpan.FromSeconds(2);

    private TaskCompletionSource<bool> ArrangePendingConfirm()
    {
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogs.Setup(d => d.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns(confirm.Task);
        return confirm;
    }

    private static bool IsAriaBusy(IElement element) =>
        string.Equals(element.GetAttribute("aria-busy"), "true", StringComparison.Ordinal);

    [Fact]
    public void SignOutEverywhere_AfterAnAsynchronousConfirm_RendersTheBusyStateBeforeTheRevokeCompletes()
    {
        var confirm = ArrangePendingConfirm();
        var revoke = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Setup(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>())).Returns(revoke.Task);

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        SignOutEverywhere(cut).Click();
        confirm.SetResult(true);

        // The revoke is now in flight (and stays there until the test completes it).
        cut.WaitForAssertion(() => _auth.Verify(a => a.RevokeAllSessionsAsync(It.IsAny<CancellationToken>()), Times.Once()));

        cut.WaitForAssertion(
            () =>
            {
                var button = SignOutEverywhere(cut);
                IsAriaBusy(button).Should().BeTrue(
                    "A-35: the sign-out-everywhere button must render its busy state (aria-busy) while the revoke is in flight");
                IsDisabled(button).Should().BeTrue(
                    "A-35: the sign-out-everywhere button must render disabled while the revoke is in flight");
                button.QuerySelector(".mud-progress-circular").Should().NotBeNull(
                    "A-35: the sign-out-everywhere button must show its progress indicator while the revoke is in flight");
            },
            BusyRenderTimeout);
        IsDisabled(cut.Find(OtherDeviceButtonSelector)).Should().BeTrue(
            "A-35: every revoke button must be locked while the account-wide revoke is in flight");

        // A refused revoke keeps the user on the page, so the busy state must visibly clear.
        revoke.SetResult(Result.Failure(Error.Validation("Auth.Sessions.RevokeAllFailed", "Your other devices could not be signed out.")));

        cut.WaitForAssertion(() =>
        {
            var button = SignOutEverywhere(cut);
            IsAriaBusy(button).Should().BeFalse();
            IsDisabled(button).Should().BeFalse();
        });
    }

    [Fact]
    public void ARowsRevoke_AfterAnAsynchronousConfirm_RendersTheBusyStateBeforeTheRevokeCompletes()
    {
        var confirm = ArrangePendingConfirm();
        var revoke = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Setup(a => a.RevokeSessionAsync(OtherSessionId, It.IsAny<CancellationToken>())).Returns(revoke.Task);

        var cut = RenderSessions();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));

        cut.Find(OtherDeviceButtonSelector).Click();
        confirm.SetResult(true);

        cut.WaitForAssertion(() =>
            _auth.Verify(a => a.RevokeSessionAsync(OtherSessionId, It.IsAny<CancellationToken>()), Times.Once()));

        cut.WaitForAssertion(
            () =>
            {
                var button = cut.Find(OtherDeviceButtonSelector);
                IsAriaBusy(button).Should().BeTrue(
                    "A-35: the row's sign-out button must render its busy state (aria-busy) while its revoke is in flight");
                IsDisabled(button).Should().BeTrue(
                    "A-35: the row's sign-out button must render disabled while its revoke is in flight");
                button.QuerySelector(".mud-progress-circular").Should().NotBeNull(
                    "A-35: the row's sign-out button must show its progress indicator while its revoke is in flight");
            },
            BusyRenderTimeout);
        IsDisabled(SignOutEverywhere(cut)).Should().BeTrue(
            "A-35: the account-wide button must be locked while a row's revoke is in flight");

        revoke.SetResult(Result.Success());

        cut.WaitForAssertion(() =>
        {
            var button = cut.Find(OtherDeviceButtonSelector);
            IsAriaBusy(button).Should().BeFalse();
            IsDisabled(button).Should().BeFalse();
        });
    }
}
