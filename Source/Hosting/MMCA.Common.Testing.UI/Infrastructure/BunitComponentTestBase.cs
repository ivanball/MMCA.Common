using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.UI;
using MMCA.Common.UI.Services;
using MMCA.Common.UI.Services.Capabilities;
using MMCA.Common.UI.Services.Culture;
using MMCA.Common.UI.Services.Navigation;
using Moq;
using MudBlazor;
using MudBlazor.Services;

namespace MMCA.Common.Testing.UI;

/// <summary>
/// Shared base for bUnit component tests across MMCA repos. Registers MudBlazor services, puts
/// JSInterop in loose mode (so MudBlazor components that probe JS during render don't throw), and
/// wires the real authorization service over a mutable provider so <c>&lt;AuthorizeView&gt;</c> (its
/// <c>Roles</c> included) and pages that inject <see cref="AuthenticationStateProvider"/> directly both
/// work. Anonymous by default; pass an authenticated <see cref="ClaimsPrincipal"/> (see <see cref="TestPrincipal"/>) to
/// <see cref="RenderAs{TComponent}"/> to exercise the authorized branch.
/// </summary>
/// <remarks>
/// The provider is <b>mutable</b> (a superset of a hardcoded-anonymous one) so it serves both
/// cascading-<c>AuthenticationState</c> consumers and pages that call
/// <see cref="AuthenticationStateProvider.GetAuthenticationStateAsync"/> on the injected service.
/// <para>
/// Written against bUnit v2 (the line compatible with xUnit v3 / Microsoft Testing Platform): the
/// context base is <c>BunitContext</c> and the render entry point is <c>Render&lt;T&gt;</c>. If a
/// restore ever resolves bUnit v1.x instead, the ONLY changes needed are here (base class
/// <c>TestContext</c>, <c>Render</c> → <c>RenderComponent</c>); derived test classes call
/// <see cref="RenderUnderTest{TComponent}"/> / <see cref="RenderAs{TComponent}"/> and never touch the
/// version-specific symbols.
/// </para>
/// </remarks>
public abstract class BunitComponentTestBase : BunitContext
{
    /// <summary>An unauthenticated principal (no authentication type ⇒ <c>IsAuthenticated == false</c>).</summary>
    protected static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private readonly MutableAuthenticationStateProvider _authProvider = new(Anonymous);
    private bool _rendererInfoSet;

    protected BunitComponentTestBase()
    {
        Services.AddMudServices();

        // The vendor-neutral toast/confirm facades every migrated page and the shared Result helpers
        // inject. They wrap the MudBlazor services registered on the line above, so they belong right
        // here: without them a consumer's component test fails to resolve IToastService and each repo
        // ends up re-registering the same pair in its own base. TryAdd inside, so a test that wants a
        // recording double registers one afterwards (last registration wins).
        Services.AddCommonUiFacades();

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddAuthorizationCore();

        // bUnit pre-registers a placeholder IAuthorizationService that throws, and AddAuthorizationCore
        // only TryAdds, so the real service is registered explicitly. It evaluates the requirements a
        // view builds (Roles, the default deny-anonymous policy), where a permissive double would
        // authorize every authenticated principal whatever the view asks for.
        Services.AddSingleton<IAuthorizationService, DefaultAuthorizationService>();
        Services.AddSingleton<AuthenticationStateProvider>(_authProvider);

        // Localization (ADR-027): components/pages inject IStringLocalizer<T>. Registering the open
        // generic here lets every component test render localized markup (resolving to the neutral/English
        // resources in the component's own assembly) without per-test setup.
        Services.AddLogging();
        Services.AddLocalization();

        // The clock components measure staleness against (the notification bell's poll interval and
        // navigation-refresh window, §19). TryAdd so a test that drives time deterministically
        // registers a FakeTimeProvider of its own; AddLogging above already brought in the options
        // infrastructure, so IOptions<T> of an unconfigured settings class resolves to its defaults.
        Services.TryAddSingleton(TimeProvider.System);

        // The viewer time-zone service the notification and session pages format instants with. Under
        // loose JSInterop the browser read returns null, so pages render in UTC unless a test sets up
        // the "getTimeZone" call itself.
        Services.TryAddScoped<ViewerTimeZone>();

        // The device-capability defaults AddUIShared registers on every head (ADR-042) and the
        // browser-origin public link builder it registers for share, copy-link and QR components, so a
        // component that injects a capability contract resolves the same null defaults production
        // starts from instead of each repo's test base mirroring the list by hand. Both TryAdd, so a
        // test that wants another implementation registers it afterwards with a plain Add (last
        // registration wins).
        Services.AddDeviceCapabilityDefaults();
        Services.TryAddScoped<IPublicLinkBuilder, NavigationPublicLinkBuilder>();
    }

