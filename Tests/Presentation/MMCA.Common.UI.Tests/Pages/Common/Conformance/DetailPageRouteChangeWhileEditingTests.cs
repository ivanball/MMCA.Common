using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Components.PageState;
using MMCA.Common.UI.Pages.Common;

namespace MMCA.Common.UI.Tests.Pages.Common.Conformance;

/// <summary>
/// Moving from one record to another of the same kind reuses the detail page: only its route id changes.
/// An edit open on the first record belongs to that record, so the move must end it, or the second
/// record's address shows the first record's values and Save writes them onto the second record. A reload
/// of the SAME record (a child panel changed it, or another parameter of the page moved) keeps the
/// editor and what the reader typed.
/// </summary>
public sealed class DetailPageRouteChangeWhileEditingTests : BunitTestBase
{
    private const int First = ProbeDetailPageFetch.LoadedId;
    private const int Second = ProbeDetailPageFetch.OtherId;
    private const string Typed = "Typed on the first record";

    private readonly ProbeDetailPageFetch _fetch;
    private readonly List<ProbeRecord> _saved = [];

    public DetailPageRouteChangeWhileEditingTests()
    {
        _fetch = new ProbeDetailPageFetch(Services);
        Answer(First);
        Answer(Second);
    }

    private NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();

    // -- Another record --
    [Fact]
    public async Task AnotherRecord_WhileEditing_OpensInReadModeWithItsOwnValues()
    {
        var cut = await RenderEditingFirstAsync();

        await MoveToAsync(cut, Second);

        EditorValue(cut).Should().BeNull("the edit belonged to the first record");
        cut.Find("h1").TextContent.Should().Be(Name(Second));
        cut.Markup.Should().NotContain(Typed);
    }

    [Fact]
    public async Task AnotherRecord_WhileEditing_IsNeverSavedWithTheFirstRecordsValues()
    {
        var cut = await RenderEditingFirstAsync();
        await MoveToAsync(cut, Second);

        // What a reader does who does not notice the stale form: press Save if the page still offers it.
        foreach (var save in cut.FindAll("#save"))
        {
            await save.ClickAsync(new MouseEventArgs());
        }

        _saved.Should().NotContain(record => record.Id == Second, "nothing was edited on the second record");
    }

    [Fact]
    public async Task AnotherRecord_WhileEditing_IsNotDirty_FromTheStartOfItsLoad()
    {
        var pending = new TaskCompletionSource<Result<ProbeRecord>>();
        var cut = await RenderEditingFirstAsync();
        _fetch.Setup(Second, () => pending.Task);

        await MoveToAsync(cut, Second);

        cut.Instance.Dirty.Should().BeFalse("the reader already answered Leave, so the guard must not ask again while the second record loads");
        pending.SetResult(Result.Success(ProbeDetailPageFetch.Record(Second)));
        await cut.WaitForAssertionAsync(() => cut.Find("h1").TextContent.Should().Be(Name(Second)));
        cut.Instance.Dirty.Should().BeFalse();
    }

    [Fact]
    public async Task AnotherRecord_WithAnUntouchedEditorOpen_OpensInReadMode()
    {
        var cut = await RenderAtAsync(First);
        await cut.Find("#edit").ClickAsync(new MouseEventArgs());

        await MoveToAsync(cut, Second);

        EditorValue(cut).Should().BeNull();
        cut.Find("h1").TextContent.Should().Be(Name(Second));
    }

    [Fact]
    public async Task AnotherRecordThatFailsToLoad_WhileEditing_OpensInReadModeOnRetry()
    {
        var cut = await RenderEditingFirstAsync();
        _fetch.Setup(Second, () => Task.FromResult(Result.Failure<ProbeRecord>(Error.Unexpected("Http.TransportFailure", "blip"))));
        await MoveToAsync(cut, Second);
        cut.Instance.State.Should().Be(DetailLoadState.Failed, "the premise: the second record could not be fetched");

        Answer(Second);
        await cut.InvokeAsync(cut.Instance.ReloadAsync);

        EditorValue(cut).Should().BeNull();
        cut.Find("h1").TextContent.Should().Be(Name(Second));
    }

    [Fact]
    public async Task BackToTheFirstRecord_AfterLeavingItsEdit_OpensInReadModeWithItsStoredValues()
    {
        var cut = await RenderEditingFirstAsync();

        await MoveToAsync(cut, Second);
        await MoveToAsync(cut, First);

        EditorValue(cut).Should().BeNull("Leave discarded the edit");
        cut.Find("h1").TextContent.Should().Be(Name(First));
    }

    // -- The same record: controls --
    [Fact]
    public async Task SameRecordReloaded_WhileEditing_KeepsTheEditorAndWhatWasTyped_OverTheFreshRecord()
    {
        var cut = await RenderEditingFirstAsync();
        _fetch.Setup(First, () => Task.FromResult(Result.Success(new ProbeRecord(First, "Changed by a colleague"))));

        await cut.InvokeAsync(cut.Instance.ReloadAsync);

        EditorValue(cut).Should().Be(Typed, "a reload of the record being edited does not discard the edit");
        cut.Instance.Dirty.Should().BeTrue("the edit is still unsaved");
        cut.Instance.Record!.Name.Should().Be("Changed by a colleague", "the page adopts the reloaded record behind the editor");
    }

