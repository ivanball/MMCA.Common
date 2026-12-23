using MMCA.Common.UI.Components.Lists;
using MMCA.Common.UI.Services;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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
        QueryStateService.ReplaceState(routePath, AddressState(state));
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
        QueryStateService.ReplaceState(routePath, AddressState(updated));

        if (!_deferSessionPersist)
        {
            _ = ListPageStateService.PersistToSessionAsync(routePath).AsTask();
        }
    }
}
