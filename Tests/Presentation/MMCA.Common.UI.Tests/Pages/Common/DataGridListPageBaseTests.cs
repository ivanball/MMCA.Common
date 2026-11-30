using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Pages.Common;
using MMCA.Common.UI.Services;
using Moq;
using MudBlazor;

namespace MMCA.Common.UI.Tests.Pages.Common;

/// <summary>
/// bUnit host tests for <see cref="DataGridListPageBase{TDto}"/> through a minimal concrete page:
/// initial server-data load, page/sort state persistence mirrored to the URL, the failed-fetch and
/// cancel surfaces (toast severities plus the <c>LoadFailed</c> flag pages branch on),
/// URL-driven state restoration, scroll/density persistence, the mobile card-view load path, and a
/// regression guard for the disposed-CTS race (a late grid reload after component disposal must not
/// throw ObjectDisposedException).
/// </summary>
public sealed class DataGridListPageBaseTests : BunitTestBase
{
    private readonly Mock<IToastService> _toast = new();

    public DataGridListPageBaseTests()
    {
        // Last registration wins over the Mud-backed facade the base registered, so the page's
        // error/cancel surface can be asserted without rendering a snackbar provider.
        Services.AddSingleton<IToastService>(_toast.Object);

        // The shared list-page host block: state services, an inert viewport, persistent component
        // state, and (LAST, because it freezes the provider) the interactive renderer info that
        // LoadServerDataAsync consults to bound SSR prerender fetches.
        ConfigureDataGridListPageHost();
    }

    // Public so Moq can proxy MudBlazor's Column&lt;WidgetRow&gt; over it (Castle cannot subclass a
    // generic type closed over an inaccessible argument).
    public sealed record WidgetRow(int Id, string Name);

    // A fetch that succeeded, in the Result shape the base class now takes.
    private static Task<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>> Loaded(int totalItems, params WidgetRow[] items)
        => Task.FromResult(Result.Success<(IReadOnlyList<WidgetRow> Items, int TotalItems)>((items, totalItems)));

    // A fetch that failed. The message is not a resource key, so the page localizer passes it
    // through verbatim and the toast text can be asserted exactly.
    private static Task<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>> LoadFailure(string message)
        => Task.FromResult(Result.Failure<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(
            Error.Validation("Widgets.LoadFailed", message)));

    private sealed class TestGridPage : DataGridListPageBase<WidgetRow>
    {
        public Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken, Task<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>> Fetch { get; set; } =
            (_, _, _, _, _, _) => Loaded(0);

        protected override string Title => "Widgets";

        public bool RestoreAppliedNow { get; private set; }

        public bool LoadingNow => IsLoading;

        public bool LoadFailedNow => LoadFailed;

        public bool EmptyConfirmedNow => EmptyConfirmed;

        public int CurrentPageNow => CurrentPageState;

        public int RowsPerPageNow => RowsPerPageState;

        public bool DenseNow => DenseGrid;

        public IReadOnlyList<WidgetRow> MobileItemsNow => MobileItems;

        public int MobileTotalNow => MobileTotalItems;

        public int MobilePageNow
        {
            get => MobileCurrentPage;
            set => MobileCurrentPage = value;
        }

        public Task<GridData<WidgetRow>> LoadAsync(
            GridState<WidgetRow> state,
            bool showCancelSnackbar = true,
            Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null) =>
            LoadServerDataAsync(state, Fetch, additionalFilters, showCancelSnackbar);

        public Task LoadMobileAsync(
            Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null) =>
            LoadMobileDataAsync(Fetch, additionalFilters);

        public void ToggleDensityNow() => ToggleDensity();

        public bool VirtualizeGridNow => VirtualizeGrid;

        public string VirtualizedGridHeightNow => VirtualizedGridHeight;

        public int VirtualizedItemSizeNow => VirtualizedItemSize;

        public Task<GridData<WidgetRow>> LoadVirtualizedAsync(
            GridStateVirtualize<WidgetRow> state,
            Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null) =>
            LoadVirtualizedServerDataAsync(state, Fetch, additionalFilters);