    [Fact]
    public async Task SameRecordWhoseReloadFails_WhileEditing_ShowsTheEditorAgainAfterARetry()
    {
        var cut = await RenderEditingFirstAsync();
        _fetch.Setup(First, () => Task.FromResult(Result.Failure<ProbeRecord>(Error.Unexpected("Http.TransportFailure", "blip"))));
        await cut.InvokeAsync(cut.Instance.ReloadAsync);
        EditorValue(cut).Should().BeNull("the failed state replaces the page body");

        Answer(First);
        await cut.InvokeAsync(cut.Instance.ReloadAsync);

        EditorValue(cut).Should().Be(Typed);
        cut.Instance.Dirty.Should().BeTrue();
    }

    [Fact]
    public async Task AnotherParameterOfTheSameRecord_WhileEditing_KeepsTheEditor()
    {
        var cut = await RenderEditingFirstAsync();

        await cut.InvokeAsync(() => Navigation.NavigateTo(Address(First) + "?tab=history"));
        cut.Render(p => p.Add(x => x.Id, First).Add(x => x.Tab, "history"));

        EditorValue(cut).Should().Be(Typed);
        cut.Instance.Dirty.Should().BeTrue();
    }

    [Fact]
    public async Task SameRecord_WhileEditing_SavesWhatWasTyped()
    {
        var cut = await RenderEditingFirstAsync();

        await cut.Find("#save").ClickAsync(new MouseEventArgs());

        _saved.Should().Equal(new ProbeRecord(First, Typed));
    }

    private static string Name(int id) => ProbeDetailPageFetch.Record(id).Name;

    // What the open editor shows, or null in read mode.
    private static string? EditorValue(IRenderedComponent<EditableProbePage> cut) =>
        cut.FindAll("#editor").SingleOrDefault()?.GetAttribute("value");

    private static string Address(int id) => ProbeListPage.DetailHref(id);

    private void Answer(int id) =>
        _fetch.Setup(id, () => Task.FromResult(Result.Success(ProbeDetailPageFetch.Record(id))));

    private async Task<IRenderedComponent<EditableProbePage>> RenderAtAsync(int id)
    {
        Navigation.NavigateTo(Address(id));
        var cut = RenderUnderTest<EditableProbePage>(p => p.Add(x => x.Id, id).Add(x => x.OnSave, _saved.Add));
        await cut.WaitForAssertionAsync(() => cut.Find("h1").TextContent.Should().Be(Name(id)));
        return cut;
    }

    private async Task<IRenderedComponent<EditableProbePage>> RenderEditingFirstAsync()
    {
        var cut = await RenderAtAsync(First);
        await cut.Find("#edit").ClickAsync(new MouseEventArgs());
        await cut.Find("#editor").ChangeAsync(new ChangeEventArgs { Value = Typed });
        cut.Instance.Dirty.Should().BeTrue("the premise: an unsaved edit is open");
        return cut;
    }

    // What the router does for /probes/7 to /probes/42: the address moves and the same page gets the new id.
    private async Task MoveToAsync(IRenderedComponent<EditableProbePage> cut, int id)
    {
        await cut.InvokeAsync(() => Navigation.NavigateTo(Address(id)));
        cut.Render(p => p.Add(x => x.Id, id));
    }

    /// <summary>
    /// A detail page with an inline editor, wired as the consumers wire theirs: it loads when its route id
    /// moved (without calling the base lifecycle method), copies the record into its edit model when an
    /// edit starts, and saves the model under the loaded record's id.
    /// </summary>
    private sealed class EditableProbePage : DetailPageBase
    {
        private int? _loadedId;
        private string _modelName = string.Empty;

        [Parameter]
        public int Id { get; set; }

        [Parameter]
        public string? Tab { get; set; }

        [Parameter]
        public Action<ProbeRecord>? OnSave { get; set; }

        [Inject]
        private IProbeRecordClient Client { get; set; } = default!;

        public ProbeRecord? Record { get; private set; }

        public bool Dirty => IsDirty;

        public DetailLoadState State => LoadState;

        public async Task ReloadAsync()
        {
            await LoadAsync();
            StateHasChanged();
        }

        protected override Task OnParametersSetAsync()
        {
            if (Id == _loadedId)
            {
                return Task.CompletedTask;
            }

            _loadedId = Id;
            return LoadAsync();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (LoadState != DetailLoadState.Loaded || Record is null)
            {
                builder.AddContent(0, LoadState.ToString());
            }
            else if (IsEditing)
            {
                builder.OpenElement(1, "input");
                builder.AddAttribute(2, "id", "editor");
                builder.AddAttribute(3, "value", _modelName);
                builder.AddAttribute(4, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, OnNameChanged));
                builder.CloseElement();
                builder.OpenElement(5, "button");
                builder.AddAttribute(6, "id", "save");
                builder.AddAttribute(7, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, Save));
                builder.CloseElement();
            }
            else
            {
                builder.OpenElement(10, "h1");
                builder.AddContent(11, Record.Name);
                builder.CloseElement();
                builder.OpenElement(12, "button");
                builder.AddAttribute(13, "id", "edit");
                builder.AddAttribute(14, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, StartEditing));
                builder.CloseElement();
            }
        }

        private async Task LoadAsync()
        {
            var (token, generation) = BeginLoad();
            var result = await Client.GetAsync(Id, token);
            if (CompleteLoad(generation, result))
            {
                Record = result.Value;
            }
        }

        private void StartEditing()
        {
            _modelName = Record!.Name;
            BeginEdit();
        }

        private void OnNameChanged(ChangeEventArgs args)
        {
            _modelName = args.Value?.ToString() ?? string.Empty;
            MarkDirty();
        }

        private void Save()
        {
            Record = Record! with { Name = _modelName };
            OnSave?.Invoke(Record);
            EndEdit();
        }
    }
}
