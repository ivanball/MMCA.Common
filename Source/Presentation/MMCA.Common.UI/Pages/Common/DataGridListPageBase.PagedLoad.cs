using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Components.Lists;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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
}
