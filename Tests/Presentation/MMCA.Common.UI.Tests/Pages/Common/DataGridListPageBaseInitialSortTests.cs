#pragma warning disable BL0006 // Renderer and RenderBatch: bUnit's renderer is sealed and runs InvokeAsync inline, so the MAUI order needs a renderer of its own.
using System.Linq.Expressions;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Pages.Common;
using MMCA.Common.UI.Services;
using Moq;
using MudBlazor;
using MudBlazor.Services;

namespace MMCA.Common.UI.Tests.Pages.Common;

/// <summary>
/// A list whose default column declares <c>InitialDirection</c> Descending opens newest first on every
/// host. MudBlazor's header cell queues that direction on the dispatcher, and on MAUI a second render
/// resets the cell before the queued call runs, so the grid's own sort came out ascending. These tests pin
/// the correction of a grid's first load, and that it never overrides a sort somebody chose.
/// </summary>
public sealed class DataGridListPageBaseInitialSortTests : BunitTestBase
{
    private const string Route = "/widgets";
    private const string CreatedOnColumn = nameof(WidgetRow.CreatedOn);
    private const string NameColumn = nameof(WidgetRow.Name);

    private static readonly SortSent NewestFirst = new(CreatedOnColumn, "desc");
    private static readonly SortSent OldestFirst = new(CreatedOnColumn, "asc");

    private static readonly BrowserWindowSize PhoneViewport = new() { Width = 390, Height = 844 };
    private static readonly BrowserWindowSize DesktopViewport = new() { Width = 1280, Height = 800 };

    private bool _viewportAnswersAtOnce = true;
    private RecordingPage? _page;

    public DataGridListPageBaseInitialSortTests()
    {
        Services.AddSingleton(Mock.Of<IToastService>());

        var viewport = new Mock<IBrowserViewportService>();
        viewport
            .Setup(v => v.SubscribeAsync(It.IsAny<IBrowserViewportObserver>(), It.IsAny<bool>()))
            .Returns((IBrowserViewportObserver observer, bool _) => _viewportAnswersAtOnce
                ? observer.NotifyBrowserViewportChangeAsync(new BrowserViewportEventArgs(observer.Id, DesktopViewport, Breakpoint.Lg, isImmediate: true))
                : Task.CompletedTask);
        Services.AddSingleton(viewport.Object);

        ConfigureDataGridListPageHost(stubViewport: false);
        Navigation.NavigateTo(Route);
    }

    public sealed record WidgetRow(int Id, string Name, DateTime CreatedOn);

    private NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();

    private ListPageStateService State => Services.GetRequiredService<ListPageStateService>();

    // == The first load of a grid that came out ascending ==
    [Fact]
    public async Task FirstLoad_GridCameOutAscending_SendsTheDeclaredDescendingOnce()
    {
        var grid = RenderAscendingGrid();
        var cut = RenderPageOver(grid);

        await cut.InvokeAsync(grid.ReloadServerData);

        cut.Instance.Sent.Should().Equal([NewestFirst], "one fetch, in the direction the column declares");
        grid.SortDefinitions[CreatedOnColumn].Descending.Should().BeTrue("the header reads its direction from the grid");
        AssertSavedNewestFirst();
    }

    [Fact]
    public async Task FirstVirtualizedLoad_GridCameOutAscending_SendsTheDeclaredDescendingOnce()
    {
        var grid = RenderAscendingGrid();
        var cut = Render<GridBackedPage>(ps => ps
            .Add(p => p.Grid, grid)
            .Add(p => p.Virtualize, true));
        var state = new GridStateVirtualize<WidgetRow>
        {
            StartIndex = 0,
            Count = 10,
            SortDefinitions = [.. grid.SortDefinitions.Values],
        };

        await cut.InvokeAsync(async () => { await cut.Instance.LoadVirtualizedAsync(state); });

        cut.Instance.Sent.Should().Equal([NewestFirst], "one fetch, in the direction the column declares");
        grid.SortDefinitions[CreatedOnColumn].Descending.Should().BeTrue("the next window reads its sort from the grid");
        AssertSavedNewestFirst();
    }

