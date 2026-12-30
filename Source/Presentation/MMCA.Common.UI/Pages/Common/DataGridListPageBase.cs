using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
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

    // Upper bound (ms) on a data fetch run while the renderer is not interactive. The grid itself never
    // fetches in a static prerender (see IsLoading), so this is a safeguard for a page that starts a load
    // there: under a cold or unreachable backend (e.g. CI cold-start) it caps how long prerender can
    // block before falling back to an empty grid that the first interactive ServerData call refills.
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

    // The grid that already has the sort direction it must open with (see AlignInitialSort).
    // The grid created on widening is a new one and gets its own correction.
    private MudDataGrid<TDto>? _initialSortAlignedGrid;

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
    /// Opt-in switch that keeps what the user filters by (the page's own filters, the search text among
    /// them, and the grid's column filters) out of the page address, for a list searched by personal data
    /// such as an email address. Page, page size, sort and density stay in the address. The filters live
    /// in the tab's saved state only, and a link that still carries them is honored once. Defaults to
    /// <see langword="false"/>: the address carries the filters, so a link to the list shares them.
    /// </summary>
    protected virtual bool KeepFiltersOutOfUrl => false;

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
        // Restore grid data a previous render pass persisted, so the first interactive
        // ServerData call returns immediately without a redundant API round-trip.
        // The static prerender itself persists nothing: the grid fetches from OnAfterRenderAsync,
        // which it never reaches, so there is data here only when a load completed before the
        // state was persisted.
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
        // while keeping the persist/restore path intact.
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
        // of the browser back button. A page that keeps its filters out of the URL takes them from
        // the saved state either way.
        var effectiveState = ResolveOpeningState(urlState, savedState);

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
        // overwritten by the first LoadServerDataAsync call. The same holds while only the filters
        // are missing, because the URL does not carry them on this page.
        _deferSessionPersist = savedState is null && (!urlHasState || _addressAwaitingFilters is not null);

        // Scroll position is not in the URL, so fall back to the in-memory snapshot.
        if (savedState is { ScrollPosition: > 0 })
        {
            _pendingScrollRestore = savedState.ScrollPosition;
        }

        NavigationManager.LocationChanged += OnLocationChanged;
        _locationHandlerRegistered = true;

        base.OnInitialized();
    }

    // The route pinned at OnInitialized; falls back to the live URI only before init.
    private string? _ownRoutePath;

    /// <summary>
    /// Serializable snapshot of grid data for <see cref="PersistentComponentState"/>
    /// transfer from server pre-render to interactive mode.
    /// </summary>
    private sealed record PersistedGridState(List<TDto> Items, int TotalItems);
}
