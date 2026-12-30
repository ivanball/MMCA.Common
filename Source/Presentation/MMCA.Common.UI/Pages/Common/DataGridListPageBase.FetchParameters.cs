using MMCA.Common.Shared.Http;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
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
    /// Gives the first load of a grid the direction its default sort column declares, and puts that
    /// direction on the grid, so the header shows it too.
    /// </summary>
    /// <remarks>
    /// MudBlazor's header cell queues its <c>InitialDirection</c> on the dispatcher. A web host runs that
    /// at once; the MAUI dispatcher runs it later, and by then a second render has set the cell's
    /// direction parameter back to none, which the grid stores as ascending. A list that opens newest
    /// first then opened oldest first in the app. Only the first load is corrected, since nobody can click
    /// a header before it, and never once a restored sort is on the grid
    /// (<see cref="ApplyRestoredSortToGridAsync"/>).
    /// </remarks>
    /// <param name="sortDefinitions">The sort the grid handed this load, a copy of its own.</param>
    /// <returns>The sort this load must use.</returns>
    private IEnumerable<SortDefinition<TDto>> AlignInitialSort(IEnumerable<SortDefinition<TDto>> sortDefinitions)
    {
        if (GridRef is not { } grid || ReferenceEquals(grid, _initialSortAlignedGrid))
        {
            return sortDefinitions;
        }

        _initialSortAlignedGrid = grid;
        if (sortDefinitions.FirstOrDefault() is not { } sort
            || FindSortableColumn(grid, sort.SortBy) is not { InitialDirection: not SortDirection.None } column
            || sort.Descending == (column.InitialDirection == SortDirection.Descending))
        {
            return sortDefinitions;
        }

        var aligned = sort with { Descending = !sort.Descending };
        grid.SortDefinitions[sort.SortBy] = aligned;
        return [aligned, .. sortDefinitions.Skip(1)];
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
}