    [Fact]
    public async Task FirstLoad_GridAlreadyDescending_SendsDescendingOnce()
    {
        var cut = Render<GridHostPage>();
        await cut.WaitForAssertionAsync(() => cut.Instance.RestoreApplied.Should().BeTrue());

        cut.Instance.Handed.Should().Equal([true], "on a web host the grid has the right direction by itself");
        cut.Instance.Sent.Should().Equal(NewestFirst);
        HostedGrid(cut).SortDefinitions[CreatedOnColumn].Descending.Should().BeTrue();
        AssertSavedNewestFirst();
    }

    // == The real cause: a dispatcher that queues InvokeAsync ==
    [Fact]
    public async Task FirstLoad_OnADispatcherThatQueues_SendsTheDeclaredDescendingOnce()
    {
        await using var renderer = new QueuedDispatcherRenderer(Services, Services.GetRequiredService<ILoggerFactory>());

        var page = await MountUntilRestoredAsync(renderer);

        renderer.Unhandled.Should().BeEmpty();
        page.Handed.Should().NotBeEmpty();
        page.Handed[0].Should().BeFalse("the precondition: MudBlazor itself hands the first load an ascending sort here");
        page.Sent.Should().Equal([NewestFirst], "one fetch, in the direction the column declares");
        page.RenderedGrid!.SortDefinitions[CreatedOnColumn].Descending.Should().BeTrue();
        AssertSavedNewestFirst();
    }

    [Fact]
    public async Task FirstLoad_OnADispatcherThatQueuesWithAnAscendingAddress_StaysAscending()
    {
        Navigation.NavigateTo(Route + "?s=CreatedOn");
        await using var renderer = new QueuedDispatcherRenderer(Services, Services.GetRequiredService<ILoggerFactory>());

        var page = await MountUntilRestoredAsync(renderer);

        renderer.Unhandled.Should().BeEmpty();
        page.Sent.Should().NotBeEmpty().And.OnlyContain(sort => sort == OldestFirst);
        page.RenderedGrid!.SortDefinitions[CreatedOnColumn].Descending.Should().BeFalse();
        AssertSavedOldestFirst();
    }

    // == A restored sort wins over the default ==
    [Theory]
    [InlineData(CreatedOnColumn, false, true)]
    [InlineData(CreatedOnColumn, false, false)]
    [InlineData(NameColumn, true, true)]
    [InlineData(NameColumn, true, false)]
    public async Task FirstLoad_WithARestoredSort_KeepsTheRestoredSort(string column, bool descending, bool fromTheAddress)
    {
        var restored = new ListPageState { SortColumn = column, SortDescending = descending };
        if (fromTheAddress)
        {
            Navigation.NavigateTo(ListPageQueryStateService.BuildPath(Route, restored));
        }
        else
        {
            State.SaveState(Route, restored);
        }

        var cut = Render<GridHostPage>();
        await cut.WaitForAssertionAsync(() => cut.Instance.RestoreApplied.Should().BeTrue());

        var expected = new SortSent(column, descending ? "desc" : "asc");
        cut.Instance.Sent.Should().NotBeEmpty().And.OnlyContain(sort => sort == expected);
        HostedGrid(cut).SortDefinitions.Should().ContainSingle().Which.Key.Should().Be(column);
        HostedGrid(cut).SortDefinitions[column].Descending.Should().Be(descending);
        State.GetState(Route)!.SortColumn.Should().Be(column);
        State.GetState(Route)!.SortDescending.Should().Be(descending);
    }

