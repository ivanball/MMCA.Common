using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Lists;
using MMCA.Common.UI.Resources;
using MMCA.Common.UI.Services;
using MudBlazor;
using MudBlazor.Services;

namespace MMCA.Common.UI.Pages.Common;

/// <summary>
/// Base class for list pages using <see cref="MudDataGrid{T}"/> with server-side paging.
/// Encapsulates the common CTS management, loading state, filter/sort extraction from
/// <see cref="GridState{T}"/>, error handling, mobile/desktop viewport detection, and
/// <see cref="IAsyncDisposable"/> pattern that is otherwise repeated across every list page.
/// </summary>
/// <typeparam name="TDto">The DTO type displayed in the grid.</typeparam>
public abstract partial class DataGridListPageBase<TDto> : ComponentBase, IBrowserViewportObserver, IListLayoutSource, IAsyncDisposable, IDisposable
{
    [Inject] protected IToastService Toast { get; set; } = default!;
    [Inject] private IStringLocalizer<SharedResource> Localizer { get; set; } = default!;
    [Inject] private IBrowserViewportService BrowserViewportService { get; set; } = default!;
    [Inject] private ListPageStateService ListPageStateService { get; set; } = default!;
    [Inject] private ListPageQueryStateService QueryStateService { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private PersistentComponentState ApplicationState { get; set; } = default!;

    /// <summary>
    /// Gets a value indicating whether the list is loading. Always true while the renderer is not
    /// interactive (the SSR prerender pass): the grid fetches from <c>OnAfterRenderAsync</c>, which a
    /// static render never reaches, so without this the prerendered HTML would carry the
    /// "no records" empty state until the interactive render loads the rows. Once interactive it
    /// reflects the latest load only (see <see cref="RunFetchAsync{TResult}"/>).
    /// </summary>
    protected bool IsLoading
    {
        get => field || !RendererInfo.IsInteractive;
        private set;
    }

    /// <summary>
    /// Gets a value indicating whether the most recent grid/mobile fetch failed. On failure the
    /// grid renders with zero rows, which is visually identical to a genuinely empty list once
    /// the error toast expires, so pages should branch on this flag in
    /// <c>NoRecordsContent</c> (or above the mobile list) to show an inline
    /// error-with-retry instead of the "no records" empty state. Reset by the next fetch.
    /// </summary>
    protected bool LoadFailed { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the NEWEST load completed and proved the list empty
    /// (<c>TotalItems == 0</c>). Bind it to <c>ListNoRecordsContent.EmptyConfirmed</c>. Loading flags
    /// cannot tell this: the loading state ends, and renders, before MudDataGrid has received the
    /// rows, and the grid paints its NoRecordsContent in every render where it holds none, so a gate
    /// on <see cref="IsLoading"/> flashed the empty text before a non-empty page (U-35). False before
    /// the first load completes, while a load is in flight, after a failed or cancelled load, and
    /// always while the renderer is not interactive.
    /// </summary>
    protected bool EmptyConfirmed
    {
        get => field && RendererInfo.IsInteractive;
        private set;
    }

    protected abstract string Title { get; }

    /// <summary>True when the viewport is in MudBlazor's Xs or Sm breakpoint (phone or small tablet, &lt; 960 px; the layout's sidebar collapses separately, below 1024 px).</summary>
    protected bool IsMobile { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the first viewport notification has arrived and set
    /// <see cref="IsMobile"/>. False during the SSR prerender and the first interactive render, when
    /// <see cref="IsMobile"/> is only its default: rendering a layout then took the desktop grid, which
    /// a phone swapped for the card list once the viewport answered, fetching twice and moving
    /// everything below the list (CLS 0.3 to 0.44 on a phone, X-17). <see cref="ListPageShell{TItem}"/>
    /// reads it and renders a viewport-high placeholder, and fetches nothing, until it is true; the
    /// chosen layout then fetches once. A page with its own <c>@if (IsMobile)</c> markup gates on it
    /// the same way.
    /// </summary>
    protected bool IsLayoutKnown { get; private set; }

    /// <inheritdoc />
    bool IListLayoutSource.IsLayoutKnown => IsLayoutKnown;

    // ── Mobile card-view state ──
    protected IReadOnlyList<TDto> MobileItems { get; private set; } = [];
    protected int MobileTotalItems { get; private set; }
    protected int MobileCurrentPage { get; set; } = 1;
    protected int MobilePageSize { get; set; } = 10;

    /// <summary>
    /// Current page for the MudDataGrid (0-indexed). Bind in Razor via
    /// <c>@bind-CurrentPage="CurrentPageState"</c>. Restored from saved state on initialization,
    /// so the grid's first <c>ServerData</c> call fetches the correct page directly.
    /// </summary>
    protected int CurrentPageState { get; set; }

    /// <summary>
    /// Rows per page to pass to the MudDataGrid. Bind in Razor via
    /// <c>RowsPerPage="@RowsPerPageState"</c> (one-way; the grid's pager owns updates after
    /// first render). Restored from saved state on initialization so the pager's
    /// <c>OnInitializedAsync</c> sees a non-null <c>_rowsPerPage</c> and skips its
    /// <c>PageSizeOptions.FirstOrDefault()</c> fallback. Defaults to 10 to match MudDataGrid v9's
    /// own default.
    /// </summary>
    protected int RowsPerPageState { get; set; } = 10;

    /// <summary>
    /// Compact (dense) grid density toggle. Bind in Razor via <c>Dense="@DenseGrid"</c> on the
    /// <see cref="MudDataGrid{T}"/> and surface a toggle that calls <see cref="ToggleDensity"/>.
    /// Restored from saved state on initialization and persisted (URL + in-memory + sessionStorage)
    /// so the user's density choice survives navigation, refresh, and shareable links. Defaults to
    /// <see langword="false"/> (comfortable density).
    /// </summary>
    protected bool DenseGrid { get; private set; }

    // Upper bound (ms) on the SSR pre-render data fetch. In prod the backend is warm and the fetch
    // completes well under this, so the persist/restore optimization below still works; under a cold
    // or unreachable backend (e.g. CI cold-start) it caps how long prerender can block before falling
    // back to an empty grid that the first interactive ServerData call refills.
    private const int PrerenderFetchTimeoutMs = 5000;

    // MudDataGrid v9 puts its height-bound scroll viewport on `.mud-table-container`. A virtualized
    // grid scrolls THERE, not on the document, so scroll tracking and restore have to follow it.
    private const string VirtualizedScrollContainerSelector = ".mud-table-container";

    private CancellationTokenSource? _cts;
    private bool _disposed;
    private IJSObjectReference? _scrollModule;
    private PersistingComponentStateSubscription? _persistenceSubscription;
    private GridData<TDto>? _persistedGridData;
    private GridData<TDto>? _lastSuccessfulGridData;

    // The newest paged load; a superseded LoadServerDataAsync call returns this load's result.
    private Task<GridData<TDto>>? _newestPagedLoad;
    private DotNetObjectReference<DataGridListPageBase<TDto>>? _dotNetRef;
    private double? _pendingScrollRestore;
    private int _savedPage;
    private int _savedPageSize;

    // True while a page restored from the URL or saved state is not yet on the grid (Store Run 5 D8). The
    // grid's first load starts before the first-render setup can touch the grid, with its page reset to
    // 0 by the RowsPerPage parameter, so while this is set that load asks for the restored page itself
    // (ResolvePage) instead of rendering page-1 rows under the restored pager and saving p=0. The first
    // paged load takes it, so a page the user picks after that is never overridden by the restore.
    private bool _restoredPagePending;
    private string? _savedSortColumn;
    private bool _savedSortDescending;

    // True while a sort restored from the URL or saved state has not yet been applied to the grid.
    // Every list page seeds a default column sort, so the grid's own SortDefinitions are never
    // empty on the first fetch; this flag lets the restored sort win until it is applied.
    private bool _restoredSortPending;

    // The grid's own sort when the restored sort began overriding it (see ResolveSortParameters).
    private (string? Column, string? Direction)? _shadowedGridSort;
    // Set when the viewport widens from the phone card list back to the grid: the grid is created anew
    // there, so the pager, page size and sort are restored onto it once it has rendered (Run 17 O-73).
    // Also set when the first-render setup finds no grid yet (a shell holding both layouts back until
    // the viewport answers, X-17): the grid that renders after it takes the restored state the same way.
    private bool _restoreGridWhenRendered;

    // Set by the first viewport notification until the render it queued has run (that render's
    // after-render clears it), and set when the first-render setup paused for that render, which then
    // resumes it. See RunFirstRenderSetupAsync.
    private bool _layoutRenderPending;
    private bool _setupWaitsForLayoutRender;
    private bool _suppressNextLocationChanged;

    // Set by NavigateAway: the page is leaving, so it no longer reloads on a location change or mirrors
    // its state to the URL (a replace navigation landing after the redirect overrode it, A-23).
    private bool _navigatingAway;
    private bool _locationHandlerRegistered;
    private bool _deferSessionPersist;
    private readonly string _scrollTrackerId = Guid.NewGuid().ToString();

    /// <inheritdoc />
    public Guid Id { get; } = Guid.NewGuid();

    /// <inheritdoc />
    public ResizeOptions ResizeOptions { get; } = new() { ReportRate = 250 };

    /// <summary>Override in derived pages to save page-specific filter/search values (e.g., search string, status dropdown).</summary>
    protected virtual void SaveFilters(Dictionary<string, string> filters) { }

    /// <summary>Override in derived pages to restore page-specific filter/search values from saved state.</summary>
    protected virtual void RestoreFilters(IReadOnlyDictionary<string, string> filters) { }

    /// <summary>
    /// Override in derived pages to expose the <see cref="MudDataGrid{T}"/> component reference
    /// (typically a <c>private MudDataGrid&lt;TDto&gt;? _dataGrid;</c> field captured via
    /// <c>@ref="_dataGrid"</c> in the Razor markup). The base class needs this to programmatically
    /// restore <c>RowsPerPage</c> after first render; see <see cref="OnAfterRenderAsync"/>.
    /// Returns <see langword="null"/> by default for pages that don't need rows-per-page restoration
    /// (e.g., mobile-only pages).
    /// </summary>
    protected virtual MudDataGrid<TDto>? GridRef => null;

    /// <summary>
    /// Override in derived pages that render a <see cref="MobileInfiniteScrollList{TItem}"/> on a phone
    /// to expose it, as <see cref="GridRef"/> exposes the grid. The base needs it to reload the card list
    /// when a same-route navigation (back/forward, or a link to this page with other filters) restores
    /// new filters: without it only the grid reloaded, so the phone kept the cards of the old filters.
    /// Returns <see langword="null"/> by default; such a page then reloads through
    /// <see cref="OnMobileDataRequestedAsync"/>.
    /// </summary>
    protected virtual MobileInfiniteScrollList<TDto>? MobileListRef => null;

    /// <summary>
    /// Opt-in switch for MudDataGrid row virtualization. Defaults to <see langword="false"/>, so every
    /// existing page keeps its pager and its <c>ServerData</c> binding untouched. A page that overrides
    /// this to <see langword="true"/> binds <c>Virtualize="true"</c>, <c>Height="@VirtualizedGridHeight"</c>,
    /// <c>ItemSize="VirtualizedItemSize"</c> and <c>VirtualizeServerData</c> (wired to
    /// <see cref="LoadVirtualizedServerDataAsync"/>) in its markup INSTEAD of <c>ServerData</c>: MudBlazor
    /// v9 accepts only one of the two funnels, and binding both leaves the grid fetching through the
    /// pager it no longer renders. Turning this on also disables the pager-restore machinery
    /// (rows-per-page / current-page restoration and the <c>p</c>/<c>ps</c> URL mirror), which has no
    /// meaning without a pager; sort, filter and density persistence still apply.
    /// </summary>
    protected virtual bool VirtualizeGrid => false;

    /// <summary>
    /// The CSS height bound to <c>Height</c> on a virtualized grid. MudDataGrid v9 virtualizes only when
    /// <c>Height</c> is set (the scroll viewport is what bounds the rendered window), so this is
    /// mandatory rather than cosmetic. Defaults to <c>70vh</c>, which leaves room for the page header and
    /// toolbar on a laptop viewport; override for a page whose chrome is taller or shorter.
    /// </summary>
    protected virtual string VirtualizedGridHeight => "70vh";

    /// <summary>
    /// The row height in pixels bound to <c>ItemSize</c> on a virtualized grid. MudBlazor sizes the
    /// spacer elements above and below the rendered window from this number, so a value far from the
    /// real rendered row height makes the scrollbar drift and the fetch window overshoot. Defaults to
    /// <c>52</c>, the comfortable-density MudDataGrid row height; a dense grid is nearer <c>36</c>.
    /// </summary>
    protected virtual int VirtualizedItemSize => 52;

    /// <summary>
    /// Reads URL query string as the source of truth for paging, sort, and filter state,
    /// then merges in the in-memory <see cref="ListPageStateService"/> entry for scroll
    /// position (which is too noisy to keep in the URL). Subscribes to
    /// <see cref="NavigationManager.LocationChanged"/> so browser back/forward navigation
    /// re-applies state and reloads the grid.
    /// </summary>
    protected override void OnInitialized()
    {
        // Restore grid data persisted during SSR pre-render so the first interactive
        // ServerData call returns immediately without a redundant API round-trip.
        // This eliminates the visible cancel-retry cycle caused by the InteractiveAuto
        // render mode transition (SSR → Server → WASM) and MudDataGrid re-initialization.
        var persistKey = $"grid:{GetType().FullName}";
        if (ApplicationState.TryTakeFromJson<PersistedGridState>(persistKey, out var restored) && restored is not null)
        {
            _persistedGridData = new GridData<TDto> { Items = restored.Items, TotalItems = restored.TotalItems };
        }

        // An explicit render mode is required: this page inherits its render mode from
        // <Routes @rendermode="InteractiveAuto"> rather than declaring one itself, so the
        // framework cannot infer a render mode for the persistence callback during the static
        // prerender pass (InferRenderModes) and throws
        // "The registered callback <OnInitialized> must be associated with a component or
        // define an explicit render mode". Passing InteractiveAuto resolves the association
        // while keeping the SSR-prerender persist/restore optimization intact.
        _persistenceSubscription = ApplicationState.RegisterOnPersisting(
            () =>
            {
                // Within budget only: a wide grid of large DTOs at a large page size can outgrow the
                // circuit-start message and leave the page reconnecting forever. Over budget nothing is
                // persisted and the first interactive load fetches, as it does without a prerender.
                if (_lastSuccessfulGridData is not null)
                {
                    ApplicationState.TryPersistAsJsonWithinBudget(persistKey, new PersistedGridState([.. _lastSuccessfulGridData.Items], _lastSuccessfulGridData.TotalItems));
                }

                return Task.CompletedTask;
            },
            Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveAuto);

        // Pin THIS page's route while it is provably current. Grid-state writes are inherently
        // deferred (debounced search, late ServerData completions), so deriving the route from
        // NavigationManager.Uri at WRITE time raced page navigation: a stale write saved state
        // under the NEXT page's key and stamped grid params onto its URL (E2E-diagnosed spurious
        // navigation to /inventory/create?ps=10 that disposed freshly-navigated detail pages).
        _ownRoutePath = new Uri(NavigationManager.Uri).AbsolutePath;

        var urlState = QueryStateService.ReadCurrent();
        var routePath = GetRoutePath();
        var savedState = ListPageStateService.GetState(routePath);

        var urlHasState = HasListPageState(urlState);

        // When the URL carries state (browser back/forward, shareable link), use it.
        // Otherwise, fall back to in-memory state from the current circuit: this
        // restores page, pageSize, sort, and filters when the user navigates back
        // to the list via sidebar, breadcrumbs, or "Back to List" buttons instead
        // of the browser back button.
        var effectiveState = urlHasState || savedState is null ? urlState : savedState;

        CurrentPageState = effectiveState.Page;
        _savedPage = effectiveState.Page;
        _restoredPagePending = effectiveState.Page > 0;
        _savedPageSize = effectiveState.PageSize;
        if (effectiveState.PageSize > 0)
        {
            RowsPerPageState = effectiveState.PageSize;
        }

        MobileCurrentPage = effectiveState.MobilePage;
        RestoreSort(effectiveState);
        RestoreColumnFilters(effectiveState);
        DenseGrid = effectiveState.DenseGrid;
        RestoreFilters(effectiveState.Filters);

        // When neither URL nor in-memory state is available (new circuit after
        // forceLoad or session teardown), defer the sessionStorage write so that
        // OnAfterRenderAsync can hydrate the original values before they are
        // overwritten by the first LoadServerDataAsync call.
        _deferSessionPersist = !urlHasState && savedState is null;

        // Scroll position is not in the URL, so fall back to the in-memory snapshot.
        if (savedState is { ScrollPosition: > 0 })
        {
            _pendingScrollRestore = savedState.ScrollPosition;
        }

        NavigationManager.LocationChanged += OnLocationChanged;
        _locationHandlerRegistered = true;

        base.OnInitialized();
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
    {
        if (_suppressNextLocationChanged)
        {
            _suppressNextLocationChanged = false;
            return;
        }

        // A derived page redirected away on this (or an earlier) location change: reloading here would
        // end in a replace navigation to this route, after the redirect, and cancel it.
        if (_navigatingAway)
        {
            return;
        }

        // Only react when the user navigates within the same list page (back/forward
        // between filtered states). Different paths are handled by component disposal.
        var newPath = new Uri(e.Location, UriKind.Absolute).AbsolutePath;
        if (!string.Equals(newPath, GetRoutePath(), StringComparison.Ordinal))
        {
            return;
        }

        // An echo of a save already applied is not a navigation. The writer suppresses its own echo,
        // but a second live instance on the same route hears it unsuppressed: reloading there saves
        // and rewrites the URL, the first instance hears that, and the two reload each other without
        // end. A real back/forward moves the URL off the saved state, so it still reloads.
        if (IsEchoOfSavedState(e.Location))
        {
            return;
        }

        var urlState = QueryStateService.ReadCurrent();
        _savedPage = urlState.Page;
        _restoredPagePending = false;
        _savedPageSize = urlState.PageSize;
        if (urlState.PageSize > 0)
        {
            RowsPerPageState = urlState.PageSize;
        }
        RestoreSort(urlState);
        RestoreColumnFilters(urlState);
        DenseGrid = urlState.DenseGrid;
        MobileCurrentPage = urlState.MobilePage;
        RestoreFilters(urlState.Filters);

        _ = InvokeAsync(async () =>
        {
            await ReloadActiveLayoutAfterNavigationAsync(urlState.Page);
            StateHasChanged();
        });
    }

    /// <summary>
    /// Reloads whichever layout is rendered after a same-route navigation restored new state. On a
    /// phone with a card list (<see cref="MobileListRef"/>) that list is the active layout, so it
    /// reloads the way a filter change does (<see cref="ReloadActiveLayoutAsync"/>: save, then reset
    /// from page 1); reloading only the grid left the phone on the cards of the old filters. Otherwise
    /// the grid takes the URL's page, column filters and sort and reloads, and a phone page without a
    /// card list reference reloads through <see cref="OnMobileDataRequestedAsync"/>.
    /// </summary>
    /// <param name="urlPage">The 0-based page the URL carries.</param>
    private async Task ReloadActiveLayoutAfterNavigationAsync(int urlPage)
    {
        if (IsMobile && MobileListRef is { } mobileList)
        {
            await ReloadActiveLayoutAsync(mobileList);
            return;
        }

        if (GridRef is { } grid)
        {
            // A virtualized grid renders no pager, so there is no CurrentPage to re-apply; the
            // reload alone re-reads the restored sort/filters.
            if (!VirtualizeGrid)
            {
                ApplyCurrentPageFromUrl(grid, urlPage);
            }

            // The URL's column filters replace the grid's before the reload below reads them.
            ApplyRestoredColumnFiltersToGrid(grid);

            // Applying a restored sort reloads the grid itself; otherwise reload here.
            if (!await ApplyRestoredSortToGridAsync(grid))
            {
                await grid.ReloadServerData();
            }
        }

        if (IsMobile)
        {
            await OnMobileDataRequestedAsync();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "BL0005:Component parameter should not be set outside of its component", Justification = "MudDataGrid v9 exposes no public method to set CurrentPage to an arbitrary index; the property setter is the documented mechanism and is well-behaved.")]
    private static void ApplyCurrentPageFromUrl(MudDataGrid<TDto> grid, int targetPage)
    {
        if (grid.CurrentPage != targetPage)
        {
            grid.CurrentPage = targetPage;
        }
    }

    /// <inheritdoc />
    public Task NotifyBrowserViewportChangeAsync(BrowserViewportEventArgs browserViewportEventArgs) =>
        InvokeAsync(async () =>
        {
            var wasMobile = IsMobile;
            IsMobile = BreakpointConstants.IsMobileBreakpoint(browserViewportEventArgs.Breakpoint);

            // The first notification picks the layout: a gated shell renders it in the render below.
            _layoutRenderPending |= !IsLayoutKnown;
            IsLayoutKnown = true;

            if (IsMobile && !wasMobile)
            {
                MobileCurrentPage = 1;
                await OnMobileDataRequestedAsync();
            }
            else if (!IsMobile && wasMobile)
            {
                PrepareGridRestoreAfterWidening();
            }

            StateHasChanged();
        });

    /// <summary>
    /// The phone card list replaced the grid, and widening renders a NEW grid that starts on page 1 at
    /// the default page size and sort. The saved state still holds the pager the user left (the card
    /// list saves its filters and keeps the pager), so seed the new grid's parameters from it and let
    /// the next render put the page size, page and sort back on the grid.
    /// </summary>
    private void PrepareGridRestoreAfterWidening()
    {
        if (VirtualizeGrid || ListPageStateService.GetState(GetRoutePath()) is not { } saved)
        {
            return;
        }

        _savedPage = saved.Page;
        _savedPageSize = saved.PageSize;
        CurrentPageState = saved.Page;
        _restoredPagePending = saved.Page > 0;
        if (saved.PageSize > 0)
        {
            RowsPerPageState = saved.PageSize;
        }

        RestoreSort(saved);
        RestoreColumnFilters(saved);
        _restoreGridWhenRendered = true;
    }

    /// <summary>
    /// Subscribes to viewport changes after the first render (JS interop requires a rendered DOM),
    /// imports the scroll-tracking JS module, restores rows-per-page (which MudDataGrid v9
    /// cannot accept via parameter without resetting <c>CurrentPage</c>), and restores any
    /// pending scroll position once the grid has rendered its rows.
    /// </summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await RunFirstRenderSetupAsync();
        }
        else
        {
            await OnLaterRenderAsync();
        }

        // Restore scroll only after the grid has finished its first data load and rendered rows.
        if (_pendingScrollRestore is { } pending && !IsLoading && _scrollModule is not null)
        {
            _pendingScrollRestore = null;
            try
            {
                await _scrollModule.InvokeVoidAsync("setScrollPosition", pending, ScrollContainerSelector);
            }
            catch (JSDisconnectedException)
            {
                // Circuit gone: there is no page left to scroll.
            }
        }

        await base.OnAfterRenderAsync(firstRender);
    }

    /// <summary>
    /// After-render work for every render but the first: resume a first-render setup that paused for
    /// the layout render, or put the saved pager and sort on a grid that has just been created.
    /// </summary>
    private async Task OnLaterRenderAsync()
    {
        _layoutRenderPending = false;
        if (_setupWaitsForLayoutRender)
        {
            _setupWaitsForLayoutRender = false;
            await ContinueFirstRenderSetupAsync();
        }
        else if (_restoreGridWhenRendered && GridRef is not null)
        {
            // The grid created on widening, or on the first viewport notification, has rendered: put
            // the saved pager and sort back on it.
            _restoreGridWhenRendered = false;
            await RestoreGridStateAsync(needsReload: false);
        }
    }

    /// <summary>
    /// The first interactive render's setup: the viewport subscription, then (in
    /// <see cref="ContinueFirstRenderSetupAsync"/>) the late <c>sessionStorage</c> restore, scroll
    /// tracking, the grid-state restore and <see cref="OnRestoredStateAppliedAsync"/>.
    /// </summary>
    private async Task RunFirstRenderSetupAsync()
    {
        // Subscribe first: its first notification picks the layout a ListPageShell holds back until
        // then (IsLayoutKnown, X-17), so every round trip ahead of it would hold the rows back too.
        if (!await SubscribeToViewportAsync())
        {
            return;
        }

        // A notification answered inside SubscribeAsync queued the render that mounts the chosen layout,
        // and that render runs only after this after-render returns or yields. Resume in its
        // after-render, so the grid or card list mounts before the sessionStorage read below is sent, as
        // when the grid mounted in the first render; continuing here ran the whole mount while that read
        // was outstanding, so a host that answers it late (a slow device, a test holding it) waited out
        // the mount too.
        if (_layoutRenderPending)
        {
            _setupWaitsForLayoutRender = true;
            return;
        }

        await ContinueFirstRenderSetupAsync();
    }

    /// <summary>
    /// The rest of the first-render setup: the late <c>sessionStorage</c> restore, scroll tracking,
    /// the grid-state restore, then <see cref="OnRestoredStateAppliedAsync"/>.
    /// </summary>
    private async Task ContinueFirstRenderSetupAsync()
    {
        // Hydrate scroll/state from sessionStorage now that JS interop is available
        // (the SSR-time OnInitialized only saw the in-memory dictionary, which is
        // empty after a circuit teardown or forceLoad navigation).
        var routePath = GetRoutePath();
        var recovered = await ListPageStateService.RecoverFromSessionAsync(routePath);

        // M236: every await here is an interop round trip the user can navigate away during.
        // DisposeAsync has then already run with nothing to clean up, so each continuation
        // checks _disposed and releases whatever it created after that point.
        if (_disposed)
        {
            await ReleaseLateFirstRenderSetupAsync();
            return;
        }

        var needsSessionRestore = await ApplyHydratedStateAsync(routePath, recovered);
        _deferSessionPersist = false;

        if (!await StartScrollTrackingAsync())
        {
            return;
        }

        if (GridRef is null && !IsLayoutKnown)
        {
            // The viewport has not answered yet, so a ListPageShell still holds both layouts back. The
            // state was restored above, so a grid created from it loads the restored filters and page on
            // its own first load; keep that page pending and put the pager and sort on the grid once it
            // renders, as after a widening.
            _restoreGridWhenRendered = true;
        }
        else
        {
            await RestoreGridStateAsync(needsSessionRestore);
            if (_disposed)
            {
                return;
            }
        }

        await OnRestoredStateAppliedAsync(needsSessionRestore);

        // Ensure the current state is persisted to sessionStorage. This covers the
        // deferred case (first load skipped persist) and keeps sessionStorage in sync
        // after hydration/restoration.
        _ = ListPageStateService.PersistToSessionAsync(routePath).AsTask();
    }

    /// <summary>
    /// Applies the list state <c>sessionStorage</c> hydration recovered, and the scroll position it holds.
    /// </summary>
    /// <param name="routePath">This page's route.</param>
    /// <param name="recovered">The state the hydrate read from <c>sessionStorage</c>, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the hydrated state replaced the state the first load used.</returns>
    private async Task<bool> ApplyHydratedStateAsync(string routePath, ListPageState? recovered)
    {
        // Cross-circuit fallback: when neither URL nor in-memory state was available
        // during OnInitialized (new circuit after forceLoad or session teardown),
        // restore the list-page state sessionStorage hydration recovered. Only the hydrate's own
        // answer counts, never the in-memory entry: a first load that completed while the hydrate was
        // outstanding saved its own state there (restoring that reloaded the grid for nothing, and a
        // page that toasts on a failure during its load toasted twice), and one that completed after
        // the hydrate wrote but before this continuation ran saved over the recovered entry, which
        // dropped the user's restored page and filters.
        var needsSessionRestore = _deferSessionPersist && recovered is not null && HasListPageState(recovered);

        if (needsSessionRestore)
        {
            // Put the recovered entry back in case the first load's save replaced it, so the
            // sessionStorage persist below cannot write the unrestored state over it.
            ListPageStateService.SaveState(routePath, recovered!);
            ApplyRestoredState(recovered!);

            // A phone card list that rendered on the first notification fetched with the
            // filters from before this restore: start it over on the restored ones (the grid reloads
            // in RestoreGridStateAsync).
            if (IsMobile && MobileListRef is { } mobileList)
            {
                await mobileList.ResetAsync();
            }
        }

        if (_pendingScrollRestore is null && (recovered ?? ListPageStateService.GetState(routePath)) is { ScrollPosition: > 0 } scrolled)
        {
            _pendingScrollRestore = scrolled.ScrollPosition;
        }

        return needsSessionRestore;
    }

    /// <summary>
    /// Subscribes to the viewport; the first notification sets <see cref="IsMobile"/> and
    /// <see cref="IsLayoutKnown"/>. Returns <see langword="false"/> when the page was disposed during
    /// the round trip, after releasing the subscription.
    /// </summary>
    private async Task<bool> SubscribeToViewportAsync()
    {
        await BrowserViewportService.SubscribeAsync(this, fireImmediately: true);
        if (_disposed)
        {
            await ReleaseLateFirstRenderSetupAsync();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Starts the window scroll tracker. Returns <see langword="false"/> when the page was disposed
    /// during one of the round trips, after releasing what was created past that point.
    /// </summary>
    private async Task<bool> StartScrollTrackingAsync()
    {
        try
        {
            _scrollModule = await JS.InvokeAsync<IJSObjectReference>(
                "import",
                "./_content/MMCA.Common.UI/list-page-scroll.js");
        }
        catch (JSDisconnectedException)
        {
            // Circuit torn down mid-setup: release what was created, as for a disposal.
            await ReleaseLateFirstRenderSetupAsync();
            return false;
        }

        if (_disposed)
        {
            await ReleaseLateFirstRenderSetupAsync();
            return false;
        }

        _dotNetRef = DotNetObjectReference.Create(this);
        try
        {
            await _scrollModule.InvokeVoidAsync(
                "enableScrollTracking",
                _dotNetRef,
                _scrollTrackerId,
                150,
                ScrollContainerSelector);
        }
        catch (JSDisconnectedException)
        {
            // Circuit torn down mid-setup: release what was created, as for a disposal.
            await ReleaseLateFirstRenderSetupAsync();
            return false;
        }

        if (_disposed)
        {
            await ReleaseLateFirstRenderSetupAsync();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Called once, on the first interactive render, after the saved list state has been applied
    /// and (for a page with a <see cref="GridRef"/>) the grid has been reloaded with it. The default
    /// does nothing.
    /// </summary>
    /// <param name="needsReload">
    /// <see langword="true"/> when the state came late, from <c>sessionStorage</c> after the first
    /// render (a new circuit after a <c>forceLoad</c> navigation or a session teardown), so filters,
    /// sort or paging changed after the first data load already ran with defaults. The base reloads
    /// <see cref="GridRef"/> itself; a page without one (a card list, say) overrides this and reloads
    /// its own data when the flag is set.
    /// </param>
    /// <returns>A task that completes when the page has reacted to the restored state.</returns>
    protected virtual Task OnRestoredStateAppliedAsync(bool needsReload) => Task.CompletedTask;

    /// <summary>
    /// Releases what the first-render setup created after the page was already disposed (M236):
    /// the scroll module, its DotNetObjectReference and the window scroll listener it registered,
    /// and the viewport subscription. Each field is taken before it is released, so a second
    /// call (or DisposeAsync) finds nothing left to release.
    /// </summary>
    private async Task ReleaseLateFirstRenderSetupAsync()
    {
        await ReleaseScrollTrackingAsync();

        try
        {
            await BrowserViewportService.UnsubscribeAsync(this);
        }
#pragma warning disable CA1031 // Best-effort: JS interop may fail during teardown
        catch
#pragma warning restore CA1031
        {
            // Best-effort, as in DisposeAsync: JS interop may fail during teardown.
        }
    }

    private async Task ReleaseScrollTrackingAsync()
    {
        var module = _scrollModule;
        var dotNetRef = _dotNetRef;
        _scrollModule = null;
        _dotNetRef = null;

        try
        {
            if (module is not null)
            {
                await module.InvokeVoidAsync("disableScrollTracking", _scrollTrackerId);
                await module.DisposeAsync();
            }
        }
        catch (JSDisconnectedException)
        {
            // Circuit already torn down: nothing to clean up.
        }
        catch (JSException)
        {
            // Best-effort: ignore shutdown-time JS interop races.
        }
        finally
        {
            dotNetRef?.Dispose();
        }
    }

    /// <summary>
    /// The element whose <c>scrollTop</c> is tracked and restored: the grid's own scroll viewport when
    /// virtualization is on (the document itself does not scroll then, because the grid is height-bound),
    /// otherwise <see langword="null"/> for the document scroller.
    /// </summary>
    private string? ScrollContainerSelector => VirtualizeGrid ? VirtualizedScrollContainerSelector : null;

    /// <summary>
    /// Invoked from JS by the debounced scroll listener whenever the user scrolls.
    /// Updates only the scroll position in the state service, preserving page/pageSize/filters.
    /// </summary>
    [JSInvokable]
    public void OnScrollPositionChanged(double scrollTop) =>
        ListPageStateService.UpdateScrollPosition(GetRoutePath(), scrollTop);

    /// <summary>
    /// Re-restores the grid's <c>CurrentPage</c> from <see cref="_savedPage"/> after the
    /// <c>RowsPerPage</c> parameter setter has fired and clobbered it to 0 as a side effect.
    /// Setting <c>CurrentPage</c> from outside the component is normally flagged by the Blazor
    /// analyzer (BL0005), but it is the only mechanism MudDataGrid v9 exposes for programmatically
    /// navigating to an arbitrary page.
    /// <para>
    /// The setter starts a load only once the grid's FIRST load has completed (MudDataGrid sets its
    /// first-rendered flag after that load). A page whose first load is still running here (one that
    /// awaits lookups in <see cref="OnBeforeFetchAsync"/>, or a slow network) got the restored pager
    /// over the first page's rows, and that load saved <c>p=0</c> over the URL (Run 17 O-85). So the
    /// caller reloads whenever this moved the page; the reload cancels the stale first load.
    /// </para>
    /// <para>
    /// Only while the restored page is still pending: once a paged load took it (the grid's first load
    /// fetched it and put the pager on it), the grid's page is the user's, and a page the user moved to
    /// during the restore window is kept (Store Run 5 R6c).
    /// </para>
    /// </summary>
    /// <returns><see langword="true"/> when the grid's page was moved, so the caller reloads it.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "BL0005:Component parameter should not be set outside of its component", Justification = "MudDataGrid v9 exposes no public method to set CurrentPage to an arbitrary index; the property setter is the documented mechanism.")]
    private bool RestoreCurrentPageAfterRowsPerPageReset()
    {
        if (_restoredPagePending && _savedPage > 0 && GridRef is { } grid && grid.CurrentPage != _savedPage)
        {
            grid.CurrentPage = _savedPage;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The 0-based page a paged load fetches and saves. While a restored page is not yet on the grid
    /// (<see cref="_restoredPagePending"/>) and the grid still reports page 0, that is the restored page:
    /// a cold deep link's first load starts before the first-render setup restores the pager (two JS
    /// interop round trips later), and on a slow network it otherwise rendered page-1 rows under the
    /// restored pager and saved the URL without <c>p</c> for seconds (Store Run 5 D8). Read when the
    /// load starts, so a restore that completes during the load cannot change what it asked for.
    /// <para>
    /// The first paged load takes the pending restore: it is the grid's own load, which runs before the
    /// pager can be used, and it puts the restored page on the pager with its rows. Any later load is a
    /// page the grid (the user) asked for, so a "first page" chosen while the first-render setup is still
    /// waiting on interop wins over the restore (Store Run 5 R6c).
    /// </para>
    /// </summary>
    /// <param name="gridPage">The page the grid's state carries.</param>
    /// <returns>The page to fetch and save.</returns>
    private int ResolvePage(int gridPage)
    {
        var page = _restoredPagePending && gridPage == 0 && _savedPage > 0 ? _savedPage : gridPage;
        _restoredPagePending = false;
        return page;
    }

    private static bool HasListPageState(ListPageState state) =>
        state.Page > 0 || state.PageSize > 0 || state.MobilePage > 1
        || !string.IsNullOrEmpty(state.SortColumn) || state.Filters.Count > 0 || state.ColumnFilters.Count > 0;

    private void ApplyRestoredState(ListPageState state)
    {
        _savedPage = state.Page;
        _restoredPagePending = state.Page > 0;
        _savedPageSize = state.PageSize;
        CurrentPageState = state.Page;
        if (state.PageSize > 0)
        {
            RowsPerPageState = state.PageSize;
        }

        MobileCurrentPage = state.MobilePage;
        RestoreSort(state);
        RestoreColumnFilters(state);
        DenseGrid = state.DenseGrid;
        RestoreFilters(state.Filters);
    }

    /// <summary>
    /// Restores the grid's <c>RowsPerPage</c> and <c>CurrentPage</c> from saved state,
    /// then optionally triggers a reload when sessionStorage provided state that was not
    /// available during <c>OnInitialized</c>.
    /// </summary>
    private async Task RestoreGridStateAsync(bool needsReload)
    {
        // Single entry point for the pager-restore machinery, so opting into virtualization skips it
        // in ONE place instead of guarding each step: a virtualized grid renders no pager, so
        // RowsPerPage and CurrentPage carry no meaning there. A session-driven reload is still needed
        // (sort/filters were restored after the first fetch returned defaults).
        if (VirtualizeGrid)
        {
            _restoredPagePending = false;
            await ApplyRestoredSortOrReloadAsync(needsReload);
            return;
        }

        // SAFETY NET: even though we pass RowsPerPage as a parameter (so the pager init sees
        // the saved size), MudDataGrid v9's parameter setter is one-shot and queues an
        // InvokeAsync that may not propagate the value to _rowsPerPage in time for the first
        // fetch on every render path. If the grid's actual RowsPerPage doesn't match what we
        // restored, force it now via the public method with resetPage: false (to preserve
        // CurrentPage). The early-return guard inside SetRowsPerPageAsync makes this a no-op
        // when the parameter approach already worked.
        if (_savedPageSize > 0 && GridRef is { } sizeGrid && sizeGrid.RowsPerPage != _savedPageSize)
        {
            await sizeGrid.SetRowsPerPageAsync(_savedPageSize, resetPage: false);
        }

        // The buggy RowsPerPage parameter setter in MudDataGrid v9 (it always uses
        // resetPage: true) clobbers CurrentPage to 0 as a side effect when CurrentPage was
        // non-zero. We re-restore CurrentPage here using the cached _savedPage so
        // page-number restoration still works alongside rows-per-page restoration. Moving the page
        // reloads: the setter does not while the grid's first load is still running.
        needsReload |= RestoreCurrentPageAfterRowsPerPageReset();

        // The restored page is on the grid now (or there is no grid to put it on), so every later load
        // asks for the grid's own page again.
        _restoredPagePending = false;

        // A URL or saved sort the grid's default column sort shadowed: put it on the header. Then reload
        // when the restored page or a session restore changed what the grid's first load asked for.
        await ApplyRestoredSortOrReloadAsync(needsReload);
    }

    /// <summary>Applies a pending restored sort to the grid, then reloads it when <paramref name="needsReload"/> asks.</summary>
    /// <param name="needsReload">Whether restored state changed after the grid's first fetch.</param>
    /// <remarks>
    /// Applying the sort does not stand in for the reload: MudDataGrid's <c>SetSortAsync</c>, like its
    /// <c>CurrentPage</c> setter, loads only once the grid's first load has completed, and this runs
    /// while that load is often still in flight. Counting the sort as the reload left a restored page
    /// unloaded whenever the URL also carried a sort (Run 17 O-85). The in-flight load already sends the
    /// restored sort (see <c>ResolveSortParameters</c>), so a sort alone needs no reload.
    /// </remarks>
    private async Task ApplyRestoredSortOrReloadAsync(bool needsReload)
    {
        if (GridRef is not { } grid)
        {
            return;
        }

        // The in-flight first load already sends the restored column filters (ResolveColumnFilters),
        // so putting them on the grid needs no reload of its own.
        ApplyRestoredColumnFiltersToGrid(grid);
        await ApplyRestoredSortToGridAsync(grid);
        if (needsReload)
        {
            await grid.ReloadServerData();
        }
    }

    /// <summary>Takes the sort restored from the URL or saved state and marks it pending for the grid.</summary>
    /// <param name="state">The restored list state.</param>
    private void RestoreSort(ListPageState state)
    {
        _savedSortColumn = state.SortColumn;
        _savedSortDescending = state.SortDescending;
        _restoredSortPending = !string.IsNullOrEmpty(state.SortColumn);
        _shadowedGridSort = null;
    }

    /// <summary>
    /// Puts a pending restored sort on <paramref name="grid"/> so the header shows it and later
    /// fetches read it from the grid. Every list page seeds a default column sort, so without this a
    /// shared <c>?s=Name&amp;sd=desc</c> link was rewritten to the default on first load.
    /// </summary>
    /// <param name="grid">The rendered grid.</param>
    /// <returns><see langword="true"/> when the sort was applied, which reloads the grid's server data.</returns>
    private async Task<bool> ApplyRestoredSortToGridAsync(MudDataGrid<TDto> grid)
    {
        if (!_restoredSortPending)
        {
            return false;
        }

        _restoredSortPending = false;
        if (FindSortableColumn(grid, _savedSortColumn) is not { PropertyName: { } field } column)
        {
            // A column the grid does not render (a stale or hand-edited ?s=) is forgotten, so the
            // no-SortDefinition fallback in ResolveSortParameters never sends it to the API (a 400).
            _savedSortColumn = null;
            _savedSortDescending = false;
            return false;
        }

        var current = grid.SortDefinitions.Values.FirstOrDefault();
        if (current is not null
            && string.Equals(current.SortBy, _savedSortColumn, StringComparison.Ordinal)
            && current.Descending == _savedSortDescending)
        {
            return false;
        }

        // The grid sorts on the server, so the local sort function is never invoked.
        await grid.SetSortAsync(
            field,
            _savedSortDescending ? SortDirection.Descending : SortDirection.Ascending,
            column.SortBy ?? (static _ => null),
            column.Comparer);
        return true;
    }

    private static Column<TDto>? FindSortableColumn(MudDataGrid<TDto> grid, string? propertyName) =>
        string.IsNullOrEmpty(propertyName)
            ? null
            : grid.RenderedColumns.FirstOrDefault(c => string.Equals(c.PropertyName, propertyName, StringComparison.Ordinal));

    /// <summary>
    /// Extracts filters and sort from <paramref name="state"/>, manages the <see cref="CancellationTokenSource"/>,
    /// calls <paramref name="fetchAsync"/> with the extracted parameters, and handles errors uniformly.
    /// </summary>
    /// <param name="state">Grid state provided by MudDataGrid.</param>
    /// <param name="fetchAsync">
    /// Delegate that performs the actual data fetch. Receives: filters, pageNumber, pageSize,
    /// sortColumn, sortDirection, cancellationToken.
    /// </param>
    /// <param name="additionalFilters">
    /// Optional action to inject extra filters (e.g., search string, status dropdown) before the fetch.
    /// </param>
    /// <param name="showCancelSnackbar">Whether to show a snackbar on cancellation (admin pages do, public pages don't).</param>
    /// <remarks>
    /// The delegate's shape mirrors <c>IEntityService.GetPagedAsync</c> exactly, so a page still
    /// passes the method group. A failed <see cref="Result"/> is handled here the same way an
    /// exception used to be: the localized message goes to the toast, <see cref="LoadFailed"/>
    /// is set, and the grid renders zero rows.
    /// <para>
    /// Overlapping calls end on the NEWEST call's result: a call superseded by a later one returns
    /// that later call's rows and total, never its own empty cancelled page.
    /// </para>
    /// </remarks>
    protected Task<GridData<TDto>> LoadServerDataAsync(
        GridState<TDto> state,
        Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken, Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> fetchAsync,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null,
        bool showCancelSnackbar = true)
    {
        // Recorded as the newest load BEFORE anything yields: the call's own reset cancels the
        // previous load, whose continuation must already see this one as its successor.
        var load = LoadPagedAsync(state, fetchAsync, additionalFilters, showCancelSnackbar);
        _newestPagedLoad = load;
        return NewestPagedResultAsync(load);
    }

    /// <summary>
    /// Awaited by every loader of this base (<see cref="LoadServerDataAsync"/>,
    /// <see cref="LoadVirtualizedServerDataAsync"/>, <see cref="LoadMobileDataAsync"/>) and by every
    /// delegate <see cref="MobilePageFetcher"/> builds, before the filter bag is built. A page overrides
    /// it to wait for state its filter callback reads (for example a picker's options loading), so the
    /// wait lives in one place instead of at the top of each fetch method. The default does nothing.
    /// </summary>
    /// <param name="cancellationToken">The fetch's token: cancelled when the load is superseded, cancelled or the page is disposed.</param>
    /// <returns>A task that completes when the fetch may build its filters.</returns>
    /// <remarks>
    /// A throw inside a grid loader is reported like a throwing fetch (error toast,
    /// <see cref="LoadFailed"/>, zero rows); the persisted pre-render shortcut does not call it.
    /// </remarks>
    protected virtual Task OnBeforeFetchAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Turns the grid's fetch delegate plus its filter callback into the
    /// <see cref="MobileInfiniteScrollList{TItem}.FetchPageResult"/> delegate, so one fetch method and
    /// one filter callback serve both the grid and the phone list.
    /// </summary>
    /// <param name="fetchAsync">The same fetch delegate the page passes to <see cref="LoadServerDataAsync"/>.</param>
    /// <param name="additionalFilters">
    /// The page's filter callback, run on a fresh ordinal bag at each invocation (grid column filters are
    /// never included).
    /// </param>
    /// <param name="defaultSortColumn">The phone list's sort column; null or white space sends no sort.</param>
    /// <param name="defaultSortDirection">The sort direction: <c>"desc"</c> for descending, <c>"asc"</c> otherwise.</param>
    /// <param name="afterFetchAsync">
    /// An optional step run with the page's items and the delegate's token after a successful fetch (for
    /// example enriching the rows); it never runs on a failure.
    /// </param>
    /// <returns>
    /// A delegate taking the 1-based page, the page size and a token. It awaits
    /// <see cref="OnBeforeFetchAsync"/>, builds the bag, calls <paramref name="fetchAsync"/> and returns
    /// its <see cref="Result"/> unchanged: no toast and no page state change, because the list owns
    /// retry and error display. Exceptions propagate to the list.
    /// </returns>
    protected Func<int, int, CancellationToken, Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> MobilePageFetcher(
        Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken,
            Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> fetchAsync,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null,
        string? defaultSortColumn = null,
        SortDirection defaultSortDirection = SortDirection.Ascending,
        Func<IReadOnlyList<TDto>, CancellationToken, Task>? afterFetchAsync = null)
    {
        ArgumentNullException.ThrowIfNull(fetchAsync);

        string? sortColumn = null;
        string? sortDirection = null;
        if (!string.IsNullOrWhiteSpace(defaultSortColumn))
        {
            sortColumn = defaultSortColumn;
            sortDirection = defaultSortDirection == SortDirection.Descending ? "desc" : "asc";
        }

        return async (page, pageSize, cancellationToken) =>
        {
            await OnBeforeFetchAsync(cancellationToken);

            var filters = new Dictionary<string, (string Operator, string Value)>(StringComparer.Ordinal);
            additionalFilters?.Invoke(filters);

            var fetched = await fetchAsync(filters, page, pageSize, sortColumn, sortDirection, cancellationToken);
            if (afterFetchAsync is not null && fetched.TryGetValue(out var fetchedPage))
            {
                await afterFetchAsync(fetchedPage.Items, cancellationToken);
            }

            return fetched;
        };
    }

    /// <summary>One paged load: the cancellation reset, the pre-render shortcut, then the fetch.</summary>
    private async Task<GridData<TDto>> LoadPagedAsync(
        GridState<TDto> state,
        Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken, Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> fetchAsync,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters,
        bool showCancelSnackbar)
    {
        // Read before anything yields: the grid's state is a copy taken when this load started, so a
        // restore the first-render setup completes during the load must still reach this fetch.
        var restorePendingAtLoadStart = _restoredColumnFiltersPending;

        // The sort likewise resolves now: a page that awaits a lookup before fetching (an event scope)
        // otherwise reads the pending restored sort after the first-render setup has applied it to the
        // grid (clearing the flag), sends the default sort from this load's copy and writes it to the URL.
        var sortAtLoadStart = ResolveSortParameters(state.SortDefinitions);
        var pageIndex = ResolvePage(state.Page);
        var loadSource = await ResetCancellationTokenAsync();

        // Superseded while the previous load was being cancelled: the newer load owns the grid, and
        // NewestPagedResultAsync hands this call its result.
        if (!IsCurrentLoad(loadSource))
        {
            return EmptyGridData();
        }

        // Return SSR-persisted data on the first interactive call, avoiding a redundant
        // API round-trip that would be immediately canceled by the MudDataGrid pager init.
        if (_persistedGridData is not null)
        {
            var cached = _persistedGridData;
            _persistedGridData = null;
            _lastSuccessfulGridData = cached;

            // This call is now the latest load and it is already finished; a load it superseded
            // leaves the loading state to its successor (see RunFetchAsync).
            IsLoading = false;
            EmptyConfirmed = cached.TotalItems == 0;

            var (sc, sd) = sortAtLoadStart;
            var (_, savedColumnFilters) = ResolveColumnFilters(state.FilterDefinitions, restorePendingAtLoadStart);
            MovePagerToRows(state.Page, pageIndex, pageIndex);
            SaveCurrentState(pageIndex, state.PageSize, sc, string.Equals(sd, "desc", StringComparison.OrdinalIgnoreCase), savedColumnFilters);
            return cached;
        }

        return await FetchPagedAsync(loadSource, state, pageIndex, fetchAsync, additionalFilters, showCancelSnackbar, restorePendingAtLoadStart, sortAtLoadStart);
    }

    /// <summary>
    /// Awaits <paramref name="load"/>, then answers with the NEWEST paged load's result when a later
    /// <see cref="LoadServerDataAsync"/> call superseded it. MudDataGrid applies whichever
    /// <c>ServerData</c> call completes LAST, not the newest one, so a superseded load (its token
    /// cancelled by the newer call's reset) would otherwise hand back its own empty page and
    /// overwrite the newer rows. It waits for the newest load when that one is still in flight.
    /// </summary>
    /// <param name="load">The load this call started.</param>
    private async Task<GridData<TDto>> NewestPagedResultAsync(Task<GridData<TDto>> load)
    {
        var data = await load;
        while (_newestPagedLoad is { } newest && !ReferenceEquals(newest, load))
        {
            load = newest;
            data = await newest;
        }

        return data;
    }

    /// <summary>The paged fetch behind <see cref="LoadServerDataAsync"/>, run through <see cref="RunFetchAsync{TResult}"/>.</summary>
    /// <remarks>
    /// No extra token to link: the paged funnel has no per-request token of its own. The pre-render
    /// timeout still applies (RunFetchAsync builds the token through CreateFetchCts).
    /// </remarks>
    private Task<GridData<TDto>> FetchPagedAsync(
        CancellationTokenSource loadSource,
        GridState<TDto> state,
        int pageIndex,
        Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken, Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> fetchAsync,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters,
        bool showCancelSnackbar,
        bool restorePendingAtLoadStart,
        (string? SortColumn, string? SortDirection) sortAtLoadStart) =>
        RunFetchAsync(
            loadSource,
            async token =>
            {
                await OnBeforeFetchAsync(token);
                ThrowIfSuperseded(loadSource);

                var (columnFilters, savedColumnFilters) = ResolveColumnFilters(state.FilterDefinitions, restorePendingAtLoadStart);
                var filters = ExtractGridFilters(columnFilters);
                ApplyAdditionalFilters(filters, additionalFilters);

                var (sortColumn, sortDirection) = sortAtLoadStart;

                var (fetched, fetchedPage) = await FetchWithinRangeAsync(
                    loadSource,
                    fetchAsync,
                    filters,
                    pageIndex,
                    state.PageSize,
                    (sortColumn, sortDirection),
                    token);
                if (!fetched.TryGetValue(out var page))
                {
                    return FailedFetch(fetched, EmptyGridData);
                }

                MovePagerToRows(state.Page, pageIndex, fetchedPage);

                var gridData = new GridData<TDto> { Items = page.Items, TotalItems = page.TotalItems };
                _lastSuccessfulGridData = gridData;
                EmptyConfirmed = page.TotalItems == 0;
                SaveCurrentState(fetchedPage, state.PageSize, sortColumn, string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase), savedColumnFilters);
                return gridData;
            },
            onCancelled: EmptyGridData,
            onFailed: EmptyGridData,
            showCancelSnackbar,
            CancellationToken.None);

    /// <summary>
    /// Fetches <paramref name="pageIndex"/>, and when it comes back empty although the list is not (a
    /// hand-typed or stale <c>?p=</c> past the end, or rows deleted since), fetches the last page instead
    /// (Store Run 5 O4). Without that the grid showed no rows, a pager such as "1-2 of 2" and no
    /// empty-state text, because the total was not zero.
    /// </summary>
    /// <param name="loadSource">The load's cancellation source, checked after each fetch.</param>
    /// <param name="fetchAsync">The page's fetch delegate.</param>
    /// <param name="filters">The filters to send.</param>
    /// <param name="pageIndex">The 0-based page asked for.</param>
    /// <param name="pageSize">The page size.</param>
    /// <param name="sort">The sort column and direction to send.</param>
    /// <param name="token">The load's token.</param>
    /// <returns>The fetch result and the 0-based page it holds.</returns>
    private async Task<(Result<(IReadOnlyList<TDto> Items, int TotalItems)> Fetched, int PageIndex)> FetchWithinRangeAsync(
        CancellationTokenSource loadSource,
        Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken, Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> fetchAsync,
        Dictionary<string, (string Operator, string Value)> filters,
        int pageIndex,
        int pageSize,
        (string? Column, string? Direction) sort,
        CancellationToken token)
    {
        var fetched = await fetchAsync(filters, pageIndex + 1, pageSize, sort.Column, sort.Direction, token);
        ThrowIfSuperseded(loadSource);

        if (pageIndex == 0
            || pageSize <= 0
            || !fetched.TryGetValue(out var page)
            || page.Items.Count > 0
            || page.TotalItems <= 0)
        {
            return (fetched, pageIndex);
        }

        var lastPage = (page.TotalItems - 1) / pageSize;
        if (lastPage >= pageIndex)
        {
            return (fetched, pageIndex);
        }

        var clamped = await fetchAsync(filters, lastPage + 1, pageSize, sort.Column, sort.Direction, token);
        ThrowIfSuperseded(loadSource);
        return (clamped, lastPage);
    }

    /// <summary>
    /// Puts the pager on the page whose rows a load is about to hand the grid, when that is not the page
    /// the grid asked for: a deep link's restored page (Store Run 5 D8) or a page clamped to the last one
    /// (O4). Done before the rows are returned, so no render shows them under the range of the page the
    /// grid asked for: a restored "?p=1&amp;ps=5" read "1-5 of N" over the page-2 rows until the
    /// first-render restore moved the pager (Store Run 5 R4).
    /// </summary>
    /// <param name="gridPage">The 0-based page the grid's state carried when the load started.</param>
    /// <param name="requestedPage">The 0-based page the load asked for (see <see cref="ResolvePage"/>).</param>
    /// <param name="rowsPage">The 0-based page the returned rows belong to.</param>
    private void MovePagerToRows(int gridPage, int requestedPage, int rowsPage)
    {
        if (rowsPage != gridPage || rowsPage != requestedPage)
        {
            MovePagerTo(rowsPage);
        }
    }

    /// <summary>
    /// Puts the pager on <paramref name="pageIndex"/>: the bound page, the page a pending restore
    /// applies, and the rendered grid's own page (which reloads that page once the grid's first load is
    /// done, answering with the same rows).
    /// </summary>
    /// <param name="pageIndex">The 0-based page the fetch returned.</param>
    private void MovePagerTo(int pageIndex)
    {
        _savedPage = pageIndex;
        CurrentPageState = pageIndex;
        if (!VirtualizeGrid && GridRef is { } grid)
        {
            ApplyCurrentPageFromUrl(grid, pageIndex);
        }
    }

    /// <summary>
    /// The <c>VirtualizeServerData</c> counterpart of <see cref="LoadServerDataAsync"/>: it manages the
    /// <see cref="CancellationTokenSource"/>, loading/failure state and error toast identically, but maps
    /// the row window MudBlazor asks for (<c>[StartIndex, StartIndex + Count)</c>) onto the same
    /// page-based fetch delegate, so a page can switch to virtualization without a second API contract.
    /// </summary>
    /// <param name="state">Virtualized grid state provided by MudDataGrid.</param>
    /// <param name="fetchAsync">
    /// Delegate that performs the actual data fetch. Receives: filters, pageNumber, pageSize,
    /// sortColumn, sortDirection, cancellationToken. Called twice when the requested window straddles
    /// two pages (see <see cref="ComputeVirtualWindow"/>).
    /// </param>
    /// <param name="additionalFilters">
    /// Optional action to inject extra filters (e.g., search string, status dropdown) before the fetch.
    /// </param>
    /// <param name="cancellationToken">
    /// The token MudBlazor hands the <c>VirtualizeServerData</c> callback (it cancels a window that the
    /// user has already scrolled past). Forward it so a superseded fetch stops at the API boundary too;
    /// omitting it still works, because the base class supersedes its own previous fetch on every call.
    /// </param>
    /// <remarks>
    /// Cancellation is ALWAYS silent here, unlike the paged path: a virtualized grid supersedes its own
    /// in-flight fetch on every scroll burst, so a cancel toast would fire continuously during normal
    /// scrolling and say nothing the user needs to act on.
    /// </remarks>
    protected async Task<GridData<TDto>> LoadVirtualizedServerDataAsync(
        GridStateVirtualize<TDto> state,
        Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken, Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> fetchAsync,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(fetchAsync);

        // Read before anything yields, as in LoadPagedAsync: the state is a copy taken at load start.
        var restorePendingAtLoadStart = _restoredColumnFiltersPending;
        var loadSource = await ResetCancellationTokenAsync();
        if (!IsCurrentLoad(loadSource))
        {
            return EmptyGridData();
        }

        // Cancellation is deliberately silent here: see the remarks above.
        return await RunFetchAsync(
            loadSource,
            async token =>
            {
                await OnBeforeFetchAsync(token);
                ThrowIfSuperseded(loadSource);

                var (columnFilters, savedColumnFilters) = ResolveColumnFilters(state.FilterDefinitions, restorePendingAtLoadStart);
                var filters = ExtractGridFilters(columnFilters);
                ApplyAdditionalFilters(filters, additionalFilters);

                var (sortColumn, sortDirection) = ResolveSortParameters(state.SortDefinitions);
                var window = ComputeVirtualWindow(state.StartIndex, state.Count);

                var fetched = await fetchAsync(filters, window.FirstPage, window.PageSize, sortColumn, sortDirection, token);
                ThrowIfSuperseded(loadSource);
                if (!fetched.TryGetValue(out var page))
                {
                    return FailedFetch(fetched, EmptyGridData);
                }

                var items = page.Items;
                if (window.NeedsSecondPage)
                {
                    var continued = await fetchAsync(filters, window.FirstPage + 1, window.PageSize, sortColumn, sortDirection, token);
                    ThrowIfSuperseded(loadSource);
                    if (!continued.TryGetValue(out var nextPage))
                    {
                        return FailedFetch(continued, EmptyGridData);
                    }

                    items = [.. items, .. nextPage.Items];
                }

                // Trim to exactly the requested window; the tail of the data set legitimately yields fewer.
                var slice = items.Skip(window.Offset).Take(Math.Max(state.Count, 0)).ToList();
                EmptyConfirmed = page.TotalItems == 0;
                SaveCurrentState(0, 0, sortColumn, string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase), savedColumnFilters);
                return new GridData<TDto> { Items = slice, TotalItems = page.TotalItems };
            },
            onCancelled: EmptyGridData,
            onFailed: EmptyGridData,
            showCancelSnackbar: false,
            cancellationToken);
    }

    /// <summary>
    /// The one fetch pipeline behind the paged, virtualized and mobile loaders. It raises
    /// <see cref="IsLoading"/>, clears <see cref="LoadFailed"/>, builds the fetch token through
    /// <see cref="CreateFetchCts"/> (so the SSR pre-render timeout applies on every path), and runs
    /// <paramref name="fetchAsync"/> ENTIRELY inside the <see langword="try"/>: filter extraction and
    /// the caller's <c>additionalFilters</c> callback are arbitrary page code, and a throw from either
    /// must be reported through the toast rather than escape past the <see langword="finally"/> and
    /// strand <see cref="IsLoading"/> at <see langword="true"/> (a grid that spins forever).
    /// The caller resets the cancellation source first, because the paged path must still be able
    /// to return persisted pre-render data without toggling the loading state.
    /// <para>
    /// Only the LATEST load clears <see cref="IsLoading"/>. Every loader swaps in a fresh cancellation
    /// source before it gets here, so a load whose source is no longer the current one has been
    /// superseded; its <see langword="finally"/> leaves the flag alone, or the grid would drop its
    /// Cancel button and show the empty state while the newer load is still in flight. A user cancel
    /// (<see cref="CancelLoading"/>) cancels the current source without replacing it, so the latest
    /// load still ends the loading state.
    /// </para>
    /// <para>
    /// The load's source is the one its reset swapped in, passed here rather than re-read from
    /// <c>_cts</c>: the reset awaits the previous load's cancellation, and a newer load can swap its
    /// own source in during that await, which a re-read would then claim as this load's (U-20). The
    /// fetch bodies call <see cref="ThrowIfSuperseded"/> after every await, so a superseded load ends
    /// on the silent cancellation path without touching the rows, the failure flag or the empty state.
    /// </para>
    /// </summary>
    /// <typeparam name="TResult">What the loader returns to its caller.</typeparam>
    /// <param name="loadSource">The cancellation source this load's reset swapped in.</param>
    /// <param name="fetchAsync">The fetch body; receives the bounded token.</param>
    /// <param name="onCancelled">The result to return on cancellation (user, disposal or pre-render timeout).</param>
    /// <param name="onFailed">The result to return when the body throws; <see cref="LoadFailed"/> is set first.</param>
    /// <param name="showCancelSnackbar">Whether a cancellation raises the informational toast.</param>
    /// <param name="additionalToken">An extra token to link in; <see cref="CancellationToken.None"/> links nothing.</param>
    private async Task<TResult> RunFetchAsync<TResult>(
        CancellationTokenSource loadSource,
        Func<CancellationToken, Task<TResult>> fetchAsync,
        Func<TResult> onCancelled,
        Func<TResult> onFailed,
        bool showCancelSnackbar,
        CancellationToken additionalToken)
    {
        IsLoading = true;
        LoadFailed = false;
        EmptyConfirmed = false;
        StateHasChanged();

        try
        {
            using var fetchCts = CreateFetchCts(loadSource, additionalToken);
            return await fetchAsync(fetchCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Covers user/disposal cancellation, a superseded load and the pre-render timeout. Only a
            // cancel of the CURRENT load on a live component toasts: a superseded load lost its source
            // to the newer one (ResetCancellationTokenAsync swaps before it cancels), and a disposed
            // component has nobody to tell, so both end silently. A user cancel (CancelLoading)
            // cancels the current source without replacing it, so it still toasts. During pre-render
            // the toast is a no-op (separate render: no JS toast host), so no special-casing is needed.
            if (showCancelSnackbar && IsCurrentLoad(loadSource) && !_disposed)
            {
                Toast.Info(Localizer["Grid.Snackbar.LoadCancelled"]);
            }

            return onCancelled();
        }
#pragma warning disable CA1031 // A superseded load's failure describes a query nobody is showing any more
        catch (Exception) when (!IsCurrentLoad(loadSource))
#pragma warning restore CA1031
        {
            // A superseded load's failure describes a query nobody is showing any more.
            return onCancelled();
        }
#pragma warning disable CA1031 // Any load failure becomes a toast and the failed state, never a broken grid
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Toast.Error(ErrorMessages.LoadError(Title, ex));
            LoadFailed = true;
            return onFailed();
        }
        finally
        {
            if (IsCurrentLoad(loadSource))
            {
                IsLoading = false;
            }

            StateHasChanged();
        }
    }

    /// <summary>
    /// Reports a failed fetch <see cref="Result"/> the way <see cref="RunFetchAsync{TResult}"/> reports
    /// a thrown one: the localized message goes to the toast and <see cref="LoadFailed"/> is set.
    /// </summary>
    private TResult FailedFetch<TResult>(Result fetched, Func<TResult> onFailed)
    {
        fetched.NotifyOnFailure(Toast, Localizer);
        LoadFailed = true;
        return onFailed();
    }

    private static GridData<TDto> EmptyGridData() => new() { Items = [], TotalItems = 0 };

    /// <summary>
    /// Maps a virtualization row window onto the page-based fetch contract. The window's own size
    /// becomes the page size, so an aligned window (<paramref name="startIndex"/> a multiple of
    /// <paramref name="count"/>) is exactly one page and needs one fetch; an unaligned window spills
    /// into the following page, which is fetched too and concatenated before the caller slices
    /// <c>Offset</c> rows off the front.
    /// </summary>
    /// <param name="startIndex">Zero-based index of the first requested row.</param>
    /// <param name="count">Number of requested rows. Zero or less is clamped to a page size of 1.</param>
    /// <returns>
    /// The 1-based first page to fetch, the page size to fetch it with, how many leading rows of that
    /// page fall before the window, and whether the following page is needed as well.
    /// </returns>
    internal static (int FirstPage, int PageSize, int Offset, bool NeedsSecondPage) ComputeVirtualWindow(int startIndex, int count)
    {
        var pageSize = Math.Max(count, 1);
        var start = Math.Max(startIndex, 0);
        var offset = start % pageSize;

        var firstPage = start / pageSize + 1;

        return (firstPage, pageSize, offset, offset > 0);
    }

    /// <summary>
    /// Builds the cancellation token source for a <c>ServerData</c> fetch. Always linked to the active
    /// request token; during SSR pre-render (non-interactive) it additionally times out after
    /// <see cref="PrerenderFetchTimeoutMs"/> so a cold or unreachable backend cannot block prerendering
    /// (and therefore the page load) indefinitely. The caller owns disposal via a <see langword="using"/> statement.
    /// </summary>
    /// <param name="loadSource">The source of the load the fetch belongs to (see <see cref="RunFetchAsync{TResult}"/>).</param>
    /// <param name="additionalToken">
    /// An extra token to link in (the virtualized path forwards MudBlazor's own per-window token).
    /// <see cref="CancellationToken.None"/> links nothing extra.
    /// </param>
    private CancellationTokenSource CreateFetchCts(CancellationTokenSource loadSource, CancellationToken additionalToken)
    {
        var cts = additionalToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(loadSource.LifetimeToken(), additionalToken)
            : CancellationTokenSource.CreateLinkedTokenSource(loadSource.LifetimeToken());
        if (!RendererInfo.IsInteractive)
        {
            cts.CancelAfter(PrerenderFetchTimeoutMs);
        }

        return cts;
    }

    /// <summary>
    /// Loads a page of data for the mobile card view. Manages the CTS, loading state,
    /// and error handling identically to <see cref="LoadServerDataAsync"/>.
    /// </summary>
    protected async Task LoadMobileDataAsync(
        Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken, Task<Result<(IReadOnlyList<TDto> Items, int TotalItems)>>> fetchAsync,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null)
    {
        var loadSource = await ResetCancellationTokenAsync();
        if (!IsCurrentLoad(loadSource))
        {
            return;
        }

        // Cancellation (component disposal or user cancellation) keeps the cards already shown and
        // raises no toast. A failure of any kind, the additionalFilters callback included, sets
        // LoadFailed; on page 1 it also empties the cards, but on a later page (an infinite-scroll
        // append) it keeps the items, MobileTotalItems and MobileCurrentPage, so the inline error and
        // Retry render below what is already loaded and Retry re-requests the same page.
        Func<bool> onFailed = MobileCurrentPage > 1 ? static () => false : ClearMobileItems;
        await RunFetchAsync(
            loadSource,
            async token =>
            {
                await OnBeforeFetchAsync(token);
                ThrowIfSuperseded(loadSource);

                var filters = new Dictionary<string, (string Operator, string Value)>();
                additionalFilters?.Invoke(filters);

                var fetched = await fetchAsync(filters, MobileCurrentPage, MobilePageSize, null, null, token);
                ThrowIfSuperseded(loadSource);
                if (!fetched.TryGetValue(out var page))
                {
                    return FailedFetch(fetched, onFailed);
                }

                MobileItems = page.Items;
                MobileTotalItems = page.TotalItems;
                EmptyConfirmed = page.TotalItems == 0;

                // The card list has no pager of its own to persist (MobilePageSize is never restored
                // from state), so the desktop grid's page and RowsPerPage are carried over unchanged:
                // a user who set 50 rows and then narrowed the viewport comes back to 50, and the URL
                // keeps its ps= parameter. Writing 0 here would restore nothing (the restore guards
                // skip a saved size of 0) and strip ps= from the address bar.
                SaveCurrentState(null, null, _savedSortColumn, _savedSortDescending);
                return true;
            },
            onCancelled: static () => false,
            onFailed: onFailed,
            showCancelSnackbar: false,
            CancellationToken.None);
    }

    private bool ClearMobileItems()
    {
        MobileItems = [];
        MobileTotalItems = 0;
        return false;
    }

    /// <summary>
    /// Starts a load: swaps in a fresh source and cancels the previous load's. Returns the source it
    /// swapped in, which identifies the load from then on (see <see cref="IsCurrentLoad"/>).
    /// </summary>
    private async Task<CancellationTokenSource> ResetCancellationTokenAsync()
    {
        // Swap in a fresh source FIRST so the caller always has a valid (non-disposed) token, then
        // tear down the previous one. A debounced grid reload (e.g. a search-box blur) can fire
        // AFTER the component disposed its CTS; cancelling an already-disposed source throws
        // ObjectDisposedException, which would surface as an unhandled render exception and trip the
        // blazor-error-ui banner. Tolerate that race instead.
        var previous = _cts;
        var current = new CancellationTokenSource();
        _cts = current;

        if (previous is not null)
        {
            try
            {
                await previous.CancelAsync();
                previous.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Component was disposed mid-flight; the previous source is already gone.
            }
        }

        // The swap above, not a re-read of _cts after the await: a newer load may have swapped its
        // own source in while the previous one was being cancelled.
        return current;
    }

    /// <summary>
    /// True while <paramref name="loadSource"/> is still the newest load's source. A newer
    /// <see cref="ResetCancellationTokenAsync"/> replaces it; a user cancel and disposal do not, so
    /// those still end through the current load.
    /// </summary>
    private bool IsCurrentLoad(CancellationTokenSource loadSource) => ReferenceEquals(loadSource, _cts);

    /// <summary>
    /// Ends a superseded load on <see cref="RunFetchAsync{TResult}"/>'s silent cancellation path.
    /// Called after every await of a fetch body, before it applies anything, so the newest load
    /// always owns the rows, the failure flag and the empty state (U-20).
    /// </summary>
    private void ThrowIfSuperseded(CancellationTokenSource loadSource)
    {
        if (!IsCurrentLoad(loadSource))
        {
            throw new OperationCanceledException("Superseded by a newer load.");
        }
    }

    /// <summary>
    /// Flattens the grid's filter definitions into the one-filter-per-column shape the fetch
    /// delegate takes. MudDataGrid lets the user add several filter rows on the SAME column, which
    /// a dictionary cannot carry, so one row per column is taken by <see cref="EffectiveColumnFilters"/>,
    /// the same rule the saved URL state uses.
    /// </summary>
    /// <remarks>
    /// Takes the definition collection rather than the state object so the paged
    /// (<see cref="GridState{T}"/>) and virtualized (<see cref="GridStateVirtualize{T}"/>) funnels
    /// share one implementation; MudBlazor v9 exposes the same definition types on both.
    /// </remarks>
    private static Dictionary<string, (string Operator, string Value)> ExtractGridFilters(
        IEnumerable<IFilterDefinition<TDto>>? filterDefinitions) =>
        EffectiveColumnFilters(filterDefinitions).ToDictionary(
            f => f.Column!.PropertyName!,
            f => (f.Operator!, f.Value?.ToString() ?? string.Empty),
            StringComparer.Ordinal);

    /// <summary>
    /// The one-filter-per-column rule the fetch and the saved state (URL <c>c:</c> keys) share: a row
    /// with no column or no operator yet is ignored, and of the remaining rows on a column the newest
    /// wins. Ignoring the incomplete rows matters: a second row the user just added on a filtered
    /// column has no operator, and taking it as the newest row sent no filter while the URL kept the
    /// first row (Run 18 O-39).
    /// </summary>
    /// <param name="filterDefinitions">The grid's filter definitions, in the order the grid holds them.</param>
    /// <returns>At most one definition per column, each with a column property name and an operator.</returns>
    private static IEnumerable<IFilterDefinition<TDto>> EffectiveColumnFilters(
        IEnumerable<IFilterDefinition<TDto>>? filterDefinitions) =>
        (filterDefinitions ?? [])
            .Where(f => !string.IsNullOrWhiteSpace(f.Column?.PropertyName) && !string.IsNullOrWhiteSpace(f.Operator))
            .GroupBy(f => f.Column!.PropertyName!, StringComparer.Ordinal)
            .Select(g => g.Last());

    /// <summary>
    /// Runs the page's <c>additionalFilters</c> callback (search box, status dropdown) over the grid's
    /// own filters without letting it overwrite them. Pages inject the search term under a column's
    /// own key (<c>filters["Name"] = ("contains", search)</c>); when the grid already filters that
    /// column, the column keeps its key and the injected filter moves to the aliased key
    /// <see cref="QueryFilterKeys.Alias"/> builds (<c>Name~search</c>), which the server resolves to
    /// the same property and ANDs. Every other edit the callback makes (a new key, a removal, a
    /// rewrite to the same value) stands as it did.
    /// </summary>
    /// <param name="filters">The grid's filters, which the callback edits in place.</param>
    /// <param name="additionalFilters">The page's callback, when it has one.</param>
    private static void ApplyAdditionalFilters(
        Dictionary<string, (string Operator, string Value)> filters,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters)
    {
        if (additionalFilters is null)
        {
            return;
        }

        var gridFilters = filters.ToList();
        additionalFilters(filters);

        foreach (var (key, gridFilter) in gridFilters)
        {
            if (!filters.TryGetValue(key, out var injected) || injected == gridFilter)
            {
                continue;
            }

            filters[key] = gridFilter;
            filters[QueryFilterKeys.Alias(key, QueryFilterKeys.SearchTag)] = injected;
        }
    }

    private static (string? SortColumn, string? SortDirection) ExtractSortParameters(
        IEnumerable<SortDefinition<TDto>>? sortDefinitions)
    {
        var sort = sortDefinitions?.FirstOrDefault();
        return (sort?.SortBy, sort?.Descending == true ? "desc" : "asc");
    }

    /// <summary>
    /// The grid's own sort, with a first-fetch override: while a sort restored from the query string
    /// or saved state is still pending (the grid shows its default column sort until the first-render
    /// setup applies it), and whenever MudDataGrid has no SortDefinition yet, the restored sort is used
    /// instead, so the data lands sorted from the very first request.
    /// </summary>
    private (string? SortColumn, string? SortDirection) ResolveSortParameters(
        IEnumerable<SortDefinition<TDto>>? sortDefinitions)
    {
        var (sortColumn, sortDirection) = ExtractSortParameters(sortDefinitions);

        // A restored column the rendered grid does not have (a stale or hand-edited link) never
        // overrides the grid's sort. The override lasts only while the grid still shows the sort it
        // had when the override began: once that moves (the restored sort was applied, or the user
        // sorted a column) the grid's own sort is authoritative again.
        if (_restoredSortPending
            && GridRef is { } grid
            && FindSortableColumn(grid, _savedSortColumn) is not null)
        {
            _shadowedGridSort ??= (sortColumn, sortDirection);
            if (_shadowedGridSort == (sortColumn, sortDirection))
            {
                return (_savedSortColumn, _savedSortDescending ? "desc" : "asc");
            }

            _restoredSortPending = false;
        }

        if (string.IsNullOrEmpty(sortColumn) && IsSavedSortColumnUsable())
        {
            sortColumn = _savedSortColumn;
            sortDirection = _savedSortDescending ? "desc" : "asc";
        }

        return (sortColumn, sortDirection);
    }

    /// <summary>
    /// Whether the restored sort column may stand in when the grid has no SortDefinition: it must be
    /// set and, once a grid is rendered, name one of its columns, so a stale or hand-edited
    /// <c>?s=</c> never reaches the API. With no grid rendered yet (the mobile card view) the
    /// restored column is used as before.
    /// </summary>
    private bool IsSavedSortColumnUsable() =>
        !string.IsNullOrEmpty(_savedSortColumn)
        && (GridRef is not { } grid || FindSortableColumn(grid, _savedSortColumn) is not null);

    /// <summary>
    /// Persists the list state for this route and mirrors it to the URL and sessionStorage.
    /// </summary>
    /// <param name="page">The grid page, or <see langword="null"/> to keep the pager state as it is.</param>
    /// <param name="pageSize">The grid RowsPerPage, or <see langword="null"/> to keep it as it is.</param>
    /// <param name="sortColumn">The sort column.</param>
    /// <param name="sortDescending">Whether the sort is descending.</param>
    /// <param name="columnFilters">
    /// The grid's column filters, or <see langword="null"/> to keep the saved ones (the phone card
    /// list and a filter-only save have no grid filters of their own).
    /// </param>
    private void SaveCurrentState(int? page, int? pageSize, string? sortColumn, bool sortDescending, IReadOnlyDictionary<string, ColumnFilterState>? columnFilters = null)
    {
        // Drop stale writes outright: a debounced/late save landing after navigation must
        // neither persist under a foreign route key nor mirror grid params onto that page's URL.
        if (!IsOwnRouteCurrent())
        {
            return;
        }

        var routePath = GetRoutePath();
        var existing = ListPageStateService.GetState(routePath);
        var filters = new Dictionary<string, string>();
        SaveFilters(filters);
        var (keptPage, keptPageSize) = ResolvePagerState(page, pageSize, existing);
        var state = new ListPageState
        {
            Page = keptPage,
            PageSize = keptPageSize,
            MobilePage = MobileCurrentPage,
            SortColumn = sortColumn,
            SortDescending = sortDescending,
            DenseGrid = DenseGrid,
            Filters = filters,
            ColumnFilters = columnFilters ?? existing?.ColumnFilters ?? _savedColumnFilters,
            ScrollPosition = existing?.ScrollPosition ?? 0,
        };
        ListPageStateService.SaveState(routePath, state);

        // Mirror to URL (replace current entry: filter changes must not pollute the back stack)
        // and to sessionStorage so the state survives circuit teardown / forceLoad navigations.
        _suppressNextLocationChanged = true;
        QueryStateService.ReplaceState(routePath, state);
        // Fire-and-forget the sessionStorage write: it tolerates SSR/JSDisconnected internally.
        // Skip during the deferred window so OnAfterRenderAsync can still hydrate the original
        // sessionStorage values before they are overwritten.
        if (!_deferSessionPersist)
        {
            _ = ListPageStateService.PersistToSessionAsync(routePath).AsTask();
        }
    }

    /// <summary>
    /// Saves the page's current filters (URL, in-memory state and sessionStorage), keeping the pager
    /// and sort as they are. The desktop grid and <see cref="LoadMobileDataAsync"/> save after every
    /// fetch; a <see cref="MobileInfiniteScrollList{TItem}"/> fetches through the page's own delegate
    /// and saves nothing, which <see cref="ReloadActiveLayoutAsync"/> covers by calling this first.
    /// </summary>
    protected void SaveFilterState() => SaveCurrentState(null, null, _savedSortColumn, _savedSortDescending);

    /// <summary>
    /// Reloads whichever layout is rendered, after a filter change or a delete. On a phone it saves
    /// the filters first and then resets the card list from page 1: the list's fetch saves nothing,
    /// so without the save a filter the user changed there was lost on leaving, and an older saved
    /// value came back on return. Otherwise it reloads <see cref="GridRef"/>, whose fetch saves.
    /// </summary>
    /// <param name="mobileList">The page's card list, or <see langword="null"/> while the grid is rendered.</param>
    /// <returns>A task that completes when the reload has run.</returns>
    protected Task ReloadActiveLayoutAsync(MobileInfiniteScrollList<TDto>? mobileList)
    {
        if (IsMobile && mobileList is not null)
        {
            SaveFilterState();
            return mobileList.ResetAsync();
        }

        return GridRef?.ReloadServerData() ?? Task.CompletedTask;
    }

    /// <summary>
    /// Flips the grid density (comfortable ↔ dense) and persists the choice (URL + in-memory +
    /// sessionStorage) so it survives navigation, refresh, and shareable links. Wire a toggle in the
    /// derived page's markup to call this; the bound <c>Dense="@DenseGrid"</c> re-renders the grid.
    /// </summary>
    protected void ToggleDensity()
    {
        DenseGrid = !DenseGrid;
        PersistDensity();
        StateHasChanged();
    }

    /// <summary>
    /// The pager values a save writes. Null keeps the pager state: the stored entry first, then the
    /// URL- or state-restored values, so a fresh circuit's first save from the card list keeps
    /// <c>?p=2&amp;ps=50</c> alive.
    /// </summary>
    private (int Page, int PageSize) ResolvePagerState(int? page, int? pageSize, ListPageState? existing) =>
        (page ?? existing?.Page ?? _savedPage, pageSize ?? existing?.PageSize ?? _savedPageSize);

    /// <summary>
    /// Writes the current <see cref="DenseGrid"/> value through to the saved <see cref="ListPageState"/>,
    /// the URL query string, and sessionStorage, preserving all other fields. Mirrors the persistence
    /// tail of <see cref="SaveCurrentState"/> but updates only the density, so a toggle made before the
    /// grid's first <c>ServerData</c> save is not lost.
    /// </summary>
    private void PersistDensity()
    {
        // Same stale-write guard as SaveCurrentState: never persist/mirror after navigating away.
        if (!IsOwnRouteCurrent())
        {
            return;
        }

        var routePath = GetRoutePath();
        var existing = ListPageStateService.GetState(routePath) ?? new ListPageState();
        var updated = existing with { DenseGrid = DenseGrid };
        ListPageStateService.SaveState(routePath, updated);

        _suppressNextLocationChanged = true;
        QueryStateService.ReplaceState(routePath, updated);

        if (!_deferSessionPersist)
        {
            _ = ListPageStateService.PersistToSessionAsync(routePath).AsTask();
        }
    }

    // The route pinned at OnInitialized; falls back to the live URI only before init.
    private string? _ownRoutePath;

    private string GetRoutePath() => _ownRoutePath ?? new Uri(NavigationManager.Uri).AbsolutePath;

    /// <summary>
    /// True when <paramref name="location"/> carries exactly the query the last save for this route
    /// wrote (<see cref="ListPageQueryStateService.BuildPath"/> of the stored state), so the grid
    /// already shows it.
    /// </summary>
    private bool IsEchoOfSavedState(string location)
    {
        var routePath = GetRoutePath();
        if (ListPageStateService.GetState(routePath) is not { } saved)
        {
            return false;
        }

        var current = new Uri(location, UriKind.Absolute);
        var written = new Uri(current, ListPageQueryStateService.BuildPath(routePath, saved));
        return string.Equals(current.Query, written.Query, StringComparison.Ordinal);
    }

    /// <summary>
    /// True while this list page's route is still the CURRENT location. Deferred grid-state
    /// writes must be dropped once the user navigated away (see <c>_ownRoutePath</c>), and once a
    /// <see cref="NavigateAway"/> is under way: on Blazor Server the URI moves only when the browser
    /// confirms the navigation, so until then it still names this route.
    /// </summary>
    private bool IsOwnRouteCurrent() =>
        !_navigatingAway
        && string.Equals(new Uri(NavigationManager.Uri).AbsolutePath, GetRoutePath(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Navigates away from this list page, and from then on the page neither reloads on a location
    /// change nor mirrors its state to the URL. A derived page that redirects in response to a
    /// same-route navigation (a signed-out reader following a link that needs sign-in, say) calls this
    /// instead of <see cref="NavigationManager.NavigateTo(string, bool, bool)"/>: on that same location
    /// change the base reloads the list and rewrites the URL with a replace navigation, which, landing
    /// after the redirect, cancelled it (A-23). Use it only for a target outside this page's route; the
    /// page stays inert until it is disposed.
    /// </summary>
    /// <param name="uri">The destination, relative to the base URI or absolute.</param>
    /// <param name="forceLoad">Whether to bypass client-side routing and load the target from the server.</param>
    /// <param name="replace">Whether to replace the current history entry instead of adding one.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1054:URI-like parameters should not be strings",
        Justification = "It forwards to NavigationManager.NavigateTo, whose uri is a string relative to the base URI; a System.Uri would only be turned back into one.")]
    protected void NavigateAway(string uri, bool forceLoad = false, bool replace = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(uri);

        _navigatingAway = true;
        NavigationManager.NavigateTo(uri, forceLoad, replace);
    }

    /// <summary>
    /// Called when the viewport switches to mobile or on first render in mobile mode.
    /// Override in derived pages to trigger <see cref="LoadMobileDataAsync"/>.
    /// </summary>
    protected virtual Task OnMobileDataRequestedAsync() => Task.CompletedTask;

    public void CancelLoading() => _cts?.Cancel();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        _persistenceSubscription?.Dispose();
        UnsubscribeLocationChanged();

        await ReleaseScrollTrackingAsync();

        try
        {
            await BrowserViewportService.UnsubscribeAsync(this);
        }
#pragma warning disable CA1031 // Best-effort: JS interop may fail during app shutdown
        catch
#pragma warning restore CA1031
        {
            // Best-effort: JS interop may fail during app shutdown
        }

        await (_cts?.CancelAsync() ?? Task.CompletedTask);
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            _persistenceSubscription?.Dispose();
            UnsubscribeLocationChanged();
            _cts?.Cancel();
            _cts?.Dispose();
        }

        _disposed = true;
    }

    private void UnsubscribeLocationChanged()
    {
        if (_locationHandlerRegistered)
        {
            NavigationManager.LocationChanged -= OnLocationChanged;
            _locationHandlerRegistered = false;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Serializable snapshot of grid data for <see cref="PersistentComponentState"/>
    /// transfer from server pre-render to interactive mode.
    /// </summary>
    private sealed record PersistedGridState(List<TDto> Items, int TotalItems);
}
