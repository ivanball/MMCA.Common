using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Primitives;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.UI.Services;

/// <summary>
/// Encodes <see cref="ListPageState"/> into URL query strings and decodes them back.
/// Two-way binding between MudDataGrid list pages and the browser address bar so that
/// browser back/forward, refresh, and shareable links all restore filter, sort, and
/// pagination state deterministically.
/// </summary>
/// <remarks>
/// <para>Reserved query keys (kept short on purpose — these end up in shareable links):</para>
/// <list type="bullet">
///   <item><description><c>p</c> = 0-indexed desktop page</description></item>
///   <item><description><c>ps</c> = page size</description></item>
///   <item><description><c>mp</c> = 1-indexed mobile page</description></item>
///   <item><description><c>s</c> = sort column property name</description></item>
///   <item><description><c>sd</c> = sort direction (<c>desc</c> only — ascending is the default and omitted)</description></item>
///   <item><description><c>d</c> = dense grid density (<c>1</c> only — comfortable is the default and omitted)</description></item>
///   <item><description><c>q</c> = free-text search (extracted from <see cref="ListPageState.Filters"/> by convention)</description></item>
///   <item><description><c>f:&lt;name&gt;</c> = any other named filter</description></item>
///   <item><description><c>c:&lt;property&gt;</c> = a grid column filter, written <c>&lt;operator&gt;:&lt;value&gt;</c> (MudDataGrid operators never contain a colon)</description></item>
/// </list>
/// <para>Default values are omitted from the URL so pristine list pages have clean URLs.</para>
/// </remarks>
public sealed class ListPageQueryStateService(NavigationManager navigation)
{
    private const string PageKey = "p";
    private const string PageSizeKey = "ps";
    private const string MobilePageKey = "mp";
    private const string SortKey = "s";
    private const string SortDirKey = "sd";
    private const string DenseKey = "d";
    private const string SearchKey = "q";
    private const string FilterPrefix = "f:";
    private const string ColumnFilterPrefix = "c:";
    private const char ColumnFilterSeparator = ':';
    private const string SearchFilterName = "search";
    private const string DescendingMarker = "desc";
    private const string DenseMarker = "1";

    /// <summary>
    /// Largest page size a URL may ask for: <see cref="KeysetPageRequest.MaxPageSize"/>, the one
    /// framework page cap.
    /// </summary>
    private const int MaxPageSize = KeysetPageRequest.MaxPageSize;

    /// <summary>
    /// Reads list-page state from the current <see cref="NavigationManager.Uri"/>.
    /// </summary>
    public ListPageState ReadCurrent()
    {
        var absolute = navigation.ToAbsoluteUri(navigation.Uri);
        return ParseQueryString(absolute.Query);
    }

    /// <summary>
    /// Parses a raw query string (with or without a leading <c>?</c>) into a
    /// <see cref="ListPageState"/>. Pure helper exposed for unit testing without a
    /// <see cref="NavigationManager"/>.
    /// </summary>
    public static ListPageState ParseQueryString(string? queryString)
    {
        var parsed = QueryStringCodec.Parse(queryString);

        // Out-of-range values fall back to their defaults the way an unparsable one does: a hand-edited
        // or stale link with p=-3 or ps=5000 must not leave the list stuck on a failing fetch.
        var page = Math.Max(0, TryGetInt(parsed, PageKey, defaultValue: 0));
        var pageSize = ClampPageSize(TryGetInt(parsed, PageSizeKey, defaultValue: 0));
        var mobilePage = Math.Max(1, TryGetInt(parsed, MobilePageKey, defaultValue: 1));

        string? sortColumn = null;
        if (parsed.TryGetValue(SortKey, out var sortValues))
        {
            var sortValue = sortValues.ToString();
            if (!string.IsNullOrWhiteSpace(sortValue))
            {
                sortColumn = sortValue;
            }
        }

        var sortDescending = false;
        if (parsed.TryGetValue(SortDirKey, out var sortDirValues))
        {
            sortDescending = string.Equals(sortDirValues.ToString(), DescendingMarker, StringComparison.OrdinalIgnoreCase);
        }

        var denseGrid = false;
        if (parsed.TryGetValue(DenseKey, out var denseValues))
        {
            denseGrid = string.Equals(denseValues.ToString(), DenseMarker, StringComparison.Ordinal);
        }

        var (filters, columnFilters) = ParseFilters(parsed);

        return new ListPageState
        {
            Page = page,
            PageSize = pageSize,
            MobilePage = mobilePage,
            SortColumn = sortColumn,
            SortDescending = sortDescending,
            DenseGrid = denseGrid,
            Filters = filters,
            ColumnFilters = columnFilters,
        };
    }

    /// <summary>
    /// Builds a relative path string for the supplied <paramref name="basePath"/> with
    /// <paramref name="state"/> encoded as query parameters. Default values (page 0,
    /// mobile page 1, no sort, no filters) are omitted so pristine pages have clean URLs.
    /// </summary>
    public static string BuildPath(string basePath, ListPageState state)
    {
        ArgumentException.ThrowIfNullOrEmpty(basePath);
        ArgumentNullException.ThrowIfNull(state);

        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (state.Page > 0)
        {
            parameters[PageKey] = state.Page.ToString(CultureInfo.InvariantCulture);
        }

        if (state.PageSize > 0)
        {
            parameters[PageSizeKey] = state.PageSize.ToString(CultureInfo.InvariantCulture);
        }

        if (state.MobilePage > 1)
        {
            parameters[MobilePageKey] = state.MobilePage.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(state.SortColumn))
        {
            parameters[SortKey] = state.SortColumn;
            if (state.SortDescending)
            {
                parameters[SortDirKey] = DescendingMarker;
            }
        }

        if (state.DenseGrid)
        {
            parameters[DenseKey] = DenseMarker;
        }

        AddFilterParameters(parameters, state);

        return parameters.Count == 0
            ? basePath
            : QueryStringCodec.AddQueryString(basePath, parameters);
    }

