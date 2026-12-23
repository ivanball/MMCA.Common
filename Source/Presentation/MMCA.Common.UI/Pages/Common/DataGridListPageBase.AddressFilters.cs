using MMCA.Common.UI.Services;

namespace MMCA.Common.UI.Pages.Common;

/// <content>
/// The page address of a list that opts in to <see cref="KeepFiltersOutOfUrl"/>: it carries page, page
/// size, sort and density, never a filter. The filters live in the tab's saved state, so a restore takes
/// them from there although the address carries the rest.
/// </content>
/// <remarks>
/// An address that does carry a filter is a link made elsewhere (or before the page opted in). It is
/// honored as it stands, replacing every saved filter, and then loses its filters
/// (<see cref="DropFiltersFromAddress"/>). A page that does not opt in never takes any of these paths.
/// </remarks>
public abstract partial class DataGridListPageBase<TDto>
{
    // The paging and sort a cold open took from the address, set while the filters that belong with them
    // are still to be read from sessionStorage.
    private ListPageState? _addressAwaitingFilters;

    /// <summary>The part of <paramref name="state"/> the page address may carry.</summary>
    private ListPageState AddressState(ListPageState state) =>
        KeepFiltersOutOfUrl ? WithFiltersOf(state, new ListPageState()) : state;

    private static ListPageState WithFiltersOf(ListPageState state, ListPageState filters) =>
        state with { Filters = filters.Filters, ColumnFilters = filters.ColumnFilters };

    private static bool CarriesFilters(ListPageState state) => state.Filters.Count > 0 || state.ColumnFilters.Count > 0;

    /// <summary>
    /// The state a page opens with. The address wins when it carries state (Back, a refresh, a shared
    /// link), otherwise the in-memory state of this circuit does. On an opted-in page an address without
    /// filters says nothing about them, so they come from the saved state: at once when it is in memory,
    /// otherwise after <c>sessionStorage</c> has answered.
    /// </summary>
    /// <param name="urlState">The state the address carries.</param>
    /// <param name="savedState">This route's in-memory state, or <see langword="null"/>.</param>
    private ListPageState ResolveOpeningState(ListPageState urlState, ListPageState? savedState)
    {
        if (!HasListPageState(urlState))
        {
            return savedState ?? urlState;
        }

        if (!KeepFiltersOutOfUrl || CarriesFilters(urlState))
        {
            return urlState;
        }

        if (savedState is not null)
        {
            return WithFiltersOf(urlState, savedState);
        }

        _addressAwaitingFilters = urlState;
        return urlState;
    }

    /// <summary>
    /// What the state read from <c>sessionStorage</c> restores: all of it when the address carried
    /// nothing, only its filters when the address carried the paging and sort. <see langword="null"/>
    /// when there is nothing to restore, so the first load stands.
    /// </summary>
    /// <param name="recovered">The state <c>sessionStorage</c> held, or <see langword="null"/>.</param>
    private ListPageState? ResolveLateRestore(ListPageState? recovered)
    {
        if (!_deferSessionPersist || recovered is null)
        {
            return null;
        }

        if (_addressAwaitingFilters is not { } address)
        {
            return HasListPageState(recovered) ? recovered : null;
        }

        return HoldsFilters(recovered)
            ? null
            : WithFiltersOf(address, recovered) with { ScrollPosition = recovered.ScrollPosition };
    }

    /// <summary>
    /// Whether the page already filters by exactly what <paramref name="recovered"/> holds. A page may
    /// save every filter it has, the unset ones too, so counting the saved entries would not tell.
    /// </summary>
    private bool HoldsFilters(ListPageState recovered)
    {
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        SaveFilters(current);
        return recovered.ColumnFilters.Count == 0
            && recovered.Filters.Count == current.Count
            && recovered.Filters.All(filter => current.TryGetValue(filter.Key, out var value) && value == filter.Value);
    }

    /// <summary>
    /// Takes the filters of a same-route navigation. On an opted-in page an address without filters
    /// leaves the page's filters as they are; any other address replaces them all.
    /// </summary>
    /// <param name="urlState">The state the new address carries.</param>
    private void RestoreFiltersFromAddress(ListPageState urlState)
    {
        if (KeepFiltersOutOfUrl && !CarriesFilters(urlState))
        {
            return;
        }

        RestoreColumnFilters(urlState);
        RestoreFilters(urlState.Filters);
    }

    /// <summary>
    /// Once an opted-in page has taken the filters of a link, moves them from the address to the saved
    /// state. It does not wait for the load, because a phone's card list saves nothing when it loads and
    /// a load that fails saves nothing either. While the address still carries them nothing was saved
    /// since the link was opened, so the restored values are the current ones.
    /// </summary>
    private void DropFiltersFromAddress()
    {
        if (KeepFiltersOutOfUrl && CarriesFilters(QueryStateService.ReadCurrent()))
        {
            SaveCurrentState(_savedPage, _savedPageSize, _savedSortColumn, _savedSortDescending, _savedColumnFilters);
        }
    }
}