        protected override Task OnRestoredStateAppliedAsync(bool needsReload)
        {
            RestoreAppliedNow = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A page that holds a REAL <see cref="MudDataGrid{T}"/> as its <c>GridRef</c> and can be flipped
    /// between the paged and virtualized modes by parameter. The rows-per-page restore is only
    /// observable through a live grid, so the pager-machinery tests bind one here rather than through
    /// the grid-less <see cref="TestGridPage"/>.
    /// </summary>
    private sealed class GridBackedTestPage : DataGridListPageBase<WidgetRow>
    {
        [Parameter] public MudDataGrid<WidgetRow>? Grid { get; set; }

        [Parameter] public bool Virtualize { get; set; }

        protected override string Title => "Widgets";

        protected override MudDataGrid<WidgetRow>? GridRef => Grid;

        protected override bool VirtualizeGrid => Virtualize;
    }

    private static GridState<WidgetRow> State(int page, int pageSize, string? sortBy = null, bool descending = false)
    {
        var state = new GridState<WidgetRow> { Page = page, PageSize = pageSize };
        if (sortBy is not null)
        {
            state.SortDefinitions = [new SortDefinition<WidgetRow>(sortBy, descending, 0, row => row.Name)];
        }

        return state;
    }

    private async Task<GridData<WidgetRow>> LoadOnDispatcherAsync(
        IRenderedComponent<TestGridPage> cut,
        GridState<WidgetRow> state,
        bool showCancelSnackbar = true,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null)
    {
        GridData<WidgetRow>? data = null;
        await cut.InvokeAsync(async () => data = await cut.Instance.LoadAsync(state, showCancelSnackbar, additionalFilters));
        return data!;
    }

    // == Initial load ==
    [Fact]
    public async Task LoadServerDataAsync_InitialLoad_FetchesOneBasedPageAndClearsLoading()
    {
        var cut = Render<TestGridPage>();
        var seenPageNumber = 0;
        var seenPageSize = 0;
        cut.Instance.Fetch = (_, pageNumber, pageSize, _, _, _) =>
        {
            seenPageNumber = pageNumber;
            seenPageSize = pageSize;
            return Loaded(40, new WidgetRow(1, "First"), new WidgetRow(2, "Second"));
        };

        var data = await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        data.TotalItems.Should().Be(40);
        data.Items.Should().HaveCount(2);
        seenPageNumber.Should().Be(1, "the grid's 0-indexed page becomes a 1-indexed API page");
        seenPageSize.Should().Be(10);
        cut.Instance.LoadingNow.Should().BeFalse();
        cut.Instance.LoadFailedNow.Should().BeFalse("a successful fetch never raises the failure flag");
        _toast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LoadServerDataAsync_AppliesAdditionalFiltersBeforeFetch()
    {
        var cut = Render<TestGridPage>();
        Dictionary<string, (string Operator, string Value)>? seenFilters = null;
        cut.Instance.Fetch = (filters, _, _, _, _, _) =>
        {
            seenFilters = filters;
            return Loaded(0);
        };

        await LoadOnDispatcherAsync(
            cut,
            State(page: 0, pageSize: 10),
            additionalFilters: filters => filters["search"] = ("contains", "blue"));

        seenFilters.Should().NotBeNull();
        seenFilters!.Should().ContainKey("search").WhoseValue.Should().Be(("contains", "blue"));
    }

    private static IFilterDefinition<WidgetRow> Filter(string propertyName, string @operator, string value)
    {
        var column = new Mock<Column<WidgetRow>>();
        column.Setup(c => c.PropertyName).Returns(propertyName);

        var definition = new Mock<IFilterDefinition<WidgetRow>>();
        definition.SetupGet(f => f.Column).Returns(column.Object);
        definition.SetupGet(f => f.Operator).Returns(@operator);
        definition.SetupGet(f => f.Value).Returns(value);
        return definition.Object;
    }

    // == Grid filter extraction ==
    [Fact]
    public async Task LoadServerDataAsync_TranslatesGridFiltersIntoTheFetchDictionary()
    {
        var cut = Render<TestGridPage>();
        Dictionary<string, (string Operator, string Value)>? seenFilters = null;
        cut.Instance.Fetch = (filters, _, _, _, _, _) =>
        {
            seenFilters = filters;
            return Loaded(0);
        };

        var state = State(page: 0, pageSize: 10);
        state.FilterDefinitions = [Filter("Name", "contains", "blue")];

        await LoadOnDispatcherAsync(cut, state);

        seenFilters.Should().NotBeNull();
        seenFilters!.Should().ContainKey("Name").WhoseValue.Should().Be(("contains", "blue"));
    }

    [Fact]
    public async Task LoadServerDataAsync_WithTwoFiltersOnTheSameColumn_KeepsTheNewestAndStillLoads()
    {
        // MudDataGrid lets the user add a second filter row on a column that is already filtered.
        // The fetch contract carries one filter per column, so the projection used to throw
        // ArgumentException ("an item with the same key has already been added") BEFORE the try
        // block, stranding IsLoading at true and leaving the grid spinning forever.
        var cut = Render<TestGridPage>();
        Dictionary<string, (string Operator, string Value)>? seenFilters = null;
        cut.Instance.Fetch = (filters, _, _, _, _, _) =>
        {
            seenFilters = filters;
            return Loaded(0);
        };

        var state = State(page: 0, pageSize: 10);
        state.FilterDefinitions =
        [
            Filter("Name", "contains", "blue"),
            Filter("Name", "equals", "green")
        ];

        var act = async () => await LoadOnDispatcherAsync(cut, state);

        await act.Should().NotThrowAsync();
        seenFilters.Should().NotBeNull();
        seenFilters!.Should().ContainKey("Name").WhoseValue.Should().Be(("equals", "green"),
            "the newest filter row wins when a column carries more than one");
        cut.Instance.LoadingNow.Should().BeFalse("the loading flag must always be reset");
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenAdditionalFiltersCallbackThrows_ReportsAndResetsLoading()
    {
        // The callback is arbitrary page code; a throw from it used to escape past the finally.
        var cut = Render<TestGridPage>();

        var data = await LoadOnDispatcherAsync(
            cut,
            State(page: 0, pageSize: 10),
            additionalFilters: _ => throw new InvalidOperationException("bad filter"));

        data.Items.Should().BeEmpty();
        cut.Instance.LoadingNow.Should().BeFalse();
        _toast.Verify(t => t.Error(It.IsAny<string>()), Times.Once);
    }

    // == State persistence: in-memory service + URL mirror ==
    [Fact]
    public async Task LoadServerDataAsync_PersistsPageSortState_AndMirrorsItToUrl()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(100, new WidgetRow(1, "First"));

        await LoadOnDispatcherAsync(cut, State(page: 2, pageSize: 25, sortBy: "Name", descending: true));

        var saved = Services.GetRequiredService<ListPageStateService>().GetState("/");
        saved.Should().NotBeNull();
        saved!.Page.Should().Be(2);
        saved.PageSize.Should().Be(25);
        saved.SortColumn.Should().Be("Name");
        saved.SortDescending.Should().BeTrue();
        navigation.Uri.Should().Contain("p=2").And.Contain("ps=25").And.Contain("s=Name").And.Contain("sd=desc");
    }

    // == Error and cancel surfaces ==
    [Fact]
    public async Task LoadServerDataAsync_WhenFetchFails_ReturnsEmptyGridSetsLoadFailedAndRaisesOneErrorToast()
    {
        // A failed Result is the surface a thrown exception used to be: one toast carrying the
        // localized message, LoadFailed raised so the page can offer a retry instead of the "no
        // records" empty state, and zero rows in the grid.
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => LoadFailure("The widget service is unavailable.");

        var data = await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        data.Items.Should().BeEmpty();
        data.TotalItems.Should().Be(0);
        cut.Instance.LoadFailedNow.Should().BeTrue();
        cut.Instance.LoadingNow.Should().BeFalse("the loading flag must always be reset");
        _toast.Verify(t => t.Show("The widget service is unavailable.", ToastSeverity.Error), Times.Once);
        _toast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenAFailureCarriesSeveralErrors_StillRaisesExactlyOneToast()
    {
        // Result.Combine aggregates; the page must read as one sentence, not one toast per error.
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Task.FromResult(
            Result.Failure<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(
            [
                Error.Validation("Widgets.BadPage", "Page is out of range."),
                Error.Unexpected("Widgets.Backend", "The widget service is unavailable."),
            ]));

        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        // Most severe first: the backend failure leads and the validation note follows.
        _toast.Verify(
            t => t.Show("The widget service is unavailable. Page is out of range.", ToastSeverity.Error),
            Times.Once);
    }

    [Fact]
    public async Task LoadServerDataAsync_AfterAFailedLoad_ASuccessfulReloadClearsLoadFailed()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => LoadFailure("The widget service is unavailable.");
        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));
        cut.Instance.LoadFailedNow.Should().BeTrue();

        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(1, new WidgetRow(1, "First"));
        var data = await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        data.Items.Should().HaveCount(1);
        cut.Instance.LoadFailedNow.Should().BeFalse("the next fetch resets the flag");
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenFetchThrows_ReturnsEmptyGridAndRaisesErrorToast()
    {
        // The catch stayed for page-supplied callbacks, so a throw still lands on the same surface.
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => throw new InvalidOperationException("backend down");

        var data = await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        data.Items.Should().BeEmpty();
        data.TotalItems.Should().Be(0);
        cut.Instance.LoadingNow.Should().BeFalse();
        cut.Instance.LoadFailedNow.Should().BeTrue();
        _toast.Verify(t => t.Error(It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenFetchCanceled_ReturnsEmptyGridAndRaisesInfoToast()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => throw new OperationCanceledException();

        var data = await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        data.Items.Should().BeEmpty();
        _toast.Verify(t => t.Info(It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenCanceledWithToastSuppressed_StaysQuiet()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => throw new OperationCanceledException();

        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10), showCancelSnackbar: false);

        _toast.VerifyNoOtherCalls();
    }

    // == Overlapping loads (U-35 Retry race) ==
    [Fact]
    public async Task LoadServerDataAsync_WhenASupersededLoadCompletesLast_BothCallsReturnTheNewestRows()
    {
        // MudDataGrid applies whichever ServerData call completes LAST. Load A is superseded by load B
        // (B's reset cancels A's token), but A's fetch ignores the token and only ends after B has
        // rendered, by throwing OperationCanceledException. A must not hand the grid an empty page.
        var cut = Render<TestGridPage>();
        var supersededFetch = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        cut.Instance.Fetch = (_, _, _, _, _, _) =>
            ++calls == 1 ? supersededFetch.Task : Loaded(1, new WidgetRow(2, "Newest"));

        Task<GridData<WidgetRow>>? supersededLoad = null;
        // A statement body (an Action), so InvokeAsync starts load A without awaiting it.
        await cut.InvokeAsync(() => { supersededLoad = cut.Instance.LoadAsync(State(page: 0, pageSize: 10), showCancelSnackbar: false); });
        var newest = await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10), showCancelSnackbar: false);

        newest.TotalItems.Should().Be(1);
        newest.Items.Should().ContainSingle().Which.Name.Should().Be("Newest");

        supersededFetch.SetException(new OperationCanceledException());
        var late = await supersededLoad!;

        late.TotalItems.Should().Be(1, "a superseded load answers with the newest load's total, never an empty page");
        late.Items.Should().ContainSingle().Which.Name.Should().Be("Newest");
        calls.Should().Be(2);
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenASupersededLoadEndsBeforeTheNewest_ItWaitsForAndReturnsTheNewestRows()
    {
        var cut = Render<TestGridPage>();
        var newestFetch = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        cut.Instance.Fetch = (_, _, _, _, _, token) => ++calls == 1 ? UntilCancelled(token) : newestFetch.Task;

        Task<GridData<WidgetRow>>? supersededLoad = null;
        Task<GridData<WidgetRow>>? newestLoad = null;
        await cut.InvokeAsync(() =>
        {
            supersededLoad = cut.Instance.LoadAsync(State(page: 0, pageSize: 10), showCancelSnackbar: false);
            newestLoad = cut.Instance.LoadAsync(State(page: 0, pageSize: 10), showCancelSnackbar: false);
        });

        newestFetch.SetResult(Result.Success<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(([new WidgetRow(3, "Newest")], 1)));
        var newest = await newestLoad!;
        var superseded = await supersededLoad!;

        newest.Items.Should().ContainSingle().Which.Name.Should().Be("Newest");
        superseded.TotalItems.Should().Be(1, "the superseded call waits for the newest load instead of returning an empty page");
        superseded.Items.Should().ContainSingle().Which.Name.Should().Be("Newest");
    }

    // == Loading state across overlapping loads (O-72) ==
    [Fact]
    public async Task LoadServerDataAsync_WhenASupersededLoadEnds_LoadingStaysOnUntilTheNewestLoadFinishes()
    {
        // Load A is superseded by load B, and A's fetch (a request already on the wire) only ends after
        // B is running. A's finally used to clear the shared loading flag under B.
        var cut = Render<TestGridPage>();
        var supersededFetch = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var newestFetch = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var newestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supersededEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        cut.Instance.Fetch = (_, _, _, _, _, _) =>
        {
            if (++calls == 1)
            {
                return SignalWhenEndedAsync(supersededFetch.Task, supersededEnded);
            }

            newestStarted.TrySetResult();
            return newestFetch.Task;
        };

        Task<GridData<WidgetRow>>? newestLoad = null;
        await cut.InvokeAsync(() => { _ = cut.Instance.LoadAsync(State(page: 0, pageSize: 10)); });
        await cut.InvokeAsync(() => { newestLoad = cut.Instance.LoadAsync(State(page: 0, pageSize: 10)); });

        // Signals rather than render-driven waits: the fetch runs after the render the loader
        // requests, so a render-triggered check can observe the state before it.
        await newestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
        await cut.InvokeAsync(() => { });
        cut.Instance.LoadingNow.Should().BeTrue();

        // A ends now, while B is still in flight. The signal fires as A's fetch ends, on the same
        // dispatcher turn that then runs A's catch and finally (independent of whether a superseded
        // load raises a toast, which it must not: see the O-39 tests below).
        supersededFetch.SetException(new OperationCanceledException());
        await supersededEnded.Task.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
        await cut.InvokeAsync(() => { });

        cut.Instance.LoadingNow.Should().BeTrue(
            "the grid keeps its Cancel button and loading state until the LATEST load finishes");

        newestFetch.SetResult(Result.Success<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(([new WidgetRow(3, "Newest")], 1)));
        await newestLoad!;

        cut.Instance.LoadingNow.Should().BeFalse();
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenTheUserCancelsTheLatestLoad_LoadingEnds()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, token) => UntilCancelled(token);

        Task<GridData<WidgetRow>>? load = null;
        await cut.InvokeAsync(() => { load = cut.Instance.LoadAsync(State(page: 0, pageSize: 10)); });
        cut.Instance.LoadingNow.Should().BeTrue();

        await cut.InvokeAsync(cut.Instance.CancelLoading);
        var data = await load!;

        data.Items.Should().BeEmpty();
        cut.Instance.LoadingNow.Should().BeFalse("a user cancel ends the latest load, and with it the loading state");
    }

    // == Cancel toast: only a cancel the user asked for announces itself (O-39) ==
    [Fact]
    public async Task LoadServerDataAsync_WhenALoadIsSupersededByANewerLoad_RaisesNoCancelToastAndShowsTheNewerRows()
    {
        // A paged grid supersedes its own in-flight load on every pager, sort or filter change: the
        // newer ServerData call's reset cancels the older load's token. That is not a cancel the user
        // asked for, so the admin-page cancel toast (showCancelSnackbar: true) must stay quiet.
        var cut = Render<TestGridPage>();
        var calls = 0;
        cut.Instance.Fetch = (_, _, _, _, _, token) =>
            ++calls == 1 ? UntilCancelled(token) : Loaded(1, new WidgetRow(4, "Newer"));

        Task<GridData<WidgetRow>>? supersededLoad = null;
        Task<GridData<WidgetRow>>? newerLoad = null;
        await cut.InvokeAsync(() =>
        {
            supersededLoad = cut.Instance.LoadAsync(State(page: 0, pageSize: 10), showCancelSnackbar: true);
            newerLoad = cut.Instance.LoadAsync(State(page: 1, pageSize: 10), showCancelSnackbar: true);
        });

        var newer = await newerLoad!;
        var superseded = await supersededLoad!;

        calls.Should().Be(2);
        newer.Items.Should().ContainSingle().Which.Name.Should().Be("Newer");
        superseded.Items.Should().ContainSingle().Which.Name.Should().Be("Newer");
        _toast.Verify(
            t => t.Info(It.IsAny<string>()),
            Times.Never,
            "a load superseded by a newer load was not cancelled by the user, so it must not announce 'Loading cancelled.'");
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenTheUserCancelsALoad_RaisesExactlyOneLoadingCancelledToast()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, token) => UntilCancelled(token);

        Task<GridData<WidgetRow>>? load = null;
        await cut.InvokeAsync(() => { load = cut.Instance.LoadAsync(State(page: 0, pageSize: 10), showCancelSnackbar: true); });

        await cut.InvokeAsync(cut.Instance.CancelLoading);
        var data = await load!;

        data.Items.Should().BeEmpty();
        _toast.Verify(t => t.Info("Loading cancelled."), Times.Once);
        _toast.Verify(t => t.Info(It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task LoadServerDataAsync_WhenTheComponentIsDisposedMidLoad_RaisesNoCancelToast()
    {
        // Navigating away disposes the page, which cancels its in-flight load. The user is already on
        // another page; a "Loading cancelled." toast there describes nothing they did.
        var cut = Render<TestGridPage>();
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cut.Instance.Fetch = (_, _, _, _, _, token) =>
        {
            fetchStarted.TrySetResult();
            return UntilCancelled(token);
        };

        Task<GridData<WidgetRow>>? load = null;
        await cut.InvokeAsync(() => { load = cut.Instance.LoadAsync(State(page: 0, pageSize: 10), showCancelSnackbar: true); });
        await fetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        var data = await load!;

        data.Items.Should().BeEmpty();
        _toast.Verify(
            t => t.Info(It.IsAny<string>()),
            Times.Never,
            "a load cancelled by the component's own disposal was not cancelled by the user");
    }

    // Passes a fetch through unchanged and signals the moment it ends, however it ends.
    private static async Task<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>> SignalWhenEndedAsync(
        Task<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>> fetch,
        TaskCompletionSource ended)
    {
        try
        {
            return await fetch;
        }
        finally
        {
            ended.TrySetResult();
        }
    }

    // A fetch that honors its token: it only ends, by cancellation, when the next load supersedes it.
    private static Task<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>> UntilCancelled(CancellationToken token)
    {
        var pending = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => pending.TrySetCanceled(token));
        return pending.Task;
    }

    // == Disposed-CTS regression ==
    [Fact]
    public async Task LoadServerDataAsync_AfterComponentDisposal_ToleratesDisposedCtsAndStillLoads()
    {
        // Regression guard: a debounced grid reload (e.g. a search-box blur) can fire AFTER the page
        // disposed its CancellationTokenSource; cancelling the disposed source used to surface as an
        // unhandled ObjectDisposedException that tripped the blazor-error-ui banner.
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(1, new WidgetRow(1, "First"));
        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        await cut.InvokeAsync(() => cut.Instance.DisposeAsync().AsTask());
        GridData<WidgetRow>? late = null;
        var act = async () => await cut.InvokeAsync(async () => late = await cut.Instance.LoadAsync(State(page: 0, pageSize: 10)));

        await act.Should().NotThrowAsync();
        late.Should().NotBeNull();
        late!.TotalItems.Should().Be(1);
    }

    // == URL-driven state restoration ==
    [Fact]
    public void OnInitialized_WithStateInUrl_RestoresPagePageSizeAndDensity()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=3&ps=50&s=Name&sd=desc&d=1");

        var cut = Render<TestGridPage>();

        cut.Instance.CurrentPageNow.Should().Be(3);
        cut.Instance.RowsPerPageNow.Should().Be(50);
        cut.Instance.DenseNow.Should().BeTrue();
    }

    // == Scroll and density persistence ==
    [Fact]
    public void OnScrollPositionChanged_UpdatesScrollPositionInStateService()
    {
        var cut = Render<TestGridPage>();

        cut.Instance.OnScrollPositionChanged(123.5);

        var saved = Services.GetRequiredService<ListPageStateService>().GetState("/");
        saved.Should().NotBeNull();
        saved!.ScrollPosition.Should().Be(123.5);
    }

    [Fact]
    public async Task ToggleDensity_FlipsDensityAndPersistsIt()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        var cut = Render<TestGridPage>();

        await cut.InvokeAsync(cut.Instance.ToggleDensityNow);

        cut.Instance.DenseNow.Should().BeTrue();
        Services.GetRequiredService<ListPageStateService>().GetState("/")!.DenseGrid.Should().BeTrue();
        navigation.Uri.Should().Contain("d=1");
    }