    // A grid that mounts after the first-render setup gets the restored sort in the page's after-render,
    // which runs BEFORE the grid's own after-render starts its first load. That load then carries a sort
    // somebody chose, with no restore pending any more.
    [Fact]
    public async Task FirstLoad_OfAGridMountedAfterTheRestore_KeepsTheAscendingAddress()
    {
        _viewportAnswersAtOnce = false;
        Navigation.NavigateTo(Route + "?s=CreatedOn");
        var cut = Render<GridHostPage>(ps => ps.Add(p => p.WaitsForLayout, true));
        await cut.WaitForAssertionAsync(() => cut.Instance.RestoreApplied.Should().BeTrue());
        cut.Instance.Sent.Should().BeEmpty("the precondition: no grid has mounted yet");

        await NotifyAsync(cut, DesktopViewport, Breakpoint.Lg);
        await cut.WaitForAssertionAsync(() => cut.Instance.Sent.Should().NotBeEmpty());

        cut.Instance.Sent.Should().OnlyContain(sort => sort == OldestFirst, "the address asks for ascending");
        HostedGrid(cut).SortDefinitions[CreatedOnColumn].Descending.Should().BeFalse();
        AssertSavedOldestFirst();
    }

    [Fact]
    public async Task FirstLoad_OfTheGridCreatedOnWidening_KeepsTheUsersAscendingSort()
    {
        var cut = Render<GridHostPage>();
        await cut.WaitForAssertionAsync(() => cut.Instance.RestoreApplied.Should().BeTrue());
        var firstGrid = HostedGrid(cut);
        await SortAscendingAsync(cut, firstGrid);
        AssertSavedOldestFirst();

        await NotifyAsync(cut, PhoneViewport, Breakpoint.Xs);
        cut.FindComponents<MudDataGrid<WidgetRow>>().Should().BeEmpty("the phone shows no grid");
        var before = cut.Instance.Sent.Count;
        await NotifyAsync(cut, DesktopViewport, Breakpoint.Lg);
        await cut.WaitForAssertionAsync(() => cut.Instance.Sent.Count.Should().BeGreaterThan(before));

        HostedGrid(cut).Should().NotBeSameAs(firstGrid, "widening creates a new grid");
        cut.Instance.Sent.Skip(before).Should().OnlyContain(sort => sort == OldestFirst, "the user sorted ascending before narrowing");
        HostedGrid(cut).SortDefinitions[CreatedOnColumn].Descending.Should().BeFalse();
        AssertSavedOldestFirst();
    }

    // == Only the first load of each grid ==
    [Fact]
    public async Task LaterLoad_WhenTheUserSortsAscending_SendsAscending()
    {
        var grid = RenderAscendingGrid();
        var cut = RenderPageOver(grid);
        await cut.InvokeAsync(grid.ReloadServerData);

        await SortAscendingAsync(cut, grid);

        cut.Instance.Sent.Should().Equal(NewestFirst, OldestFirst);
        grid.SortDefinitions[CreatedOnColumn].Descending.Should().BeFalse("the user's choice stays on the header");
        AssertSavedOldestFirst();
    }

    [Fact]
    public async Task FirstLoad_OfASecondGridOnTheSamePage_IsCorrectedAgain()
    {
        var firstGrid = RenderAscendingGrid();
        var cut = RenderPageOver(firstGrid);
        await cut.InvokeAsync(firstGrid.ReloadServerData);
        var secondGrid = RenderAscendingGrid();
        var before = cut.Instance.Sent.Count;

        cut.Render(ps => ps.Add(p => p.Grid, secondGrid));
        await cut.InvokeAsync(secondGrid.ReloadServerData);

        cut.Instance.Sent.Skip(before).Should().NotBeEmpty().And.OnlyContain(sort => sort == NewestFirst);
        secondGrid.SortDefinitions[CreatedOnColumn].Descending.Should().BeTrue();
    }

