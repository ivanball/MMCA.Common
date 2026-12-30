using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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
        var sortDefinitions = AlignInitialSort(state.SortDefinitions);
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

                var (sortColumn, sortDirection) = ResolveSortParameters(sortDefinitions);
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
    /// <see cref="PrerenderFetchTimeoutMs"/>, a safeguard for a page that starts a load there (the grid
    /// itself fetches only once interactive), so a cold or unreachable backend cannot block prerendering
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

    public void CancelLoading() => _cts?.Cancel();
}