    // == Mobile card-view load path ==
    [Fact]
    public async Task LoadMobileDataAsync_PopulatesMobileItemsAndTotal()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(8, new WidgetRow(1, "First"), new WidgetRow(2, "Second"));

        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        cut.Instance.MobileItemsNow.Should().HaveCount(2);
        cut.Instance.MobileTotalNow.Should().Be(8);
        cut.Instance.LoadingNow.Should().BeFalse();
        cut.Instance.LoadFailedNow.Should().BeFalse();
    }

    // == EmptyConfirmed: only the newest completed result proves the list empty (U-35) ==
    [Fact]
    public async Task EmptyConfirmed_IsFalseUntilALoadCompletesEmpty_AndWhileTheNextLoadIsInFlight()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.EmptyConfirmedNow.Should().BeFalse("nothing has loaded yet");

        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(0);
        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));
        cut.Instance.EmptyConfirmedNow.Should().BeTrue();

        var pending = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        cut.Instance.Fetch = (_, _, _, _, _, _) => pending.Task;
        Task<GridData<WidgetRow>>? load = null;
        await cut.InvokeAsync(() => { load = cut.Instance.LoadAsync(State(page: 0, pageSize: 10)); });
        cut.Instance.EmptyConfirmedNow.Should().BeFalse("the previous empty answer is not the newest load's");

        pending.SetResult(Result.Success<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(([new WidgetRow(1, "Ada")], 1)));
        await load!;
        cut.Instance.EmptyConfirmedNow.Should().BeFalse("the newest load returned rows");
    }

    [Fact]
    public async Task EmptyConfirmed_AfterAFailedLoad_StaysFalse()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => LoadFailure("The widget service is unavailable.");

        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        cut.Instance.EmptyConfirmedNow.Should().BeFalse("a failure renders the error, not the empty state");
        cut.Instance.LoadFailedNow.Should().BeTrue();
    }

    [Fact]
    public async Task EmptyConfirmed_OnTheMobilePath_FollowsTheCompletedTotal()
    {
        var cut = Render<TestGridPage>();

        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(0);
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());
        cut.Instance.EmptyConfirmedNow.Should().BeTrue();

        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(1, new WidgetRow(1, "Ada"));
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());
        cut.Instance.EmptyConfirmedNow.Should().BeFalse();
    }

    // == Overlapping mobile loads (U-20) ==
    [Fact]
    public async Task LoadMobileDataAsync_WhenASupersededFetchAnswersAfterTheNewest_KeepsTheNewestRows()
    {
        // An early reload (the viewport subscription, a late sessionStorage restore) supersedes the
        // first mobile load while its request is on the wire. That request ignores the token and
        // answers AFTER the newest load has rendered, with the page of the query being replaced (here
        // empty). The newest load owns the final render: its cards stay and the empty state never paints.
        var cut = Render<TestGridPage>();
        var supersededFetch = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        cut.Instance.Fetch = (_, _, _, _, _, _) =>
            ++calls == 1 ? supersededFetch.Task : Loaded(2, new WidgetRow(1, "Ada"), new WidgetRow(2, "Grace"));

        Task? supersededLoad = null;
        await cut.InvokeAsync(() => { supersededLoad = cut.Instance.LoadMobileAsync(); });
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());
        cut.Instance.MobileItemsNow.Should().HaveCount(2);

        supersededFetch.SetResult(Result.Success<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(([], 0)));
        await supersededLoad!;

        cut.Instance.MobileItemsNow.Should().HaveCount(2, "a superseded load must not overwrite the newest load's cards");
        cut.Instance.MobileTotalNow.Should().Be(2);
        cut.Instance.LoadingNow.Should().BeFalse();
        cut.Instance.LoadFailedNow.Should().BeFalse();
        calls.Should().Be(2);
    }

    [Fact]
    public async Task LoadMobileDataAsync_WhenASupersededFetchFailsAfterTheNewest_KeepsTheNewestRowsAndStaysQuiet()
    {
        // The same race, ending in a failure (a request the newer reset cancelled, reported by the
        // service as a failed Result). It describes a query nobody is showing any more, so it neither
        // empties the cards nor raises the failure flag or its toast.
        var cut = Render<TestGridPage>();
        var supersededFetch = new TaskCompletionSource<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        cut.Instance.Fetch = (_, _, _, _, _, _) =>
            ++calls == 1 ? supersededFetch.Task : Loaded(1, new WidgetRow(1, "Ada"));

        Task? supersededLoad = null;
        await cut.InvokeAsync(() => { supersededLoad = cut.Instance.LoadMobileAsync(); });
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        supersededFetch.SetResult(Result.Failure<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(
            Error.Validation("Widgets.LoadFailed", "The request was cancelled.")));
        await supersededLoad!;

        cut.Instance.MobileItemsNow.Should().ContainSingle().Which.Name.Should().Be("Ada");
        cut.Instance.LoadFailedNow.Should().BeFalse("the failure belongs to a superseded load");
        _toast.Verify(t => t.Show(It.IsAny<string>(), It.IsAny<ToastSeverity>()), Times.Never);
    }

    [Fact]
    public async Task LoadMobileDataAsync_WhenFetchFails_EmptiesTheCardsAndRaisesOneErrorToast()
    {
        // The card view has no NoRecordsContent to branch in, so LoadFailed is the only way the page
        // can tell "nothing matched" apart from "the fetch failed".
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(8, new WidgetRow(1, "First"));
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        cut.Instance.Fetch = (_, _, _, _, _, _) => LoadFailure("The widget service is unavailable.");
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        cut.Instance.MobileItemsNow.Should().BeEmpty();
        cut.Instance.MobileTotalNow.Should().Be(0);
        cut.Instance.LoadFailedNow.Should().BeTrue();
        cut.Instance.LoadingNow.Should().BeFalse();
        _toast.Verify(t => t.Show("The widget service is unavailable.", ToastSeverity.Error), Times.Once);
    }

    // An infinite-scroll append (page N > 1) that fails must not wipe what the user already scrolled
    // through: the items, the total and the page are kept, LoadFailed is set so the inline error and
    // Retry render below the items, and Retry re-requests the same page.
    [Fact]
    public async Task LoadMobileDataAsync_WhenALaterPageFetchFails_KeepsItemsTotalAndPage()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(25, new WidgetRow(1, "First"), new WidgetRow(2, "Second"));
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        cut.Instance.MobilePageNow = 2;
        cut.Instance.Fetch = (_, _, _, _, _, _) => LoadFailure("The widget service is unavailable.");
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        cut.Instance.LoadFailedNow.Should().BeTrue();
        cut.Instance.LoadingNow.Should().BeFalse();
        cut.Instance.MobileItemsNow.Select(r => r.Id).Should().Equal(1, 2);
        cut.Instance.MobileTotalNow.Should().Be(25);
        cut.Instance.MobilePageNow.Should().Be(2);

        var requestedPages = new List<int>();
        cut.Instance.Fetch = (_, page, _, _, _, _) =>
        {
            requestedPages.Add(page);
            return Loaded(25, new WidgetRow(3, "Third"));
        };
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        requestedPages.Should().Equal([2], "Retry re-requests the page that failed");
        cut.Instance.LoadFailedNow.Should().BeFalse();
    }

    [Fact]
    public async Task LoadMobileDataAsync_WhenALaterPageFetchThrows_KeepsItemsTotalAndPage()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(25, new WidgetRow(1, "First"));
        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        cut.Instance.MobilePageNow = 3;
        cut.Instance.Fetch = (_, _, _, _, _, _) => throw new HttpRequestException("network down");
        var escaped = await Record.ExceptionAsync(() => cut.InvokeAsync(() => cut.Instance.LoadMobileAsync()));

        escaped.Should().BeNull();
        cut.Instance.LoadFailedNow.Should().BeTrue();
        cut.Instance.MobileItemsNow.Should().ContainSingle(r => r.Id == 1);
        cut.Instance.MobileTotalNow.Should().Be(25);
        cut.Instance.MobilePageNow.Should().Be(3);
    }

    [Fact]
    public async Task LoadMobileDataAsync_WhenAdditionalFiltersCallbackThrows_ReportsAndResetsLoading()
    {
        // Mirrors the paged path's guarantee: the callback is arbitrary page code, and a throw from
        // it must not escape past the finally, or IsLoading stays true and the card view spins forever.
        var cut = Render<TestGridPage>();

        var escaped = await Record.ExceptionAsync(() => cut.InvokeAsync(
            () => cut.Instance.LoadMobileAsync(_ => throw new InvalidOperationException("bad filter"))));

        cut.Instance.LoadingNow.Should().BeFalse("the loading flag must always be reset");
        cut.Instance.LoadFailedNow.Should().BeTrue("a throwing filter callback is a failed load");
        escaped.Should().BeNull("the failure is reported through the toast, not thrown to the caller");
        cut.Instance.MobileItemsNow.Should().BeEmpty();
        _toast.Verify(t => t.Error(It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task LoadMobileDataAsync_DoesNotOverwriteThePersistedRowsPerPage()
    {
        // The mobile card fetch shares the persisted state with the desktop grid, and MobilePageSize
        // is never restored from it. L239: writing 0 there restored nothing and stripped ps= from the
        // URL, so the desktop preference is carried over instead: set 50 rows, narrow the viewport past
        // the mobile breakpoint, come back to 50.
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=0&ps=50");
        var cut = Render<TestGridPage>();
        cut.Instance.RowsPerPageNow.Should().Be(50);
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(8, new WidgetRow(1, "First"));

        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        var saved = Services.GetRequiredService<ListPageStateService>().GetState("/widgets");
        saved.Should().NotBeNull();
        saved!.PageSize.Should().Be(50, "the card list keeps the desktop grid's RowsPerPage as it was");
        saved.Page.Should().Be(0);
        navigation.Uri.Should().Contain("ps=50", "the mobile save must not strip the row-count preference from the URL");
        navigation.Uri.Should().NotContain(
            "ps=10",
            "MobilePageSize is a layout constant, not a row-count preference the user expressed");
    }

    [Fact]
    public async Task LoadMobileDataAsync_KeepsAUrlRestoredPageAndRowsPerPage()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=2&ps=50");
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(8, new WidgetRow(1, "First"));

        await cut.InvokeAsync(() => cut.Instance.LoadMobileAsync());

        var saved = Services.GetRequiredService<ListPageStateService>().GetState("/widgets");
        saved.Should().NotBeNull();
        saved!.Page.Should().Be(2);
        saved.PageSize.Should().Be(50);
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_StillSavesPageSizeZero_OnAPageRestoredWithRowsPerPage()
    {
        // The virtualized grid has no pager, so its save keeps writing 0 (L239 changes only the card list).
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?ps=50");
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(100, new WidgetRow(1, "First"));

        await LoadVirtualizedOnDispatcherAsync(cut, VirtualState(startIndex: 0, count: 10));

        var saved = Services.GetRequiredService<ListPageStateService>().GetState("/widgets");
        saved.Should().NotBeNull();
        saved!.PageSize.Should().Be(0);
    }

    // == Virtualization: window arithmetic ==
    [Theory]
    // startIndex, count -> firstPage, pageSize, offset, needsSecondPage
    [InlineData(0, 10, 1, 10, 0, false)] // the very first window
    [InlineData(20, 10, 3, 10, 0, false)] // aligned: exactly one page
    [InlineData(25, 10, 3, 10, 5, true)] // unaligned: spills into the next page
    [InlineData(7, 5, 2, 5, 2, true)] // unaligned again, different page size
    [InlineData(0, 0, 1, 1, 0, false)] // count 0: page size clamps to 1, nothing spills
    [InlineData(0, -4, 1, 1, 0, false)] // a negative count is clamped the same way
    public void ComputeVirtualWindow_MapsTheRowWindowOntoPagedFetches(
        int startIndex, int count, int firstPage, int pageSize, int offset, bool needsSecondPage)
    {
        var window = DataGridListPageBase<WidgetRow>.ComputeVirtualWindow(startIndex, count);

        window.FirstPage.Should().Be(firstPage, "pages are 1-based for the fetch delegate");
        window.PageSize.Should().Be(pageSize);
        window.Offset.Should().Be(offset);
        window.NeedsSecondPage.Should().Be(needsSecondPage);
    }

    private static GridStateVirtualize<WidgetRow> VirtualState(
        int startIndex, int count, string? sortBy = null, bool descending = false)
    {
        var state = new GridStateVirtualize<WidgetRow> { StartIndex = startIndex, Count = count };
        if (sortBy is not null)
        {
            state.SortDefinitions = [new SortDefinition<WidgetRow>(sortBy, descending, 0, row => row.Name)];
        }

        return state;
    }

    private async Task<GridData<WidgetRow>> LoadVirtualizedOnDispatcherAsync(
        IRenderedComponent<TestGridPage> cut,
        GridStateVirtualize<WidgetRow> state,
        Action<Dictionary<string, (string Operator, string Value)>>? additionalFilters = null)
    {
        GridData<WidgetRow>? data = null;
        await cut.InvokeAsync(async () => data = await cut.Instance.LoadVirtualizedAsync(state, additionalFilters));
        return data!;
    }

    // == Virtualization: the VirtualizeServerData funnel ==
    [Fact]
    public async Task LoadVirtualizedServerDataAsync_AlignedWindow_FetchesOnePageAndReturnsIt()
    {
        var cut = Render<TestGridPage>();
        var calls = new List<(int PageNumber, int PageSize)>();
        cut.Instance.Fetch = (_, pageNumber, pageSize, _, _, _) =>
        {
            calls.Add((pageNumber, pageSize));
            return Loaded(40, new WidgetRow(1, "First"), new WidgetRow(2, "Second"), new WidgetRow(3, "Third"));
        };

        var data = await LoadVirtualizedOnDispatcherAsync(cut, VirtualState(startIndex: 3, count: 3));

        calls.Should().ContainSingle("an aligned window is exactly one page")
            .Which.Should().Be((2, 3));
        data.Items.Should().HaveCount(3);
        data.TotalItems.Should().Be(40, "the fetch result carries the unpaginated total");
        cut.Instance.LoadingNow.Should().BeFalse();
        cut.Instance.LoadFailedNow.Should().BeFalse();
        _toast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_UnalignedWindow_FetchesBothPagesAndSlicesToCount()
    {
        // startIndex 4 / count 3 -> page size 3, first page 2 (rows 3-5), offset 1, so the window
        // (rows 4-6) needs page 3 as well and the concatenation is sliced from the second row.
        var cut = Render<TestGridPage>();
        var calls = new List<int>();
        cut.Instance.Fetch = (_, pageNumber, _, _, _, _) =>
        {
            calls.Add(pageNumber);
            return pageNumber == 2
                ? Loaded(40, new WidgetRow(4, "D"), new WidgetRow(5, "E"), new WidgetRow(6, "F"))
                : Loaded(40, new WidgetRow(7, "G"), new WidgetRow(8, "H"), new WidgetRow(9, "I"));
        };

        var data = await LoadVirtualizedOnDispatcherAsync(cut, VirtualState(startIndex: 4, count: 3));

        calls.Should().Equal(2, 3);
        // The concatenated pages are sliced to exactly the requested window.
        data.Items.Select(r => r.Name).Should().Equal("E", "F", "G");
        data.TotalItems.Should().Be(40);
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_AtTheEndOfTheData_ReturnsFewerRowsThanRequested()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, pageNumber, _, _, _, _) => pageNumber == 2
            ? Loaded(7, new WidgetRow(4, "D"), new WidgetRow(5, "E"), new WidgetRow(6, "F"))
            : Loaded(7, new WidgetRow(7, "G"));

        var data = await LoadVirtualizedOnDispatcherAsync(cut, VirtualState(startIndex: 4, count: 3));

        data.Items.Select(r => r.Name).Should().Equal("E", "F", "G");
        data.TotalItems.Should().Be(7);
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_WhenFetchFails_SetsLoadFailedAndReturnsAnEmptyGrid()
    {
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => LoadFailure("The widget service is unavailable.");

        var act = async () => await LoadVirtualizedOnDispatcherAsync(cut, VirtualState(startIndex: 0, count: 10));
        await act.Should().NotThrowAsync();

        var data = await LoadVirtualizedOnDispatcherAsync(cut, VirtualState(startIndex: 0, count: 10));
        data.Items.Should().BeEmpty();
        data.TotalItems.Should().Be(0);
        cut.Instance.LoadFailedNow.Should().BeTrue();
        cut.Instance.LoadingNow.Should().BeFalse("the loading flag must always be reset");
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_AppliesAdditionalFilters()
    {
        var cut = Render<TestGridPage>();
        Dictionary<string, (string Operator, string Value)>? seenFilters = null;
        cut.Instance.Fetch = (filters, _, _, _, _, _) =>
        {
            seenFilters = filters;
            return Loaded(0);
        };

        await LoadVirtualizedOnDispatcherAsync(
            cut,
            VirtualState(startIndex: 0, count: 10),
            additionalFilters: filters => filters["search"] = ("contains", "blue"));

        seenFilters.Should().NotBeNull();
        seenFilters!.Should().ContainKey("search").WhoseValue.Should().Be(("contains", "blue"));
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_MapsSortDefinitionsIntoTheFetchCall()
    {
        var cut = Render<TestGridPage>();
        string? seenColumn = null;
        string? seenDirection = null;
        cut.Instance.Fetch = (_, _, _, sortColumn, sortDirection, _) =>
        {
            seenColumn = sortColumn;
            seenDirection = sortDirection;
            return Loaded(0);
        };

        await LoadVirtualizedOnDispatcherAsync(
            cut,
            VirtualState(startIndex: 0, count: 10, sortBy: "Name", descending: true));

        seenColumn.Should().Be("Name", "GridStateVirtualize carries the same SortDefinitions as GridState");
        seenDirection.Should().Be("desc");
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_WhenFetchCanceled_StaysSilent()
    {
        // Scroll bursts supersede in-flight window fetches constantly, so a cancel toast would fire
        // continuously during ordinary scrolling. The paged funnel still toasts; this one never does.
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => throw new OperationCanceledException();

        var data = await LoadVirtualizedOnDispatcherAsync(cut, VirtualState(startIndex: 0, count: 10));

        data.Items.Should().BeEmpty();
        cut.Instance.LoadFailedNow.Should().BeFalse("a superseded window is not a failure");
        _toast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LoadVirtualizedServerDataAsync_PersistsSortWithoutMirroringPagerStateToTheUrl()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        var cut = Render<TestGridPage>();
        cut.Instance.Fetch = (_, _, _, _, _, _) => Loaded(100, new WidgetRow(1, "First"));

        await LoadVirtualizedOnDispatcherAsync(
            cut,
            VirtualState(startIndex: 40, count: 20, sortBy: "Name", descending: true));

        var saved = Services.GetRequiredService<ListPageStateService>().GetState("/");
        saved.Should().NotBeNull();
        saved!.SortColumn.Should().Be("Name");
        saved.SortDescending.Should().BeTrue();
        saved.Page.Should().Be(0, "a virtualized grid has no page number to remember");
        saved.PageSize.Should().Be(0);
        navigation.Uri.Should().Contain("s=Name").And.Contain("sd=desc");
        navigation.Uri.Should().NotContain("p=").And.NotContain("ps=");
    }

    // == Virtualization: opt-in defaults and the skipped pager machinery ==
    [Fact]
    public void VirtualizeGrid_DefaultsToFalse_WithTheDocumentedHeightAndItemSize()
    {
        var cut = Render<TestGridPage>();

        cut.Instance.VirtualizeGridNow.Should().BeFalse("virtualization is opt-in, never the default");
        cut.Instance.VirtualizedGridHeightNow.Should().Be("70vh");
        cut.Instance.VirtualizedItemSizeNow.Should().Be(52);
    }

    // -- Run 17 O-85: a page restored while the grid's first load is still running is loaded --
    // MudDataGrid's CurrentPage setter starts a load only after its first load completes, so restoring
    // ?p=1 under a slow first load (a page awaiting lookups) left page 1's rows under the page-2 pager.
    // SetSortAsync is gated the same way, so a URL that also carries a sort (the shape that failed) must
    // still reload: applying the sort does not load the restored page.
    [Theory]
    [InlineData("/widgets?p=1&ps=10")]
    [InlineData("/widgets?p=1&ps=10&s=Name&sd=desc")]
    public async Task RestoringAPage_WhileTheGridsFirstLoadIsStillRunning_LoadsThatPage(string url)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var requestedPages = new List<int>();
        var firstLoad = new TaskCompletionSource<GridData<WidgetRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gridCut = Render<MudDataGrid<WidgetRow>>(ps => ps
            .Add(g => g.Columns, builder =>
            {
                builder.OpenComponent<PropertyColumn<WidgetRow, string>>(0);
                builder.AddAttribute(1, nameof(PropertyColumn<,>.Property), (System.Linq.Expressions.Expression<Func<WidgetRow, string>>)(row => row.Name));
                builder.AddAttribute(2, nameof(PropertyColumn<,>.Sortable), true);
                builder.CloseComponent();
            })
            .Add(
            g => g.ServerData,
            (state, _) =>
            {
                requestedPages.Add(state.Page);
                return requestedPages.Count == 1
                    ? firstLoad.Task
                    : Task.FromResult(new GridData<WidgetRow> { Items = [], TotalItems = 30 });
            }));
        var grid = gridCut.Instance;

        Render<GridBackedTestPage>(ps => ps.Add(p => p.Grid, grid));
        firstLoad.SetResult(new GridData<WidgetRow> { Items = [], TotalItems = 30 });

        await gridCut.WaitForAssertionAsync(() => requestedPages.Should().Equal(0, 1));
        grid.CurrentPage.Should().Be(1);
    }

    // -- Store Run 5 D8: a cold deep link's first load runs before the restore --
    // The first-render restore waits behind JS interop round trips (the sessionStorage hydrate first), and
    // the grid's first load starts with its page reset to 0. Under Slow 4G that load rendered page-1 rows
    // under the restored "6-10 of 36" pager and saved the URL without p for seconds.
    private void BlockTheSessionHydrate() =>
        _ = JSInterop.SetupModule("./_content/MMCA.Common.UI/nav-interop.js").Setup<ListPageState?>("sessionGet", _ => true);

    [Fact]
    public async Task DeepLinkedPage_FirstLoadBeforeTheRestore_FetchesAndKeepsTheRestoredPage()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=1&ps=5");
        BlockTheSessionHydrate();
        var cut = Render<TestGridPage>();
        var seenPageNumber = 0;
        cut.Instance.Fetch = (_, pageNumber, _, _, _, _) =>
        {
            seenPageNumber = pageNumber;
            return Loaded(36, new WidgetRow(6, "Sixth"));
        };

        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 5));

        seenPageNumber.Should().Be(2, "the deep link asked for the second page, so its rows are what the restored pager shows");
        navigation.Uri.Should().Contain("p=1", "the first load must not save the page away");
    }

    [Fact]
    public async Task DeepLinkedPage_AfterTheRestoreCompletes_LoadsTheGridsOwnPage()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=1&ps=5");
        var cut = Render<TestGridPage>();
        cut.Instance.RestoreAppliedNow.Should().BeTrue("with interop answering at once, the first-render restore has run");
        var seenPageNumber = 0;
        cut.Instance.Fetch = (_, pageNumber, _, _, _, _) =>
        {
            seenPageNumber = pageNumber;
            return Loaded(36, new WidgetRow(1, "First"));
        };

        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 5));

        seenPageNumber.Should().Be(1, "once the restore is done, a load for page 0 is the user's own choice");
    }

    // -- Store Run 5 O4: a page beyond the last one is clamped to the last page --
    // A hand-typed or stale ?p= past the end came back with no rows but a non-zero total, so the grid
    // showed nothing, a pager like "1-2 of 2" and no empty-state text.
    [Fact]
    public async Task LoadServerDataAsync_PageBeyondTheLast_RefetchesTheLastPage_AndKeepsTheUrlInStep()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=5&ps=10");
        var cut = Render<TestGridPage>();
        var requested = new List<int>();
        cut.Instance.Fetch = (_, pageNumber, _, _, _, _) =>
        {
            requested.Add(pageNumber);
            return pageNumber == 2
                ? Loaded(12, new WidgetRow(11, "Eleventh"), new WidgetRow(12, "Twelfth"))
                : Loaded(12);
        };

        var data = await LoadOnDispatcherAsync(cut, State(page: 5, pageSize: 10));

        requested.Should().Equal(6, 2);
        data.Items.Should().HaveCount(2, "the last page's rows are shown instead of an empty grid");
        data.TotalItems.Should().Be(12);
        cut.Instance.EmptyConfirmedNow.Should().BeFalse();
        cut.Instance.CurrentPageNow.Should().Be(1, "the pager follows the clamped page");
        navigation.Uri.Should().Contain("p=1").And.NotContain("p=5");
    }

    [Fact]
    public async Task LoadServerDataAsync_EmptyFirstPageOfAnEmptyList_DoesNotRefetch()
    {
        var cut = Render<TestGridPage>();
        var requested = new List<int>();
        cut.Instance.Fetch = (_, pageNumber, _, _, _, _) =>
        {
            requested.Add(pageNumber);
            return Loaded(0);
        };

        await LoadOnDispatcherAsync(cut, State(page: 0, pageSize: 10));

        requested.Should().Equal(1);
        cut.Instance.EmptyConfirmedNow.Should().BeTrue();
    }

    [Fact]
    public void RestoreGridState_WhenPaged_RestoresRowsPerPageOntoTheGrid()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=0&ps=50");
        var grid = Render<MudDataGrid<WidgetRow>>().Instance;

        Render<GridBackedTestPage>(ps => ps
            .Add(p => p.Grid, grid)
            .Add(p => p.Virtualize, false));

        grid.RowsPerPage.Should().Be(50, "the paged page restores the saved rows-per-page after first render");
    }

    [Fact]
    public void RestoreGridState_WhenVirtualized_SkipsTheRowsPerPageRestore()
    {
        // Same saved state, same grid: the only difference is the opt-in flag, and it must short-circuit
        // the whole pager-restore block (a virtualized grid renders no pager to restore).
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?p=0&ps=50");
        var grid = Render<MudDataGrid<WidgetRow>>().Instance;

        Render<GridBackedTestPage>(ps => ps
            .Add(p => p.Grid, grid)
            .Add(p => p.Virtualize, true));

        grid.RowsPerPage.Should().Be(10, "MudDataGrid's own default is left untouched");
    }

    // == LocationChanged: an echo of the saved state is not a navigation ==
    private (MudDataGrid<WidgetRow> Grid, Func<int> Fetches) RenderCountingGrid()
    {
        var fetches = 0;
        var grid = Render<MudDataGrid<WidgetRow>>(ps => ps
            .Add(p => p.ServerData, (_, _) =>
            {
                Interlocked.Increment(ref fetches);
                return Task.FromResult(new GridData<WidgetRow> { Items = [], TotalItems = 0 });
            })).Instance;
        return (grid, () => Volatile.Read(ref fetches));
    }

    [Fact]
    public async Task LocationChanged_WhenTheUrlEchoesTheSavedState_DoesNotReloadTheGrid()
    {
        // The writer of a save suppresses its own echo, but a second live instance on the same route
        // hears it unsuppressed. Reloading there saves and rewrites the URL, which the first instance
        // then hears, and the two reload each other without end (MudBlazor 9.12 made the cycle stop
        // terminating on its own). A URL carrying exactly the saved state is that echo: nothing moved.
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets");
        var (grid, fetches) = RenderCountingGrid();
        var cut = Render<GridBackedTestPage>(ps => ps.Add(p => p.Grid, grid));
        var saved = new ListPageState { Page = 0, PageSize = 25, DenseGrid = true };
        Services.GetRequiredService<ListPageStateService>().SaveState("/widgets", saved);
        await cut.InvokeAsync(() => Task.CompletedTask);
        var before = fetches();

        navigation.NavigateTo(ListPageQueryStateService.BuildPath("/widgets", saved));
        await cut.InvokeAsync(() => Task.CompletedTask);
        await cut.InvokeAsync(() => Task.CompletedTask);

        fetches().Should().Be(before, "a URL equal to the saved state is an echo of a save already applied, not a navigation");
    }

    [Fact]
    public async Task LocationChanged_WhenTheUrlMovesOffTheSavedState_ReloadsTheGrid()
    {
        // The guard above must not swallow a real back/forward: there the URL carries an older state
        // than the saved one, so the grid re-reads it.
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets");
        var (grid, fetches) = RenderCountingGrid();
        var cut = Render<GridBackedTestPage>(ps => ps.Add(p => p.Grid, grid));
        Services.GetRequiredService<ListPageStateService>().SaveState("/widgets", new ListPageState { Page = 0, PageSize = 25 });
        await cut.InvokeAsync(() => Task.CompletedTask);
        var before = fetches();

        navigation.NavigateTo(ListPageQueryStateService.BuildPath("/widgets", new ListPageState { Page = 0, PageSize = 50 }));

        await cut.WaitForAssertionAsync(() => fetches().Should().BeGreaterThan(before, "a back/forward to a different state reloads the grid"));
    }

    // == URL sort over the page's default column sort ==
    private MudDataGrid<WidgetRow> RenderGridSortedByNameAscending(List<GridState<WidgetRow>> seen) =>
        Render<MudDataGrid<WidgetRow>>(ps => ps
            .Add(p => p.ServerData, (state, _) =>
            {
                seen.Add(state);
                return Task.FromResult(new GridData<WidgetRow> { Items = [], TotalItems = 0 });
            })
            .Add(p => p.Columns, builder =>
            {
                builder.OpenComponent<PropertyColumn<WidgetRow, string>>(0);
                builder.AddAttribute(1, nameof(PropertyColumn<,>.Property), (System.Linq.Expressions.Expression<Func<WidgetRow, string>>)(row => row.Name));
                builder.AddAttribute(2, nameof(PropertyColumn<,>.InitialDirection), SortDirection.Ascending);
                builder.CloseComponent();
            })).Instance;

    [Fact]
    public void RestoreGridState_WithUrlSort_ReplacesTheDefaultColumnSortOnTheGrid()
    {
        // AC-39: every list page seeds a default column sort, which used to shadow ?s=Name&sd=desc,
        // so a shared link reloaded ascending and the URL was rewritten to the default.
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?s=Name&sd=desc");
        var seen = new List<GridState<WidgetRow>>();
        var grid = RenderGridSortedByNameAscending(seen);
        grid.SortDefinitions["Name"].Descending.Should().BeFalse("the grid starts on its default column sort");

        Render<GridBackedTestPage>(ps => ps.Add(p => p.Grid, grid));

        grid.SortDefinitions.Should().ContainKey("Name").WhoseValue.Descending.Should().BeTrue(
            "the URL sort wins on first load and reaches the header");
        seen[^1].SortDefinitions.Should().ContainSingle().Which.Descending.Should().BeTrue(
            "applying the sort reloads the grid with it");
    }

    [Fact]
    public void RestoreGridState_WithUrlSortOnAnUnknownColumn_KeepsTheDefaultSort()
    {
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/widgets?s=Bogus&sd=desc");
        var grid = RenderGridSortedByNameAscending([]);

        Render<GridBackedTestPage>(ps => ps.Add(p => p.Grid, grid));

        grid.SortDefinitions.Should().ContainSingle().Which.Key.Should().Be("Name");
        grid.SortDefinitions["Name"].Descending.Should().BeFalse("a stale or hand-edited column never overrides the grid");
    }
}