    // == Left alone ==
    [Theory]
    [InlineData(false, "asc")]
    [InlineData(true, "desc")]
    public async Task FirstLoad_SortedByAColumnWithNoInitialDirection_IsLeftAlone(bool descending, string expected)
    {
        var grid = RenderGrid();
        grid.SortDefinitions.Clear();
        grid.SortDefinitions[NameColumn] = new SortDefinition<WidgetRow>(NameColumn, descending, 0, row => row.Name);
        var cut = RenderPageOver(grid);

        await cut.InvokeAsync(grid.ReloadServerData);

        cut.Instance.Sent.Should().Equal(new SortSent(NameColumn, expected));
        grid.SortDefinitions.Should().ContainSingle().Which.Key.Should().Be(NameColumn, "the default column is not put back");
        grid.SortDefinitions[NameColumn].Descending.Should().Be(descending);
    }

    [Fact]
    public async Task FirstLoad_OnAPageWithNoGridRef_IsLeftAlone()
    {
        var grid = RenderAscendingGrid();
        var cut = RenderPageOver(grid: null);

        await cut.InvokeAsync(grid.ReloadServerData);

        cut.Instance.Sent.Should().Equal(OldestFirst);
        grid.SortDefinitions[CreatedOnColumn].Descending.Should().BeFalse("the page cannot reach a grid it does not expose");
    }

    private void AssertSavedNewestFirst()
    {
        var saved = State.GetState(Route);
        saved.Should().NotBeNull();
        saved.SortColumn.Should().Be(CreatedOnColumn);
        saved.SortDescending.Should().BeTrue();
        Navigation.Uri.Should().Contain("s=CreatedOn").And.Contain("sd=desc");
    }

    private void AssertSavedOldestFirst()
    {
        var saved = State.GetState(Route);
        saved.Should().NotBeNull();
        saved.SortColumn.Should().Be(CreatedOnColumn);
        saved.SortDescending.Should().BeFalse();
        Navigation.Uri.Should().Contain("s=CreatedOn").And.NotContain("sd=");
    }

    private static void AddColumns(RenderTreeBuilder builder)
    {
        builder.OpenComponent<PropertyColumn<WidgetRow, DateTime>>(0);
        builder.AddAttribute(1, nameof(PropertyColumn<,>.Property), (Expression<Func<WidgetRow, DateTime>>)(row => row.CreatedOn));
        builder.AddAttribute(2, nameof(PropertyColumn<,>.InitialDirection), SortDirection.Descending);
        builder.CloseComponent();
        builder.OpenComponent<PropertyColumn<WidgetRow, string>>(3);
        builder.AddAttribute(4, nameof(PropertyColumn<,>.Property), (Expression<Func<WidgetRow, string>>)(row => row.Name));
        builder.CloseComponent();
    }

    // A grid outside the page: it loads nothing through the page until a test asks it to, so the page's
    // first load of it is the one the test starts.
    private MudDataGrid<WidgetRow> RenderGrid() =>
        Render<MudDataGrid<WidgetRow>>(ps => ps
            .Add(p => p.ServerData, (state, _) => _page is null
                ? Task.FromResult(new GridData<WidgetRow> { Items = [], TotalItems = 0 })
                : _page.LoadAsync(state))
            .Add(p => p.Columns, builder => AddColumns(builder))).Instance;

    // What the MAUI dispatcher leaves on the grid, set by hand because bUnit runs InvokeAsync inline.
    // FirstLoad_OnADispatcherThatQueues_SendsTheDeclaredDescendingOnce gets there through MudBlazor.
    private MudDataGrid<WidgetRow> RenderAscendingGrid()
    {
        var page = _page;
        _page = null;
        var grid = RenderGrid();
        _page = page;
        grid.SortDefinitions[CreatedOnColumn] = grid.SortDefinitions[CreatedOnColumn] with { Descending = false };
        return grid;
    }

    private IRenderedComponent<GridBackedPage> RenderPageOver(MudDataGrid<WidgetRow>? grid)
    {
        var cut = Render<GridBackedPage>(ps => ps.Add(p => p.Grid, grid));
        cut.Instance.Sent.Should().BeEmpty("the precondition: the page has not loaded yet");
        _page = cut.Instance;
        return cut;
    }

