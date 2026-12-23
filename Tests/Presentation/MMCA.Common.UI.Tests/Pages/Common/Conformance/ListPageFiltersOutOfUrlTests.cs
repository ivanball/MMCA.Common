using System.Globalization;
using System.Linq.Expressions;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Components.Lists;
using MMCA.Common.UI.Pages.Common;
using MMCA.Common.UI.Services;
using MudBlazor;
using MudBlazor.Services;

namespace MMCA.Common.UI.Tests.Pages.Common.Conformance;

/// <summary>
/// The list page base's opt-in (<c>KeepFiltersOutOfUrl</c>) that keeps the search text and the column
/// filters out of the page address while page, page size, sort and density stay in it. The tab's saved
/// state then is the only place the filters live, so every way back to the list (Back from a record, a
/// refresh, a link to the open list) has to take them from there although the address carries other
/// state. A page that does not opt in keeps the address as the source of everything it carries.
/// </summary>
public sealed class ListPageFiltersOutOfUrlTests : BunitTestBase
{
    private const string Route = "/probes";
    private const string Term = "needle";
    private const string ColumnTerm = "Row";
    private const string PagingAndSort = "?p=1&ps=5&s=Id&sd=desc";

    // What the list writes to the address on a plain first visit.
    private const string DefaultPaging = "?ps=10&s=Id";

    private static readonly IReadOnlyList<ProbeRow> Rows =
    [
        .. Enumerable.Range(1, 36).Select(n => new ProbeRow(
            n, string.Create(CultureInfo.InvariantCulture, $"Row {n:D2}{(n % 3 == 0 ? " " + Term : string.Empty)}"))),
    ];

    private readonly List<FetchCall> _calls = [];
    private readonly BunitJSModuleInterop _storage;

    // Answers the tab's sessionStorage read; an opened list waits for the first answer.
    private readonly Func<ListPageState?, object> _answerStorage;

    public ListPageFiltersOutOfUrlTests()
    {
        ConfigureDataGridListPageHost();
        _storage = JSInterop.SetupModule("./_content/MMCA.Common.UI/nav-interop.js");
        _answerStorage = _storage.Setup<ListPageState?>("sessionGet", "mmca.lps:" + Route).SetResult;
    }

    private sealed record FetchCall(
        Dictionary<string, (string Operator, string Value)> Filters, int Page, int PageSize, string? SortColumn, string? SortDirection);

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    private ListPageStateService State => Services.GetRequiredService<ListPageStateService>();

    private string Query => Uri.UnescapeDataString(new Uri(Navigation.Uri).Query);

    // -- What the address says --
    [Fact]
    public async Task OptedIn_ASearchAndAColumnFilter_StayOutOfTheAddressAndTheHistory()
    {
        Navigation.NavigateTo(Route + PagingAndSort);
        var cut = await OpenAsync(optIn: true);

        await FilterColumnAsync(cut, ColumnTerm);
        await cut.InvokeAsync(() => cut.Instance.SearchAsync(Term));

        await EventuallyAsync(() => LastCall.Filters.Values.Select(f => f.Value).Should().BeEquivalentTo(ColumnTerm, Term));
        AssertTheTabRemembersTheFilters();
        Navigation.History.Select(entry => Uri.UnescapeDataString(entry.Uri)).Should().OnlyContain(
            uri => !uri.Contains(Term, StringComparison.Ordinal) && !uri.Contains(ColumnTerm, StringComparison.Ordinal));
        Query.Should().Contain("ps=5").And.Contain("s=Id").And.Contain("sd=desc");
    }

    [Fact]
    public async Task OptedIn_MovingToAnotherPage_PutsThePageInTheAddress_NotTheSearch()
    {
        Navigation.NavigateTo(Route);
        var cut = await OpenAsync(optIn: true);
        await cut.InvokeAsync(() => cut.Instance.SearchAsync(Term));

        await cut.InvokeAsync(() => cut.FindComponent<MudDataGrid<ProbeRow>>().Instance.NavigateTo(MudBlazor.Page.Next));

        await EventuallyAsync(() => Query.Should().Contain("p=1").And.NotContain(Term));
        RowNames(cut).Should().Equal(["Row 33 needle", "Row 36 needle"], "the search still filters the second page");
    }

