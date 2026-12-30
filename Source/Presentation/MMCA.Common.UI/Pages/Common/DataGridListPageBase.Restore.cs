using MMCA.Common.UI.Services;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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

        // The restored sort is somebody's choice, so a first load that has yet to start keeps it.
        _initialSortAlignedGrid = grid;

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
}