    private static MudDataGrid<WidgetRow> HostedGrid(IRenderedComponent<GridHostPage> cut) =>
        cut.FindComponent<MudDataGrid<WidgetRow>>().Instance;

    // The call MudBlazor's header cell makes when the user clicks it to ascending.
    private static Task SortAscendingAsync<TPage>(IRenderedComponent<TPage> cut, MudDataGrid<WidgetRow> grid)
        where TPage : IComponent =>
        cut.InvokeAsync(() => grid.SetSortAsync(CreatedOnColumn, SortDirection.Ascending, static row => row.CreatedOn));

    private static Task NotifyAsync(IRenderedComponent<GridHostPage> cut, BrowserWindowSize size, Breakpoint breakpoint) =>
        cut.InvokeAsync(() => cut.Instance.NotifyBrowserViewportChangeAsync(
            new BrowserViewportEventArgs(Guid.NewGuid(), size, breakpoint)));

    private static async Task<GridHostPage> MountUntilRestoredAsync(QueuedDispatcherRenderer renderer)
    {
        var page = await renderer.MountAsync();
        for (var attempt = 0; attempt < 250; attempt++)
        {
            if (await renderer.Dispatcher.InvokeAsync(() => page.RestoreApplied && page.CompletedLoads > 0))
            {
                break;
            }

            await Task.Delay(20, Xunit.TestContext.Current.CancellationToken);
        }

        page.RestoreApplied.Should().BeTrue("the first-render setup must have finished");
        page.CompletedLoads.Should().BePositive("the grid must have loaded");
        return page;
    }

    private sealed record SortSent(string? Column, string? Direction);

    private abstract class RecordingPage : DataGridListPageBase<WidgetRow>
    {
        /// <summary>The sort each fetch sent.</summary>
        public List<SortSent> Sent { get; } = [];

        /// <summary>Whether the sort the grid handed each paged load was descending; null when it handed none.</summary>
        public List<bool?> Handed { get; } = [];

        public int CompletedLoads { get; private set; }

        public bool RestoreApplied { get; private set; }

        protected override string Title => "Widgets";

        public async Task<GridData<WidgetRow>> LoadAsync(GridState<WidgetRow> state)
        {
            Handed.Add(state.SortDefinitions.FirstOrDefault()?.Descending);
            var data = await LoadServerDataAsync(state, (_, _, _, column, direction, _) => Fetch(column, direction));
            CompletedLoads++;
            return data;
        }

        public Task<GridData<WidgetRow>> LoadVirtualizedAsync(GridStateVirtualize<WidgetRow> state) =>
            LoadVirtualizedServerDataAsync(state, (_, _, _, column, direction, _) => Fetch(column, direction));

        protected override Task OnRestoredStateAppliedAsync(bool needsReload)
        {
            RestoreApplied = true;
            return Task.CompletedTask;
        }

        private Task<Result<(IReadOnlyList<WidgetRow> Items, int TotalItems)>> Fetch(string? column, string? direction)
        {
            Sent.Add(new SortSent(column, direction));
            return Task.FromResult(Result.Success<(IReadOnlyList<WidgetRow> Items, int TotalItems)>(([], 0)));
        }
    }

    /// <summary>A page over a grid the test rendered, so the test decides when its first load runs.</summary>
    private sealed class GridBackedPage : RecordingPage
    {
        [Parameter] public MudDataGrid<WidgetRow>? Grid { get; set; }

        [Parameter] public bool Virtualize { get; set; }

        protected override MudDataGrid<WidgetRow>? GridRef => Grid;

        protected override bool VirtualizeGrid => Virtualize;
    }

    /// <summary>
    /// A page that renders its own grid, as a list page does, so the grid's first load and the page's
    /// first-render setup run in their real order.
    /// </summary>
    private sealed class GridHostPage : RecordingPage
    {
        /// <summary>Holds the grid back until the viewport answers, as <c>ListPageShell</c> does.</summary>
        [Parameter] public bool WaitsForLayout { get; set; }