    /// <summary>
    /// Wires the services a <c>DataGridListPageBase</c> page needs in bUnit and puts the renderer into
    /// the mode the page's load path branches on. Call it LAST in a test class constructor, after every
    /// <c>Services.Add*</c> call the test makes (its own and the base's).
    /// <para>
    /// The ordering is load-bearing, which is the whole reason this exists as one helper:
    /// <c>SetRendererInfo</c> builds and FREEZES the bUnit service provider, so any registration made
    /// after it is silently ignored, and the page then resolves the framework default instead of the
    /// test's double.
    /// </para>
    /// <para>
    /// <paramref name="stubViewport"/> substitutes MudBlazor's <see cref="IBrowserViewportService"/>
    /// with a double that answers every subscription at once with a desktop breakpoint, so <c>IsMobile</c>
    /// stays deterministically false and <c>IsLayoutKnown</c> turns true: in bUnit no browser answers the
    /// breakpoint subscription, so the real service would leave the card/grid choice up to timing, and a
    /// page that never hears from the viewport renders neither layout. Pass false to exercise the real one. Registered with a plain Add (not TryAdd) on
    /// purpose: <c>AddMudServices</c> already registered the real implementation, and last
    /// registration wins.
    /// </para>
    /// </summary>
    /// <param name="isInteractive">
    /// Whether the renderer reports as interactive. True is the usual choice: list pages bound their
    /// SSR prerender fetches on <c>RendererInfo.IsInteractive</c>, so a non-interactive renderer means
    /// no data ever loads. Pass false to assert the prerender branch.
    /// </param>
    /// <param name="rendererName">The renderer name bUnit reports, matching the host under test.</param>
    /// <param name="stubViewport">Whether to substitute the desktop-breakpoint <see cref="IBrowserViewportService"/> double.</param>
    protected void ConfigureDataGridListPageHost(
        bool isInteractive = true,
        string rendererName = "Server",
        bool stubViewport = true)
    {
        Services.TryAddScoped<ListPageStateService>();
        Services.TryAddScoped<ListPageQueryStateService>();

        if (stubViewport)
        {
            Services.AddSingleton(DesktopViewport());
        }

        // The list-page base persists its grid state across the prerender/interactive boundary.
        AddBunitPersistentComponentState();

        // MUST be last: this freezes the service provider.
        SetRendererInfo(new RendererInfo(rendererName, isInteractive));
    }

    /// <summary>
    /// A viewport double that, like the real service with <c>fireImmediately</c>, notifies a new
    /// subscriber of the current breakpoint, here always a 1280 x 800 desktop.
    /// </summary>
    private static IBrowserViewportService DesktopViewport()
    {
        var viewport = new Mock<IBrowserViewportService>();
        viewport
            .Setup(v => v.SubscribeAsync(It.IsAny<IBrowserViewportObserver>(), It.IsAny<bool>()))
            .Returns((IBrowserViewportObserver observer, bool fireImmediately) => fireImmediately
                ? observer.NotifyBrowserViewportChangeAsync(new BrowserViewportEventArgs(
                    observer.Id, new BrowserWindowSize { Width = 1280, Height = 800 }, Breakpoint.Lg, isImmediate: true))
                : Task.CompletedTask);
        return viewport.Object;
    }

    /// <summary>Sets the principal the injected <see cref="AuthenticationStateProvider"/> returns (and notifies listeners) without re-rendering a new root — useful for mid-test auth changes.</summary>
    protected void SetUser(ClaimsPrincipal principal) => _authProvider.SetPrincipal(principal);

    /// <summary>Renders <typeparamref name="TComponent"/> as the anonymous user.</summary>
    protected IRenderedComponent<TComponent> RenderUnderTest<TComponent>(
        Action<ComponentParameterCollectionBuilder<TComponent>> parameters)
        where TComponent : IComponent
        => RenderAs(Anonymous, parameters);

    /// <summary>
    /// Says how the renderer reports itself. A test that never calls it renders as an interactive server
    /// page, which is what a user acts on; call it (after every <c>Services.Add*</c>, because it freezes the
    /// service provider) for the pre-rendered page or another renderer.
    /// </summary>
    /// <param name="rendererInfo">The renderer's name and whether it is interactive.</param>
    protected new void SetRendererInfo(RendererInfo? rendererInfo)
    {
        _rendererInfoSet = true;
        base.SetRendererInfo(rendererInfo);
    }

    /// <summary>Renders <typeparamref name="TComponent"/> as <paramref name="principal"/>, driving both the cascading <c>AuthenticationState</c> and the injected provider.</summary>
    protected IRenderedComponent<TComponent> RenderAs<TComponent>(
        ClaimsPrincipal principal,
        Action<ComponentParameterCollectionBuilder<TComponent>> parameters)
        where TComponent : IComponent
    {
        if (!_rendererInfoSet)
        {
            SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        }

        _authProvider.SetPrincipal(principal);
        return Render<TComponent>(p =>
        {
            p.AddCascadingValue(Task.FromResult(new AuthenticationState(principal)));
            parameters(p);
        });
    }

    /// <summary>
    /// Renders MudBlazor's popover, dialog, and snackbar providers into the test's render root so
    /// components that open a <c>MudMessageBox</c>/dialog or raise a snackbar have somewhere to render.
    /// Render this BEFORE the component under test, then click into the returned providers' markup.
    /// </summary>
    protected MudProviderHandles RenderMudProviders()
    {
        var popover = Render<MudPopoverProvider>();
        var dialog = Render<MudDialogProvider>();
        var snackbar = Render<MudSnackbarProvider>();
        return new MudProviderHandles(popover, dialog, snackbar);
    }

    /// <summary>Handles to the rendered MudBlazor providers (query <see cref="Dialog"/> for message-box/dialog markup, <see cref="Snackbar"/> for toasts).</summary>
    protected sealed record MudProviderHandles(
        IRenderedComponent<MudPopoverProvider> Popover,
        IRenderedComponent<MudDialogProvider> Dialog,
        IRenderedComponent<MudSnackbarProvider> Snackbar);

    private sealed class MutableAuthenticationStateProvider(ClaimsPrincipal initial) : AuthenticationStateProvider
    {
        private ClaimsPrincipal _principal = initial;

        public void SetPrincipal(ClaimsPrincipal principal)
        {
            _principal = principal;
            NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(principal)));
        }

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(_principal));
    }
}