    /// <summary>
    /// Replaces the current browser history entry with one whose URL reflects
    /// <paramref name="state"/>, anchored to the OWNING list page's
    /// <paramref name="basePath"/>. Uses <see cref="NavigationOptions.ReplaceHistoryEntry"/>
    /// so filter changes do not pollute the back stack.
    /// </summary>
    /// <remarks>
    /// The write is DROPPED when the current location's path no longer matches
    /// <paramref name="basePath"/>: a grid-state write is inherently deferred (debounced search,
    /// a late <c>ServerData</c> completion), so it can land after the user has already navigated
    /// away. Building from the then-current URI used to stamp grid params onto the NEXT page's
    /// URL and issue a spurious navigation that disposed it mid-load (E2E-diagnosed: a stale
    /// write navigated to <c>/inventory/create?ps=10</c>, and detail pages reached via a list
    /// row click had their first data fetch canceled ~66ms in, leaving them stuck on their
    /// loading state).
    /// </remarks>
    public void ReplaceState(string basePath, ListPageState state)
    {
        ArgumentException.ThrowIfNullOrEmpty(basePath);
        ArgumentNullException.ThrowIfNull(state);

        var currentPath = navigation.ToAbsoluteUri(navigation.Uri).AbsolutePath;
        var ownPath = navigation.ToAbsoluteUri(basePath).AbsolutePath;
        if (!string.Equals(currentPath, ownPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var target = BuildPath(basePath, state);
        navigation.NavigateTo(target, new NavigationOptions { ReplaceHistoryEntry = true });
    }

    /// <summary>Reads the search term, the <c>f:</c> named filters and the <c>c:</c> column filters.</summary>
    private static (Dictionary<string, string> Filters, Dictionary<string, ColumnFilterState> ColumnFilters) ParseFilters(
        Dictionary<string, StringValues> parsed)
    {
        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        var columnFilters = new Dictionary<string, ColumnFilterState>(StringComparer.Ordinal);
        foreach (var (key, valuesAcrossDuplicates) in parsed)
        {
            var value = valuesAcrossDuplicates.ToString();
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (string.Equals(key, SearchKey, StringComparison.Ordinal))
            {
                filters[SearchFilterName] = value;
            }
            else if (key.StartsWith(FilterPrefix, StringComparison.Ordinal) && key.Length > FilterPrefix.Length)
            {
                filters[key[FilterPrefix.Length..]] = value;
            }
            else if (key.StartsWith(ColumnFilterPrefix, StringComparison.Ordinal) && key.Length > ColumnFilterPrefix.Length
                && TryParseColumnFilter(value, out var columnFilter))
            {
                columnFilters[key[ColumnFilterPrefix.Length..]] = columnFilter;
            }
        }

        return (filters, columnFilters);
    }

    /// <summary>Writes the search term, the named filters and the column filters as query parameters.</summary>
    private static void AddFilterParameters(Dictionary<string, string?> parameters, ListPageState state)
    {
        foreach (var (name, value) in state.Filters)
        {
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (string.Equals(name, SearchFilterName, StringComparison.Ordinal))
            {
                parameters[SearchKey] = value;
            }
            else
            {
                parameters[FilterPrefix + name] = value;
            }
        }

        foreach (var (property, columnFilter) in state.ColumnFilters)
        {
            if (!string.IsNullOrEmpty(columnFilter.Operator))
            {
                parameters[ColumnFilterPrefix + property] = columnFilter.Operator + ColumnFilterSeparator + columnFilter.Value;
            }
        }
    }

    /// <summary>
    /// Splits a <c>c:</c> value at its first colon into operator and value. A value with no colon or
    /// no operator is a hand-edited link and is ignored; an empty value after the colon is an
    /// operator that takes none (<c>is empty</c>).
    /// </summary>
    private static bool TryParseColumnFilter(string raw, out ColumnFilterState columnFilter)
    {
        var separator = raw.IndexOf(ColumnFilterSeparator, StringComparison.Ordinal);
        if (separator <= 0)
        {
            columnFilter = null!;
            return false;
        }

        var value = raw[(separator + 1)..];
        columnFilter = new ColumnFilterState(raw[..separator], value.Length == 0 ? null : value);
        return true;
    }

    /// <summary>A page size outside 1..<see cref="MaxPageSize"/> falls back to 0 (the page default).</summary>
    private static int ClampPageSize(int pageSize) => pageSize is > 0 and <= MaxPageSize ? pageSize : 0;

    private static int TryGetInt(Dictionary<string, StringValues> parsed, string key, int defaultValue)
    {
        if (!parsed.TryGetValue(key, out var values))
        {
            return defaultValue;
        }

        return int.TryParse(values.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt)
            ? parsedInt
            : defaultValue;
    }
}