        /// <summary>Awaits once while initializing, as a page that loads its lookups does, which renders it twice.</summary>
        [Parameter] public bool AwaitsLookups { get; set; }

        public MudDataGrid<WidgetRow>? RenderedGrid { get; private set; }

        protected override MudDataGrid<WidgetRow>? GridRef => IsMobile ? null : RenderedGrid;

        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            if (AwaitsLookups)
            {
                await Task.Yield();
            }
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (IsMobile || WaitsForLayout && !IsLayoutKnown)
            {
                return;
            }

            builder.OpenComponent<MudDataGrid<WidgetRow>>(0);
            builder.AddComponentParameter(1, nameof(MudDataGrid<>.ServerData), (Func<GridState<WidgetRow>, CancellationToken, Task<GridData<WidgetRow>>>)((state, _) => LoadAsync(state)));
            builder.AddComponentParameter(2, nameof(MudDataGrid<>.Columns), (RenderFragment)AddColumns);
            builder.AddComponentReferenceCapture(3, grid => RenderedGrid = (MudDataGrid<WidgetRow>)grid);
            builder.CloseComponent();
        }
    }

    /// <summary>
    /// The two things a MAUI WebView host does that bUnit does not: InvokeAsync is always queued, and a
    /// render batch is acknowledged later, so after-render work runs behind whatever that render queued.
    /// </summary>
    private sealed class QueuedDispatcherRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : Renderer(services, loggerFactory)
    {
        public List<Exception> Unhandled { get; } = [];

        public override Dispatcher Dispatcher { get; } = new QueuedDispatcher();

        protected override RendererInfo RendererInfo { get; } = new("WebView", isInteractive: true);

        public async Task<GridHostPage> MountAsync()
        {
            var page = await Dispatcher.InvokeAsync(() => (GridHostPage)InstantiateComponent(typeof(GridHostPage)));
            var parameters = ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(GridHostPage.AwaitsLookups)] = true });
            await Dispatcher.InvokeAsync(() => RenderRootComponentAsync(AssignRootComponentId(page), parameters));
            return page;
        }

        protected override void HandleException(Exception exception) => Unhandled.Add(exception);

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => AcknowledgeLaterAsync();

        private static async Task AcknowledgeLaterAsync() => await Task.Yield();
    }

    /// <summary>
    /// The default dispatcher, except that a call made while on it waits its turn (Task.Yield posts to
    /// the renderer's own synchronization context, which runs its work in order) instead of running inline.
    /// </summary>
    private sealed class QueuedDispatcher : Dispatcher
    {
        private readonly Dispatcher _inner = CreateDefault();

        public override bool CheckAccess() => _inner.CheckAccess();

        public override Task InvokeAsync(Action workItem) =>
            CheckAccess() ? QueueActionAsync(workItem) : _inner.InvokeAsync(workItem);

        public override Task InvokeAsync(Func<Task> workItem) =>
            CheckAccess() ? QueueTaskAsync(workItem) : _inner.InvokeAsync(workItem);

        public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem) =>
            CheckAccess() ? QueueResultAsync(workItem) : _inner.InvokeAsync(workItem);

        public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem) =>
            CheckAccess() ? QueueTaskResultAsync(workItem) : _inner.InvokeAsync(workItem);

        private static async Task QueueActionAsync(Action workItem)
        {
            await Task.Yield();
            workItem();
        }

        private static async Task QueueTaskAsync(Func<Task> workItem)
        {
            await Task.Yield();
            await workItem();
        }

        private static async Task<TResult> QueueResultAsync<TResult>(Func<TResult> workItem)
        {
            await Task.Yield();
            return workItem();
        }

        private static async Task<TResult> QueueTaskResultAsync<TResult>(Func<Task<TResult>> workItem)
        {
            await Task.Yield();
            return await workItem();
        }
    }
}