    [Fact]
    public async Task OptedIn_TogglingTheDensity_KeepsTheFiltersOutOfTheAddress()
    {
        Navigation.NavigateTo(Route);
        var cut = await OpenAsync(optIn: true);
        await FilterColumnAsync(cut, ColumnTerm);
        await cut.InvokeAsync(() => cut.Instance.SearchAsync(Term));

        await cut.InvokeAsync(cut.Instance.Densify);

        await EventuallyAsync(() => Query.Should().Contain("d=1").And.NotContain(Term).And.NotContain(ColumnTerm));
        AssertTheTabRemembersTheFilters();
    }

    // -- Coming back --
    [Fact]
    public async Task OptedIn_BackFromARecord_RestoresTheFilters_AndTheAddressKeepsPageAndSort()
    {
        SaveInTheTab();
        Navigation.NavigateTo(Route + PagingAndSort);

        var cut = await OpenAsync(optIn: true);

        await AssertTheSecondPageOfTheMatchesAsync(cut);
        _calls.Should().OnlyContain(call => call.Filters.Count == 2, "no load may show the unfiltered list first");
        Query.Should().NotContain(Term).And.NotContain(ColumnTerm);
        await EventuallyAsync(() => cut.FindComponent<MudDataGrid<ProbeRow>>().Instance.FilterDefinitions.Count.Should().Be(
            1, "the column header must show the filter the rows are filtered by"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptedIn_ARefresh_RestoresTheFiltersFromTheTab_AndThePageAndSortFromTheAddress(bool storageAnswersAfterTheRows)
    {
        // The stored page differs from the address: what the address carries wins.
        var stored = SavedFilters() with { Page = 0, PageSize = 10 };
        Navigation.NavigateTo(Route + PagingAndSort);

        IRenderedComponent<SearchableListPage> cut;
        if (storageAnswersAfterTheRows)
        {
            cut = Render(optIn: true);
            await EventuallyAsync(() => RowNames(cut).Should().NotBeEmpty());
            await cut.InvokeAsync(() => _answerStorage(stored));
        }
        else
        {
            _answerStorage(stored);
            cut = Render(optIn: true);
        }

        await AssertTheSecondPageOfTheMatchesAsync(cut);
        Query.Should().NotContain(Term).And.NotContain(ColumnTerm);
        AssertTheTabRemembersTheFilters();
        await EventuallyAsync(() => LastStoredSearch.Should().Be(Term, "the next refresh must find it too"));
    }

    [Fact]
    public async Task OptedIn_ASearchClearedBeforeLeaving_StaysCleared()
    {
        Navigation.NavigateTo(Route);
        var cut = await OpenAsync(optIn: true);
        await cut.InvokeAsync(() => cut.Instance.SearchAsync(Term));
        await cut.InvokeAsync(() => cut.Instance.SearchAsync(string.Empty));

        cut = await LeaveAndComeBackAsync(optIn: true);

        await EventuallyAsync(() => RowNames(cut).Should().HaveCount(10));
        _calls.Should().OnlyContain(call => call.Filters.Count == 0);
        cut.Instance.Search.Should().BeEmpty();
    }

    [Fact]
    public async Task OptedIn_WithNothingSaved_LoadsOnce()
    {
        Navigation.NavigateTo(Route + DefaultPaging);

        var cut = await OpenAsync(optIn: true);

        await EventuallyAsync(() => RowNames(cut).Should().HaveCount(10));
        await SettleAsync(cut);
        _calls.Should().ContainSingle();
    }

    // -- A link that still carries filters --
    [Fact]
    public async Task OptedIn_AnOldLinkWithFilters_IsHonoredOverTheSavedSearch_ThenLosesThem()
    {
        SaveInTheTab();
        Navigation.NavigateTo(Route + "?ps=5&q=Row 36&c:Name=contains:needle");

        var cut = await OpenAsync(optIn: true);

        await EventuallyAsync(() => RowNames(cut).Should().Equal("Row 36 needle"));
        cut.Instance.Search.Should().Be("Row 36");
        await EventuallyAsync(() => Query.Should().Contain("ps=5").And.NotContain("q=").And.NotContain("c:"));

        // Honored once: from here on the tab holds it, as if the reader had typed it.
        cut = await LeaveAndComeBackAsync(optIn: true);
        await EventuallyAsync(() => RowNames(cut).Should().Equal("Row 36 needle"));
    }

    [Fact]
    public async Task OptedIn_AnOldLinkWithASearch_IsHonoredOverTheOneAReloadedTabStored()
    {
        Navigation.NavigateTo(Route + "?q=Row 36");
        _answerStorage(SavedFilters());

        var cut = Render(optIn: true);

        await EventuallyAsync(() => RowNames(cut).Should().Equal("Row 36 needle"));
        cut.Instance.Search.Should().Be("Row 36");
        await EventuallyAsync(() => Query.Should().NotContain("q="));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptedIn_AnOldLinkWithASearchOnly_ReplacesTheSavedColumnFilterToo(bool listAlreadyOpen)
    {
        const string link = Route + "?q=Row 36";
        SaveInTheTab();
        Navigation.NavigateTo(listAlreadyOpen ? Route : link);
        var cut = await OpenAsync(optIn: true);
        if (listAlreadyOpen)
        {
            await EventuallyAsync(() => RowNames(cut).Should().HaveCount(10));
            await cut.InvokeAsync(() => Navigation.NavigateTo(link));
        }

        await EventuallyAsync(() => RowNames(cut).Should().Equal("Row 36 needle"));
        LastCall.Filters.Values.Select(f => f.Value).Should().BeEquivalentTo(["Row 36"], "the link says all there is to filter by");
        cut.FindComponent<MudDataGrid<ProbeRow>>().Instance.FilterDefinitions.Should().BeEmpty();
        await EventuallyAsync(() => Query.Should().NotContain("q="));
        State.GetState(Route)!.ColumnFilters.Should().BeEmpty();
    }

    [Fact]
    public async Task OptedIn_AnOldLinkWhoseLoadFails_LosesItsSearch_AndTheTabKeepsIt()
    {
        Navigation.NavigateTo(Route + "?p=1&ps=5&q=" + Term);
        _answerStorage(null);
        RenderMudProviders();

        var cut = RenderUnderTest<SearchableListPage>(p => p.Add(x => x.OptIn, true).Add(
            x => x.Fetch,
            (_, _, _, _, _, _) => Task.FromResult(Result.Failure<(IReadOnlyList<ProbeRow> Items, int TotalItems)>(Error.Unexpected("Http.TransportFailure", "blip")))));

        await EventuallyAsync(() => Query.Should().Be("?p=1&ps=5"));
        cut.Instance.Search.Should().Be(Term);
        State.GetState(Route)!.Filters.Should().Contain("search", Term);
    }

    [Fact]
    public async Task OptedIn_OnAPhone_APageThatOnlySavesAndRestoresItsFilters_LoadsAgainOnTheOnesTheTabStored()
    {
        Navigation.NavigateTo(Route + DefaultPaging);
        RenderMudProviders();
        var cut = RenderUnderTest<PhonePanel>(p => p.Add(x => x.Fetch, FetchAsync));
        await cut.InvokeAsync(() => cut.Instance.NotifyBrowserViewportChangeAsync(new BrowserViewportEventArgs(
            Guid.NewGuid(), new BrowserWindowSize { Width = 390, Height = 844 }, Breakpoint.Xs, isImmediate: true)));
        await EventuallyAsync(() => _calls.Should().NotBeEmpty("the premise: the cards loaded before the storage answered"));

        await cut.InvokeAsync(() => _answerStorage(SavedFilters()));

        await EventuallyAsync(() => LastCall.Filters.Should().ContainKey("Name").WhoseValue.Value.Should().Be(Term));
        await EventuallyAsync(() => cut.Find("#search").TextContent.Should().Be(Term));
        Query.Should().NotContain(Term);
    }

    // -- A location change while the list is open --
    [Fact]
    public async Task OptedIn_TheAddressTheListItselfWrote_IsAnEcho_AndDoesNotReload()
    {
        // A second live list on the route hears the writer's navigation too. Reloading on it saves and
        // writes again, which the first one hears, and the two reload each other without end.
        SaveInTheTab();
        Navigation.NavigateTo(Route);
        var cut = await OpenAsync(optIn: true);
        await EventuallyAsync(() => _calls.Should().NotBeEmpty());
        State.SaveState(Route, SavedFilters() with { Page = 1, PageSize = 5, SortColumn = "Id", SortDescending = true });
        await SettleAsync(cut);
        _calls.Clear();

        await cut.InvokeAsync(() => Navigation.NavigateTo(Route + PagingAndSort));
        await SettleAsync(cut);

        _calls.Should().BeEmpty("the address says exactly what the saved state says, less the filters");
    }

    [Fact]
    public async Task OptedIn_ALinkToTheOpenListWithOtherPaging_KeepsTheFilters()
    {
        SaveInTheTab();
        Navigation.NavigateTo(Route);
        var cut = await OpenAsync(optIn: true);
        await EventuallyAsync(() => RowNames(cut).Should().HaveCount(10));
        _calls.Clear();

        await cut.InvokeAsync(() => Navigation.NavigateTo(Route + "?p=1&ps=10"));

        await EventuallyAsync(() => RowNames(cut).Should().HaveCount(2, "the second page of the 12 matches"));
        _calls.Should().OnlyContain(call => call.Filters.Count == 2);
        cut.Instance.Search.Should().Be(Term);
    }

    [Fact]
    public async Task OptedIn_AnOldLinkToTheOpenList_IsHonored_ThenLosesItsSearch()
    {
        SaveInTheTab();
        Navigation.NavigateTo(Route);
        var cut = await OpenAsync(optIn: true);
        await EventuallyAsync(() => RowNames(cut).Should().HaveCount(10));

        await cut.InvokeAsync(() => Navigation.NavigateTo(Route + "?q=Row 36"));

        await EventuallyAsync(() => RowNames(cut).Should().Equal("Row 36 needle"));
        cut.Instance.Search.Should().Be("Row 36");
        await EventuallyAsync(() => Query.Should().NotContain("q="));
    }

    // -- A page that does not opt in: controls --
    [Fact]
    public async Task NotOptedIn_ASearchAndAColumnFilter_AreInTheAddress()
    {
        Navigation.NavigateTo(Route);
        var cut = await OpenAsync(optIn: false);

        await FilterColumnAsync(cut, ColumnTerm);
        await cut.InvokeAsync(() => cut.Instance.SearchAsync(Term));

        await EventuallyAsync(() => Query.Should().Contain("q=" + Term).And.Contain("c:Name=contains:" + ColumnTerm));
        await EventuallyAsync(() => LastStoredSearch.Should().Be(Term));
    }

    [Fact]
    public async Task NotOptedIn_AnAddressWithFilters_RestoresThem_AndKeepsThem()
    {
        Navigation.NavigateTo(Route + PagingAndSort + "&q=" + Term + "&c:Name=contains:" + ColumnTerm);

        var cut = await OpenAsync(optIn: false);

        await AssertTheSecondPageOfTheMatchesAsync(cut);
        _calls.Should().OnlyContain(call => call.Filters.Count == 2);
        Query.Should().Contain("q=" + Term).And.Contain("c:Name=contains:" + ColumnTerm);
    }

    [Fact]
    public async Task NotOptedIn_AnAddressWithPagingOnly_WinsOverTheSavedFilters()
    {
        SaveInTheTab();
        Navigation.NavigateTo(Route + PagingAndSort);

        var cut = await OpenAsync(optIn: false);

        await EventuallyAsync(() => RowNames(cut).Should().HaveCount(5));
        _calls.Should().OnlyContain(call => call.Filters.Count == 0, "the address is the whole state of such a list");
        cut.Instance.Search.Should().BeEmpty();
    }

    [Fact]
    public async Task NotOptedIn_ARefresh_IgnoresTheStoredFiltersWhenTheAddressCarriesState_AndLoadsOnce()
    {
        Navigation.NavigateTo(Route + DefaultPaging);
        _answerStorage(SavedFilters());

        var cut = Render(optIn: false);

        await EventuallyAsync(() => RowNames(cut).Should().HaveCount(10));
        await SettleAsync(cut);
        _calls.Should().ContainSingle().Which.Filters.Should().BeEmpty();
    }

    // -- Helpers --
    private FetchCall LastCall => _calls[^1];

    // The search in what the list last wrote to the tab's sessionStorage.
    private string? LastStoredSearch =>
        _storage.Invocations["sessionSet"].Select(call => call.Arguments[1]).OfType<ListPageState>().LastOrDefault()
            ?.Filters.GetValueOrDefault("search");

    private static ListPageState SavedFilters() => new()
    {
        PageSize = 10,
        Filters = new Dictionary<string, string>(StringComparer.Ordinal) { ["search"] = Term },
        ColumnFilters = new Dictionary<string, ColumnFilterState>(StringComparer.Ordinal) { ["Name"] = new("contains", ColumnTerm) },
    };

    private static List<string> RowNames(IRenderedComponent<SearchableListPage> cut) =>
        [.. cut.FindAll("td[data-label='Name']").Select(cell => cell.TextContent.Trim())];

    // For "nothing happens" assertions: long enough for a reload that was going to start to have fetched.
    private static async Task SettleAsync(IRenderedComponent<SearchableListPage> cut)
    {
        await cut.InvokeAsync(() => { });
        await Task.Delay(200, Xunit.TestContext.Current.CancellationToken);
        await cut.InvokeAsync(() => { });
    }

    private static Task FilterColumnAsync(IRenderedComponent<SearchableListPage> cut, string value)
    {
        var grid = cut.FindComponent<MudDataGrid<ProbeRow>>().Instance;
        return cut.InvokeAsync(() =>
        {
            grid.FilterDefinitions.Add(new FilterDefinition<ProbeRow>
            {
                Column = grid.RenderedColumns.Single(c => c.PropertyName == "Name"),
                Operator = "contains",
                Value = value,
            });
            return grid.ReloadServerData();
        });
    }

    private void SaveInTheTab() => State.SaveState(Route, SavedFilters());

    private void AssertTheTabRemembersTheFilters()
    {
        var saved = State.GetState(Route)!;
        saved.Filters.Should().Contain("search", Term);
        saved.ColumnFilters.Should().ContainKey("Name").WhoseValue.Should().Be(new ColumnFilterState("contains", ColumnTerm));
    }

    // Page 2 of the 12 matches, five a page, by Id descending: what PagingAndSort plus the saved filters show.
    private async Task AssertTheSecondPageOfTheMatchesAsync(IRenderedComponent<SearchableListPage> cut)
    {
        await EventuallyAsync(() => RowNames(cut).Should().Equal(
            "Row 21 needle", "Row 18 needle", "Row 15 needle", "Row 12 needle", "Row 09 needle"));
        cut.Instance.Search.Should().Be(Term);
        LastCall.Filters.Values.Select(f => f.Value).Should().BeEquivalentTo(ColumnTerm, Term);
        Query.Should().Contain("p=1").And.Contain("ps=5").And.Contain("s=Id").And.Contain("sd=desc");
    }

    private IRenderedComponent<SearchableListPage> Render(bool optIn)
    {
        RenderMudProviders();
        return RenderUnderTest<SearchableListPage>(p => p.Add(x => x.OptIn, optIn).Add(x => x.Fetch, FetchAsync));
    }

    // Opens the list in a tab whose sessionStorage holds nothing for it.
    private async Task<IRenderedComponent<SearchableListPage>> OpenAsync(bool optIn)
    {
        _answerStorage(null);
        var cut = Render(optIn);
        await cut.InvokeAsync(() => { });
        return cut;
    }

    private async Task<IRenderedComponent<SearchableListPage>> LeaveAndComeBackAsync(bool optIn)
    {
        var left = Navigation.Uri;
        Navigation.NavigateTo(ProbeListPage.DetailHref(3));
        await DisposeComponentsAsync();
        _calls.Clear();
        Navigation.NavigateTo(left);
        return await OpenAsync(optIn);
    }

    private Task<Result<(IReadOnlyList<ProbeRow> Items, int TotalItems)>> FetchAsync(
        Dictionary<string, (string Operator, string Value)> filters,
        int pageNumber,
        int pageSize,
        string? sortColumn,
        string? sortDirection,
        CancellationToken cancellationToken)
    {
        _calls.Add(new FetchCall(new Dictionary<string, (string Operator, string Value)>(filters, StringComparer.Ordinal), pageNumber, pageSize, sortColumn, sortDirection));

        // The column filter and the search both narrow Name, and the server ANDs them.
        var matches = Rows.Where(row => filters.Values.All(f => row.Name.Contains(f.Value, StringComparison.OrdinalIgnoreCase)));
        List<ProbeRow> ordered = [.. sortDirection == "desc" ? matches.Reverse() : matches];
        IReadOnlyList<ProbeRow> page = [.. ordered.Skip((pageNumber - 1) * pageSize).Take(pageSize)];
        return Task.FromResult(Result.Success<(IReadOnlyList<ProbeRow> Items, int TotalItems)>((page, ordered.Count)));
    }

    /// <summary>A phone card list that opts in and exposes neither a grid nor its card list to the base.</summary>
    private sealed class PhonePanel : DataGridListPageBase<ProbeRow>
    {
        private MobileInfiniteScrollList<ProbeRow>? _cards;
        private string _search = string.Empty;

        [Parameter]
        public Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken,
            Task<Result<(IReadOnlyList<ProbeRow> Items, int TotalItems)>>> Fetch
        { get; set; } = default!;

        protected override string Title => "Rows";

        protected override bool KeepFiltersOutOfUrl => true;

        protected override void SaveFilters(Dictionary<string, string> filters) => filters["search"] = _search;

        protected override void RestoreFilters(IReadOnlyDictionary<string, string> filters) =>
            _search = filters.GetValueOrDefault("search") ?? string.Empty;

        protected override Task OnMobileDataRequestedAsync() => ReloadActiveLayoutAsync(_cards);

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddAttribute(1, "id", "search");
            builder.AddContent(2, _search);
            builder.CloseElement();
            if (!IsMobile)
            {
                return;
            }

            builder.OpenComponent<MobileInfiniteScrollList<ProbeRow>>(3);
            builder.AddComponentParameter(4, nameof(MobileInfiniteScrollList<>.FetchPageResult), MobilePageFetcher(Fetch, AddSearch));
            builder.AddComponentParameter(5, nameof(MobileInfiniteScrollList<>.CardTemplate), (RenderFragment<ProbeRow>)(row => card => card.AddContent(0, row.Name)));
            builder.AddComponentReferenceCapture(6, cards => _cards = (MobileInfiniteScrollList<ProbeRow>)cards);
            builder.CloseComponent();
        }

        private void AddSearch(Dictionary<string, (string Operator, string Value)> filters)
        {
            if (_search.Length > 0)
            {
                filters["Name"] = ("contains", _search);
            }
        }
    }

    /// <summary>A list page with a search box and filterable, sortable columns, which opts in or not.</summary>
    private sealed class SearchableListPage : DataGridListPageBase<ProbeRow>
    {
        private ListPageShell<ProbeRow>? _shell;

        [Parameter]
        public bool OptIn { get; set; }

        [Parameter]
        public Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken,
            Task<Result<(IReadOnlyList<ProbeRow> Items, int TotalItems)>>> Fetch
        { get; set; } = default!;

        public string Search { get; private set; } = string.Empty;

        protected override string Title => "Rows";

        protected override bool KeepFiltersOutOfUrl => OptIn;

        protected override MudDataGrid<ProbeRow>? GridRef => _shell?.Grid;

        protected override MobileInfiniteScrollList<ProbeRow>? MobileListRef => _shell?.MobileList;

        public Task SearchAsync(string text)
        {
            Search = text;
            return ReloadActiveLayoutAsync(_shell?.MobileList);
        }

        public void Densify() => ToggleDensity();

        protected override void SaveFilters(Dictionary<string, string> filters) => filters["search"] = Search;

        protected override void RestoreFilters(IReadOnlyDictionary<string, string> filters) =>
            Search = filters.GetValueOrDefault("search") ?? string.Empty;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<ListPageShell<ProbeRow>>(0);
            builder.AddComponentParameter(1, nameof(ListPageShell<>.Title), Title);
            builder.AddComponentParameter(2, nameof(ListPageShell<>.IsLoading), IsLoading);
            builder.AddComponentParameter(3, nameof(ListPageShell<>.IsMobile), IsMobile);
            builder.AddComponentParameter(4, nameof(ListPageShell<>.MobileFetch), MobilePageFetcher(Fetch, AddSearch));
            builder.AddComponentParameter(5, nameof(ListPageShell<>.CardTemplate), (RenderFragment<ProbeRow>)(row => card => card.AddContent(0, row.Name)));
            builder.AddComponentParameter(6, nameof(ListPageShell<>.ServerData), (Func<GridState<ProbeRow>, CancellationToken, Task<GridData<ProbeRow>>>)LoadServerData);
            builder.AddComponentParameter(7, nameof(ListPageShell<>.CurrentPage), CurrentPageState);
            builder.AddComponentParameter(8, nameof(ListPageShell<>.CurrentPageChanged), EventCallback.Factory.Create<int>(this, page => CurrentPageState = page));
            builder.AddComponentParameter(9, nameof(ListPageShell<>.RowsPerPage), RowsPerPageState);
            builder.AddComponentParameter(10, nameof(ListPageShell<>.Dense), DenseGrid);
            builder.AddComponentParameter(11, nameof(ListPageShell<>.Columns), (RenderFragment)BuildColumns);
            builder.AddComponentReferenceCapture(12, shell => _shell = (ListPageShell<ProbeRow>)shell);
            builder.CloseComponent();
        }

        private static void BuildColumns(RenderTreeBuilder builder)
        {
            builder.OpenComponent<PropertyColumn<ProbeRow, string>>(0);
            builder.AddAttribute(1, nameof(PropertyColumn<,>.Property), (Expression<Func<ProbeRow, string>>)(row => row.Name));
            builder.AddAttribute(2, nameof(PropertyColumn<,>.Title), "Name");
            builder.CloseComponent();
            builder.OpenComponent<PropertyColumn<ProbeRow, int>>(3);
            builder.AddAttribute(4, nameof(PropertyColumn<,>.Property), (Expression<Func<ProbeRow, int>>)(row => row.Id));
            builder.AddAttribute(5, nameof(PropertyColumn<,>.InitialDirection), SortDirection.Ascending);
            builder.CloseComponent();
        }

        private Task<GridData<ProbeRow>> LoadServerData(GridState<ProbeRow> state, CancellationToken cancellationToken) =>
            LoadServerDataAsync(state, Fetch, AddSearch);

        private void AddSearch(Dictionary<string, (string Operator, string Value)> filters)
        {
            if (Search.Length > 0)
            {
                filters["Name"] = ("contains", Search);
            }
        }
    }
}
