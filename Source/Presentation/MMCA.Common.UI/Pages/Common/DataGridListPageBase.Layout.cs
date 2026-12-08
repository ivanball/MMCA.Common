using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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
    /// Called when the viewport switches to mobile or on first render in mobile mode.
    /// Override in derived pages to trigger <see cref="LoadMobileDataAsync"/>.
    /// </summary>
    protected virtual Task OnMobileDataRequestedAsync() => Task.CompletedTask;
}
