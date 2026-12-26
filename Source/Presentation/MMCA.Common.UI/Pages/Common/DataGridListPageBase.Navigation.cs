using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using MMCA.Common.UI.Services;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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
        DenseGrid = urlState.DenseGrid;
        MobileCurrentPage = urlState.MobilePage;
        RestoreFiltersFromAddress(urlState);

        _ = InvokeAsync(async () =>
        {
            DropFiltersFromAddress();
            await ReloadActiveLayoutAfterNavigationAsync(urlState.Page);
            StateHasChanged();
        });
    }

    /// <summary>
    /// Reloads whichever layout is rendered after a same-route navigation restored new state. On a
    /// phone with a card list (<see cref="MobileListRef"/>) that list is the active layout, so it
    /// reloads the way a filter change does (<see cref="ReloadActiveLayoutAsync"/>: save, then reset
    /// from page 1); reloading only the grid left the phone on the cards of the old filters. Otherwise
    /// the grid takes the URL's page, column filters and sort and reloads, and a page without a card
    /// list reference reloads through <see cref="OnMobileDataRequestedAsync"/>: on a phone, and at any
    /// width when it renders no grid.
    /// </summary>
    /// <param name="urlPage">The 0-based page the URL carries.</param>
    private async Task ReloadActiveLayoutAfterNavigationAsync(int urlPage)
    {
        if (IsMobile && MobileListRef is { } mobileList)
        {
            await ReloadActiveLayoutAsync(mobileList);
            return;
        }

        var grid = GridRef;
        if (grid is not null)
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

        // A page with no grid shows its cards at every width.
        if (IsMobile || grid is null)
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

    private string GetRoutePath() => _ownRoutePath ?? new Uri(NavigationManager.Uri).AbsolutePath;

    /// <summary>
    /// True when <paramref name="location"/> carries exactly the query the last save for this route
    /// wrote (<see cref="ListPageQueryStateService.BuildPath"/> of the stored state, less what the page
    /// keeps out of the address), so the grid already shows it.
    /// </summary>
    private bool IsEchoOfSavedState(string location)
    {
        var routePath = GetRoutePath();
        if (ListPageStateService.GetState(routePath) is not { } saved)
        {
            return false;
        }

        var current = new Uri(location, UriKind.Absolute);
        var written = new Uri(current, ListPageQueryStateService.BuildPath(routePath, AddressState(saved)));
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
}
