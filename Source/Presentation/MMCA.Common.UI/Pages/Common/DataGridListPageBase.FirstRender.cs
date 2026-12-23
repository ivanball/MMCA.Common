using Microsoft.JSInterop;
using MMCA.Common.UI.Services;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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
        var recovered = await ListPageStateService.RecoverFromSessionAsync(routePath, keepExisting: KeepFiltersOutOfUrl);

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
        DropFiltersFromAddress();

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
        var restored = ResolveLateRestore(recovered);

        if (restored is not null)
        {
            // Put the recovered entry back in case the first load's save replaced it, so the
            // sessionStorage persist below cannot write the unrestored state over it.
            ListPageStateService.SaveState(routePath, restored);
            ApplyRestoredState(restored);

            // A phone card list that rendered on the first notification fetched with the
            // filters from before this restore: start it over on the restored ones (the grid reloads
            // in RestoreGridStateAsync). The reset renders the list only, so the page renders too, to
            // show the restored filters in its own controls.
            if (IsMobile && MobileListRef is { } mobileList)
            {
                StateHasChanged();
                await mobileList.ResetAsync();
            }
            else if (IsMobile && KeepFiltersOutOfUrl)
            {
                // Every refresh of such a page restores its filters here, so a page that exposes no card
                // list still has to load again on them.
                StateHasChanged();
                await OnMobileDataRequestedAsync();
            }
        }

        if (_pendingScrollRestore is null && (recovered ?? ListPageStateService.GetState(routePath)) is { ScrollPosition: > 0 } scrolled)
        {
            _pendingScrollRestore = scrolled.ScrollPosition;
        }

        return restored is not null;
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
}
