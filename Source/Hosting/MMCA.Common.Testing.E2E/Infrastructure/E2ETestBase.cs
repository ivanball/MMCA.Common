using System.Globalization;
using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.MailDev;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.Testing.E2E.Infrastructure;

[Collection(E2ETestCollection.Name)]
public abstract class E2ETestBase : IAsyncLifetime
{
    // AcceptTermsIfPromptedAsync: how long to wait for the gate when its read says it will open,
    // and when that read could not answer.
    private const float TermsPromptExpectedTimeoutMs = 15_000;
    private const float TermsPromptFallbackTimeoutMs = 10_000;

    // RegisterNewUserAsync behind the email gate: the English subject of the framework's confirmation
    // mail (UserEmailResources); the E2E tier runs in the default English culture.
    private const string ConfirmationMailSubject = "Confirm your email address";

    private readonly PlaywrightFixture _fixture;
    private IBrowserContext _context = null!;

    protected IPage Page { get; private set; } = null!;
    protected static string BaseUrl => E2ETestConfiguration.BaseUrl;

    protected E2ETestBase(PlaywrightFixture fixture) =>
        _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _context = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = true,
            BaseURL = BaseUrl,
        }).ConfigureAwait(false);

        _context.SetDefaultTimeout(E2ETestConfiguration.DefaultTimeout);

        // Optional full-speed trace capture (E2E_TRACE=<path>) — records network/DOM/console for offline
        // inspection of timing-sensitive failures that DevTools/slow-mo would mask.
        if (E2ETestConfiguration.TracePath is not null)
        {
            await _context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = true }).ConfigureAwait(false);
        }

        Page = await _context.NewPageAsync().ConfigureAwait(false);

        // Optional route log (E2E_ROUTE_LOG_DIR=<dir>, ADR-147): which pages and API paths this test
        // reached, for the test-gap report. Off unless set; the recorder flushes when the page closes.
        E2ERouteRecorder.AttachIfEnabled(BaseUrl, Page, _context);
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        // A failed InitializeAsync (context or page creation threw) leaves these null despite the
        // null! declarations, and a NullReferenceException from disposal would replace the real
        // setup error in the run output. StopTracingAsync dereferences the context, so it is guarded
        // by the same check.
        if (E2ETestConfiguration.TracePath is not null && _context is not null)
        {
            await StopTracingAsync(E2ETestConfiguration.TracePath).ConfigureAwait(false);
        }

        if (Page is { } page)
        {
            await page.CloseAsync().ConfigureAwait(false);
        }

        if (_context is not null)
        {
            await _context.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Stops the Playwright trace. When E2E_TRACE names a DIRECTORY (per-test mode), a trace is written
    // named by the current test, but ONLY when that test failed: a full-suite run then yields just the
    // failing traces, each under its own name (no overwriting), which is what makes a scale-only failure
    // inspectable. A plain file path keeps the original single-file behavior (one test at a time).
    private async Task StopTracingAsync(string tracePath)
    {
        var isDirectory = Directory.Exists(tracePath)
            || tracePath.AsSpan().EndsWith('/')
            || tracePath.AsSpan().EndsWith('\\');
        if (!isDirectory)
        {
            await _context.Tracing.StopAsync(new() { Path = tracePath }).ConfigureAwait(false);
            return;
        }

        if (TestContext.Current.TestState?.Result == TestResult.Failed)
        {
            Directory.CreateDirectory(tracePath);
            var raw = TestContext.Current.Test?.TestDisplayName ?? "unknown";
            var safe = string.Concat(raw.Split(Path.GetInvalidFileNameChars()));
            await _context.Tracing.StopAsync(new() { Path = Path.Combine(tracePath, safe + ".zip") }).ConfigureAwait(false);
        }
        else
        {
            await _context.Tracing.StopAsync().ConfigureAwait(false);
        }
    }

    protected Task LoginAsAdminAsync() =>
        LoginAsync(E2ETestConfiguration.AdminCredentials.Email, E2ETestConfiguration.AdminCredentials.Password);

    protected Task LoginAsUserAsync() =>
        LoginAsync(E2ETestConfiguration.UserCredentials.Email, E2ETestConfiguration.UserCredentials.Password);

    protected async Task LoginAsync(string email, string password)
    {
        // If already authenticated, clear the existing session so the login page renders without a
        // pre-existing logout button that would cause the post-login wait to return before the new
        // credentials take effect. Cover BOTH token stores: localStorage (WASM/MAUI hosts) AND the
        // HttpOnly session cookie (the Blazor Server host is cookie-only, so a localStorage clear alone
        // is a no-op and the prior session would persist — leaving the next login authenticated as the
        // WRONG user). The DELETE hits the same /auth/session-cookie endpoint the app's logout uses.
        try
        {
            var logoutVisible = Page.GetByRole(AriaRole.Button, new() { Name = "Logout" });
            if (await logoutVisible.IsVisibleAsync().ConfigureAwait(false))
            {
                await Page.EvaluateAsync(
                    "async () => { localStorage.removeItem('auth_access_token'); localStorage.removeItem('auth_refresh_token');" +
                    " try { await fetch('/auth/session-cookie', { method: 'DELETE', credentials: 'same-origin' }); } catch (e) { } }").ConfigureAwait(false);
            }
        }
        catch (PlaywrightException)
        {
            // A caller-initiated navigation (e.g. a logout forceLoad still in flight) can destroy the
            // execution context mid-evaluate. That navigation is itself clearing the session, and the
            // GotoAndWaitForBlazorAsync below re-lands on a fresh /login deterministically, so the
            // cleanup's goal is met either way — don't fail the test over the race.
        }

        await Page.GotoAndWaitForBlazorAsync("/login").ConfigureAwait(false);

        // MudBlazor renders proper <label> elements — GetByLabel works.
        // Use FillFieldAsync to guard against Blazor re-hydration clearing values.
        await FillFieldAsync(Page.GetByLabel("Email"), email).ConfigureAwait(false);
        await FillFieldAsync(Page.GetByLabel("Password"), password).ConfigureAwait(false);

        // MudBlazor applies text-transform: uppercase — visible text is "SIGN IN"
        await Page.GetByRole(AriaRole.Button, new() { Name = "Sign in to your account" }).ClickAsync().ConfigureAwait(false);

        // On success, the Login page calls NavigateTo("/", forceLoad: true) — a full page reload away
        // from /login. On failure it stays at /login and shows an error alert.
        await WaitForAuthResultAsync("/login", "Login").ConfigureAwait(false);

        // The verdict above can come from the logout button while the URL still shows /login: the
        // auth state flips (and the button renders on the login page itself) before the Login page
        // starts its forceLoad NavigateTo("/"), and when another account was already signed in that
        // happens at once. Without this wait the interactivity check below is satisfied by the OLD
        // /login page, LoginAsync returns, and the pending reload of "/" then lands on top of the
        // caller's next navigation.
        await WaitForPendingNavigationAwayFromAsync("/login").ConfigureAwait(false);

        // Wait for the post-login "/" page to become interactive before returning (symmetric with
        // RegisterNewUserAsync). The forceLoad reload re-boots the runtime, and under WebAssembly the
        // client auth state (role claims parsed from the stored token) only populates once that boot
        // finishes; a caller that immediately client-side-navigates to an [Authorize] page (the
        // LoginAsAdmin -> protected create/list flows) would otherwise race a not-yet-authorized,
        // not-yet-rendered page.
        await WaitForInteractiveOrReloadAsync().ConfigureAwait(false);

        if (AcceptsTermsAfterSignIn)
        {
            await AcceptTermsIfPromptedAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gets a value indicating whether the app under test renders the terms acceptance gate
    /// (<c>TermsAcceptanceGate</c> from MMCA.Common.UI, shown to a signed-in user who has not accepted
    /// the configured <c>Legal:CurrentTermsVersion</c>). Defaults to <see langword="false"/>, which adds
    /// no step and no time to any sign-in.
    /// </summary>
    /// <remarks>
    /// A consumer whose app enables the gate overrides this to return <see langword="true"/> in its own
    /// shared test base. <see cref="LoginAsync"/> (so also <see cref="LoginAsAdminAsync"/> and
    /// <see cref="LoginAsUserAsync"/>) and <see cref="RegisterNewUserAsync"/> then finish with
    /// <see cref="AcceptTermsIfPromptedAsync()"/>, so a seeded account that has not accepted the current
    /// version does not leave every signed-in flow under the blocking dialog. A test that signs in some
    /// other way calls <see cref="AcceptTermsIfPromptedAsync()"/> itself.
    /// </remarks>
    protected virtual bool AcceptsTermsAfterSignIn => false;

    /// <summary>
    /// Gets the same-origin path <see cref="AcceptTermsIfPromptedAsync()"/> reads the signed-in user's
    /// terms standing from. Defaults to <c>/api/Users/me/legal-acceptance</c>: the same-origin API
    /// proxy's default prefix (<c>SameOriginApiProxy:PathPrefix</c>) plus the route the gate itself
    /// reads. Override it when the app mounts the proxy elsewhere, or return <see langword="null"/>
    /// when the app maps no same-origin proxy (the method then falls back to a bounded wait for the
    /// dialog).
    /// </summary>
    protected virtual string? TermsAcceptanceProbePath => "/api/Users/me/legal-acceptance";

    /// <summary>
    /// Accepts the terms acceptance gate when it is shown (or about to be shown) for the signed-in user:
    /// ticks the agree box, clicks Accept, and waits for the dialog to close. Returns at once when the
    /// user's acceptance is already current or the app configures no terms version.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The gate reads the standing from the Blazor renderer once the page is interactive. Under
    /// InteractiveServer that read is a server-side call the browser never sees, so waiting for its
    /// response cannot tell "no dialog" from "dialog not yet rendered". Instead this reads the same
    /// standing itself through the page's request context (which shares the browser context's cookies,
    /// so the same session, in every render mode): when the user is current it returns with no wait;
    /// when not, the gate is going to open the dialog, and this waits for it (up to 15 seconds after
    /// interactivity) and accepts it.
    /// </para>
    /// <para>
    /// When the read cannot answer (<see cref="TermsAcceptanceProbePath"/> is null, an error status, an
    /// unexpected body) it falls back to waiting at most 10 seconds for the dialog, accepting it if it
    /// appears. In both waits a dialog that never appears is not a failure: the gate renders nothing
    /// when its own read fails, by design, so the user is not blocked.
    /// </para>
    /// </remarks>
    protected Task AcceptTermsIfPromptedAsync() => AcceptTermsIfPromptedAsync(Page);

    /// <summary>
    /// Accepts the terms acceptance gate on <paramref name="page"/>, exactly as the parameterless overload
    /// does for <see cref="Page"/>: for a page of a second browser context (a second user, or the same
    /// user on another device) that a test signed in by hand. The standing is read through that page's
    /// own request context, so its own cookies and its own session.
    /// </summary>
    /// <param name="page">The signed-in page, already interactive.</param>
    /// <returns>A task that completes once the gate is accepted, or at once when it will not open.</returns>
    protected async Task AcceptTermsIfPromptedAsync(IPage page)
    {
        ArgumentNullException.ThrowIfNull(page);

        var agree = page.Locator("input[data-testid='terms-acceptance-gate-agree']");

        var expected = await ProbeTermsPromptAsync(page).ConfigureAwait(false);
        if (expected == false)
        {
            return;
        }

        try
        {
            await agree.WaitForAsync(new()
            {
                State = WaitForSelectorState.Visible,
                Timeout = expected == true ? TermsPromptExpectedTimeoutMs : TermsPromptFallbackTimeoutMs,
            }).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return;
        }

        // Force, as with RoleAdminPage.PermissionCheckbox: MudBlazor overlays its own icon on the
        // native input. SetChecked still verifies the box ended up checked. Accept stays disabled
        // until it is, and the click auto-waits for it to enable.
        await agree.SetCheckedAsync(true, new() { Force = true }).ConfigureAwait(false);
        await page.GetByTestId("terms-acceptance-gate-accept").ClickAsync().ConfigureAwait(false);
        await Expect(agree).ToBeHiddenAsync(new() { Timeout = TermsPromptExpectedTimeoutMs }).ConfigureAwait(false);
    }

    // Reads the signed-in user's standing through the page's request context (the browser context's
    // cookies, so the same session). True: the gate will open its dialog. False: it will not (current,
    // or no version configured). Null: the read could not answer, so the caller falls back to a
    // bounded wait.
    private async Task<bool?> ProbeTermsPromptAsync(IPage page)
    {
        if (TermsAcceptanceProbePath is not { } path)
        {
            return null;
        }

        try
        {
            var url = new Uri(new Uri(BaseUrl), path).ToString();
            var response = await page.APIRequest.GetAsync(url, new() { Timeout = 10_000, FailOnStatusCode = false })
                .ConfigureAwait(false);
            await using (response.ConfigureAwait(false))
            {
                if (!response.Ok)
                {
                    return null;
                }

                var body = await response.JsonAsync().ConfigureAwait(false);
                return body is { } standing ? IsTermsPromptExpected(standing) : null;
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // Mirrors the gate's own rule (TermsAcceptanceGate.EvaluateAsync): the dialog opens only when a
    // current version is configured AND the user's acceptance is not current. Null when the body is
    // not a LegalAcceptanceDTO.
    internal static bool? IsTermsPromptExpected(System.Text.Json.JsonElement standing)
    {
        if (standing.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        bool? isCurrent = null;
        var hasCurrentVersion = false;
        foreach (var property in standing.EnumerateObject())
        {
            if (string.Equals(property.Name, "isCurrent", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            {
                isCurrent = property.Value.GetBoolean();
            }
            else if (string.Equals(property.Name, "currentVersion", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                hasCurrentVersion = !string.IsNullOrWhiteSpace(property.Value.GetString());
            }
        }

        return isCurrent is { } current ? hasCurrentVersion && !current : null;
    }

    /// <summary>
    /// Clicks "Logout" and waits until the browser has actually landed on
    /// <c>/login</c>, so a <see cref="LoginAsync"/> that follows does not race the in-flight logout
    /// navigation.
    /// </summary>
    /// <remarks>
    /// Waiting for the URL rather than <c>LoadState.Load</c> matters because the CURRENT document's
    /// load event fired long ago, so a load-state wait returns immediately and the next goto dies
    /// with "execution context was destroyed" / "interrupted by another navigation" (v1.103.1 and
    /// v1.104.2 fixes). Firefox adds one more wrinkle: the logout forceLoad is superseded mid-flight
    /// by the app's own redirect onto <c>/login</c>, and Firefox surfaces the abandoned first request
    /// to the URL waiter as <c>NS_BINDING_ABORTED</c> instead of following the survivor (ADC dispatch
    /// run 33941831649: 3/3 tries, chromium and webkit never raise it). WebKit raises the same
    /// supersession as "Navigation canceled by policy check" since sign-out runs through the
    /// same-origin API proxy (1.218.0; Store dispatch run 36937239189: 3/3 tries, chromium and
    /// firefox green). Chromium raises it as "net::ERR_ABORTED; maybe frame was detached?" when a
    /// password change has just revoked the session, so the app's own redirect onto <c>/login</c>
    /// overtakes the sign-out (Store deploy run 37047884190: 3/3 tries on
    /// <c>ChangePassword_WithValidCurrentPassword_ShouldSucceed</c>). The destination is unchanged,
    /// so the wait is simply repeated once for the navigation that won; a sign-out that never
    /// reaches <c>/login</c> still fails on the second wait.
    /// </remarks>
    protected async Task SignOutAsync()
    {
        await Page.GetByRole(AriaRole.Button, new() { Name = "Logout" }).ClickAsync().ConfigureAwait(false);
        try
        {
            await Page.WaitForURLAsync(LoginUrlPattern, new() { Timeout = 15_000 }).ConfigureAwait(false);
        }
        catch (PlaywrightException ex) when (IsSupersededNavigation(ex))
        {
            await Page.WaitForURLAsync(LoginUrlPattern, new() { Timeout = 15_000 }).ConfigureAwait(false);
        }
    }

    private static bool IsSupersededNavigation(PlaywrightException ex) =>
        ex.Message.Contains("NS_BINDING_ABORTED", StringComparison.Ordinal)
        || ex.Message.Contains("Navigation canceled by policy check", StringComparison.Ordinal)
        || ex.Message.Contains("net::ERR_ABORTED", StringComparison.Ordinal);

    private static readonly System.Text.RegularExpressions.Regex LoginUrlPattern =
        new("/login", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Registers a new account through the Register page and returns it signed in, on an interactive
    /// page, with its credentials.
    /// </summary>
    /// <remarks>
    /// When the host opens a session at registration the page reloads onto the signed-in landing. When
    /// the host requires a confirmed address the page shows its confirmation-pending state instead; the
    /// helper then reads the confirmation mail from MailDev (<see cref="MailDevInbox"/>), opens
    /// its link in the browser (the <c>/confirm-email</c> page redeems it), and signs in through
    /// <see cref="LoginAsync"/>. A pending registration with no reachable mail catcher fails, naming
    /// the address it tried.
    /// </remarks>
    /// <param name="firstName">The first name, or a generated one.</param>
    /// <param name="lastName">The last name, or a generated one.</param>
    /// <returns>The new account's email and password.</returns>
    protected async Task<(string Email, string Password)> RegisterNewUserAsync(
        string? firstName = null,
        string? lastName = null)
    {
        var uniqueId = Guid.NewGuid().ToString("N")[..8];
        var email = $"e2e-{uniqueId}@test.com";
        const string password = "TestPass123!";
        firstName ??= $"E2E{uniqueId[..4]}";
        lastName ??= $"User{uniqueId[4..]}";

        await Page.GotoAndWaitForBlazorAsync("/register").ConfigureAwait(false);

        await FillFieldAsync(Page.GetByLabel("First Name"), firstName).ConfigureAwait(false);
        await FillFieldAsync(Page.GetByLabel("Last Name"), lastName).ConfigureAwait(false);
        await FillFieldAsync(Page.GetByLabel("Email"), email).ConfigureAwait(false);
        await FillFieldAsync(Page.GetByLabel("Password", new() { Exact = true }), password).ConfigureAwait(false);
        await FillFieldAsync(Page.GetByLabel("Confirm Password"), password).ConfigureAwait(false);

        // A host with a Terms URL keeps "Create Account" disabled until the required box is
        // ticked; on a host without one this is a single DOM count and nothing else.
        await new PageObjects.RegisterPage(Page).AcceptTermsIfShownAsync().ConfigureAwait(false);

        await Page.GetByRole(AriaRole.Button, new() { Name = "Create Account" }).ClickAsync().ConfigureAwait(false);

        // Registration does NavigateTo("/", forceLoad: true) on success: a full page reload away from
        // /register. On failure it stays on /register and shows an error alert. Do NOT call
        // WaitForBlazorAsync before the result settles: the forceLoad navigation destroys the JS context.
        // Behind the email gate it stays on /register and shows the confirmation-pending state instead
        // of signing the user in; the helper then confirms through the mail catcher and signs in.
        if (await WaitForRegistrationResultAsync().ConfigureAwait(false))
        {
            await ConfirmThroughMailCatcherAndSignInAsync(email, password).ConfigureAwait(false);
        }

        // The forceLoad reload lands on a freshly served "/" whose interactive runtime is still starting
        // (under WebAssembly that is a full CLR boot, slower than a Server circuit). Wait for interactivity
        // HERE so every caller gets an interactive page back, instead of each test having to remember it
        // (the post-register sign-out click / protected-page open would otherwise hit a non-interactive
        // DOM).
        await WaitForInteractiveOrReloadAsync().ConfigureAwait(false);

        // Registering through the form records the acceptance, so the gate normally stays closed here;
        // the call keeps the helper correct for an app that does not stamp it at registration.
        if (AcceptsTermsAfterSignIn)
        {
            await AcceptTermsIfPromptedAsync().ConfigureAwait(false);
        }

        return (email, password);
    }

    // Registration settles one of two ways: the shared auth wait reports a signed-in result (or throws
    // on a failure), or the Register page shows its confirmation-pending card. Returns true only for
    // the pending card. The auth wait keeps its own three signals and is not changed by this race; when
    // the pending card wins, the auth wait is left to finish on its own and its outcome is observed, not
    // awaited.
    private async Task<bool> WaitForRegistrationResultAsync()
    {
        var pendingVisible = Page.GetByTestId("register-pending").WaitForAsync(
            new() { State = WaitForSelectorState.Visible, Timeout = E2ETestConfiguration.AuthTimeout });
        var authResult = WaitForAuthResultAsync("/register", "Registration");

        var first = await Task.WhenAny(pendingVisible, authResult).ConfigureAwait(false);
        if (first == pendingVisible && pendingVisible.IsCompletedSuccessfully)
        {
            Observe(authResult);
            return true;
        }

        Observe(pendingVisible);
        await authResult.ConfigureAwait(false);
        return false;
    }

    // The pending registration's second half, done the way the account's owner would: read the
    // confirmation mail, open its link in this browser (the /confirm-email page redeems the address and
    // token it carries in the fragment on its first interactive render), then sign in. The inbox polls
    // on its own schedule and the page waits are Playwright's, so nothing here sleeps.
    private async Task ConfirmThroughMailCatcherAndSignInAsync(string email, string password)
    {
        if (await MailDevInbox.UnreachableReasonAsync(Page.APIRequest).ConfigureAwait(false) is { } unreachable)
        {
            throw new InvalidOperationException(
                $"Registration of {email} is waiting for email confirmation, but no mail catcher answers at "
                + $"{MailDevInbox.BaseUrl} ({unreachable}). Run the suite against a stack with MailDev "
                + $"(set {MailDevInbox.BaseUrlVariable} when it is not at the default address), or "
                + "without the confirmed-email requirement.");
        }

        var message = await MailDevInbox.WaitForMessageAsync(Page.APIRequest, email, ConfirmationMailSubject)
            .ConfigureAwait(false);
        var link = MailDevInbox.LinkContaining(message, "/confirm-email");

        await Page.GotoAsync(link.ToString()).ConfigureAwait(false);

        var success = Page.GetByTestId("confirm-email-success");
        var error = Page.GetByTestId("confirm-email-error");
        await success.Or(error).First.WaitForAsync(new() { State = WaitForSelectorState.Visible }).ConfigureAwait(false);
        if (!await success.IsVisibleAsync().ConfigureAwait(false))
        {
            var errorText = await error.TextContentAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Confirming {email} through its emailed link failed: {errorText}");
        }

        await LoginAsync(email, password).ConfigureAwait(false);
    }

    // Waits for the post-auth page to become interactive; if the wait fails, RELOADS once and waits
    // again rather than re-waiting on the same stuck page. Two failure modes feed this (both
    // trace-proven on the shared 2-core CI runner, ADC run 28589825631, 2026-07-02):
    // (1) a context-destroyed PlaywrightException from the in-flight forceLoad reload (the original
    //     guarded race), and (2) a TimeoutException when the freshly loaded page never initializes its
    //     runtime under contention (InteractiveAuto's second visit boots the downloaded WASM bundle,
    //     which can exceed the wait on a saturated host). Both are caught because Playwright's
    //     TimeoutException derives from System.TimeoutException, not PlaywrightException; and the
    //     retry reloads because re-waiting without reloading just watches the same stalled boot. A reload issues a fresh request whose
    //     framework assets are now HTTP-cached, giving the retry a genuinely new attempt.
    private async Task WaitForInteractiveOrReloadAsync()
    {
        try
        {
            await Page.WaitForBlazorAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            await Page.ReloadAsync(new() { WaitUntil = WaitUntilState.Load }).ConfigureAwait(false);
            await Page.WaitForBlazorAsync().ConfigureAwait(false);
        }
    }

    // Waits for the post-submit auth result, racing THREE signals so success detection does NOT depend
    // on the interactive "Logout" button having hydrated — which under Blazor Server-mode prerender on
    // a contended CI runner can lag well behind the successful forceLoad (the TD-06/07 register/login
    // contention failure mode). The forceLoad URL change away from the auth page (<paramref
    // name="authPagePath"/>, e.g. "/login" or "/register") is the interactivity-INDEPENDENT success
    // signal; only an error alert that is still showing ON the auth page after the grace window is a
    // real failure. Strictly safer than waiting on the logout button alone: it declares failure in a
    // subset of the prior conditions, so it cannot turn a passing flow into a failing one.
    private async Task WaitForAuthResultAsync(string authPagePath, string operation)
    {
        var logoutButton = Page.GetByRole(AriaRole.Button, new() { Name = "Logout" });
        var errorAlert = Page.Locator(".mud-alert-text-error");

        var leftAuthPage = Page.WaitForURLAsync(
            url => !url.Contains(authPagePath, StringComparison.OrdinalIgnoreCase),
            new() { Timeout = E2ETestConfiguration.AuthTimeout });

        var logoutVisible = logoutButton.WaitForAsync(
            new() { State = WaitForSelectorState.Visible, Timeout = E2ETestConfiguration.AuthTimeout });
        var errorVisible = errorAlert.WaitForAsync(
            new() { State = WaitForSelectorState.Visible, Timeout = E2ETestConfiguration.AuthTimeout });

        await Task.WhenAny(leftAuthPage, logoutVisible, errorVisible).ConfigureAwait(false);

        // The losers time out and fault; nothing awaits them, so observe their exceptions here rather
        // than letting them surface as unobserved-task failures in an unrelated test.
        Observe(leftAuthPage);
        Observe(logoutVisible);
        Observe(errorVisible);

        var outcome = AuthOutcomeRules.Classify(
            navigatedAway: !Page.Url.Contains(authPagePath, StringComparison.OrdinalIgnoreCase),
            errorAlertVisible: await errorAlert.IsVisibleAsync().ConfigureAwait(false),
            logoutVisible: await logoutButton.IsVisibleAsync().ConfigureAwait(false));

        if (outcome == AuthOutcome.Succeeded)
        {
            return;
        }

        // Both remaining outcomes get the grace window once: a slow Server-mode success can flash an
        // error alert on its way out, and can also still be finishing when all three waits time out.
        if (await AuthSucceededWithinGraceAsync(authPagePath, logoutButton).ConfigureAwait(false))
        {
            return;
        }

        if (outcome == AuthOutcome.ErrorShown)
        {
            var errorText = await errorAlert.TextContentAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"{operation} failed: {errorText}");
        }

        // Silent: all three waits timed out and the grace window added nothing. The auth page is
        // still showing with nothing rendered to say why, so the submit was never accepted. Returning
        // here would let a broken login report success (the caller's interactivity wait is
        // already satisfied by the still-rendered auth page), so fail with the diagnostics instead.
        var budget = (E2ETestConfiguration.AuthTimeout + E2ETestConfiguration.AuthGraceTimeout)
            .ToString(CultureInfo.InvariantCulture);
        throw new InvalidOperationException(
            $"{operation} produced neither a navigation away from {authPagePath}, a signed-in state, "
            + $"nor an error alert within {budget} ms (url: {Page.Url}).");
    }

    // After a successful auth verdict reached while the page is still on the auth page, waits (up to
    // AuthTimeout) for the post-auth full navigation away from it to commit AND fire its load event
    // (WaitForURLAsync's default WaitUntil is Load), so the caller's interactivity wait runs against
    // the new page rather than the old one. Returns at once when the URL has already left the auth
    // page. A success that renders in place with no navigation is not failed here: the timeout
    // is swallowed and the caller carries on.
    private async Task WaitForPendingNavigationAwayFromAsync(string authPagePath)
    {
        if (!Page.Url.Contains(authPagePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await Page.WaitForURLAsync(
                url => !url.Contains(authPagePath, StringComparison.OrdinalIgnoreCase),
                new() { Timeout = E2ETestConfiguration.AuthTimeout }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            // No navigation came: the signed-in state rendered in place, which the result wait has
            // already accepted. Fall through to the interactivity wait.
        }
    }

    // The two losing waits of the three-way race always fault on timeout. Observing them keeps a
    // finalized faulted Task from raising TaskScheduler.UnobservedTaskException later.
    private static void Observe(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    // Within the grace window, treats EITHER the forceLoad navigating away from the auth page OR the
    // interactive logout button appearing as success — so a transient error-alert flash during a slow
    // Server-mode success path is not mistaken for a real failure. See E2ETestConfiguration.AuthGraceTimeout.
    private async Task<bool> AuthSucceededWithinGraceAsync(string authPagePath, ILocator logoutButton)
    {
        try
        {
            await Page.WaitForURLAsync(
                url => !url.Contains(authPagePath, StringComparison.OrdinalIgnoreCase),
                new() { Timeout = E2ETestConfiguration.AuthGraceTimeout }).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            // No navigation within the grace window. Playwright surfaces this as a navigation
            // PlaywrightException or, for WaitForURLAsync specifically, a System.TimeoutException, so catch
            // both. Fall back to the interactive logout-button signal: the failed-login path (e.g. the
            // deleted-account relogin) has neither navigation nor a logout button, so the caller then
            // raises the InvalidOperationException it expects instead of leaking this timeout.
            return await logoutButton.IsVisibleAsync().ConfigureAwait(false);
        }
    }

    protected Task NavigateAndWaitAsync(string path) =>
        Page.GotoAndWaitForBlazorAsync(path);

    /// <summary>
    /// Fills a form field and waits for the value to persist, guarding against the Blazor
    /// InteractiveAuto re-hydration race. Delegates to the single shared
    /// <see cref="PageExtensions.FillAndVerifyAsync"/> helper.
    /// </summary>
    protected static Task FillFieldAsync(ILocator field, string value) =>
        field.FillAndVerifyAsync(value);

    protected static string UniqueId() => Guid.NewGuid().ToString("N")[..8];

    // Scan a MudDataGrid list page. The grid renders its container before its async ServerData load
    // fires, so we must wait for a post-load signal (a data row) before scanning. Waiting for the
    // loading bar to "hide" is racy: with no bar present yet that wait resolves instantly, then the
    // transient unnamed role="progressbar" loading bar appears and trips aria-progressbar-name. A visible
    // row reliably means the load settled, so the CALLER must guarantee the list has at least one row:
    // a list the seeder does not populate needs the test to create its own row first, or the scan waits
    // out this timeout whenever no earlier test happened to leave one behind.
    // Scans with the pager-combobox exception: a grid list page's sole combobox is its MudTablePager
    // "rows per page" select, which MudBlazor 9.6.0 renders without an accessible name (see
    // AxeOptions.Wcag21AaExceptMudPagerCombobox — accepted upstream limitation, not reachable from app
    // markup). Every other WCAG 2.1 AA rule still runs; non-grid scans (ScanAsync) stay fully strict.
    protected async Task ScanGridAsync()
    {
        await Expect(Page.Locator(".mud-table-body .mud-table-row").First)
            .ToBeVisibleAsync(new() { Timeout = 15_000 }).ConfigureAwait(false);
        await Expect(Page.Locator("[role='progressbar']")).ToHaveCountAsync(0, new() { Timeout = 15_000 }).ConfigureAwait(false);
        await Page.AssertNoAccessibilityViolationsAsync(AxeOptions.Wcag21AaExceptMudPagerCombobox).ConfigureAwait(false);
    }

    // Scan the current (settled) page for WCAG 2.1 AA violations. Guards against any residual loading
    // bar so axe sees the stable DOM, not a transient loading state.
    protected async Task ScanAsync()
    {
        await Expect(Page.Locator("[role='progressbar']")).ToHaveCountAsync(0, new() { Timeout = 15_000 }).ConfigureAwait(false);
        await Page.AssertNoAccessibilityViolationsAsync(AxeOptions.Wcag21Aa).ConfigureAwait(false);
    }

    /// <summary>
    /// Seeds the framework theme cookie (<c>mmca_theme=dark</c>, read by the Common UI's
    /// <c>theme.js</c>) on the browser context, so the next page load starts in dark mode. Call it
    /// before navigating, then <see cref="WaitForDarkModeAsync"/> before scanning.
    /// </summary>
    protected Task SeedDarkThemeAsync() =>
        Page.Context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = "mmca_theme",
                Value = "dark",
                Url = BaseUrl,
            },
        ]);

    /// <summary>
    /// Waits until dark mode is actually applied. The Common theme toggle's accessible name flips to
    /// "Switch to light mode" once <c>ThemeService</c> has initialized from the cookie and the
    /// MudThemeProvider re-rendered with the dark palette: the reliable "dark is applied" signal. The
    /// layout renders the toggle twice (app bar plus the mobile nav top row), so this waits on the
    /// desktop cluster's copy. The name is the English resource, matching the default E2E culture.
    /// </summary>
    protected Task WaitForDarkModeAsync() =>
        Expect(Page.Locator(".appbar-icon-actions").First
                .GetByRole(AriaRole.Button, new() { Name = "Switch to light mode" }))
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
}
