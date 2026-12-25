using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Forms;
using MMCA.Common.UI.Components.PageState;
using MMCA.Common.UI.Pages.Common;
using Moq;
using MudBlazor;

namespace MMCA.Common.UI.Tests.Pages.Common.Details;

/// <summary>
/// Tests for <see cref="EditableDetailPageBase{TRecord, TIdentifierType}"/>: the load, edit, save and
/// delete script an admin detail page runs around its own fields. A committed save whose reload fails
/// ends the edit and leaves the page stale, so the next edit reads the record again first.
/// </summary>
public sealed class EditableDetailPageBaseTests : BunitTestBase
{
    private const int WidgetId = 7;
    private const string DeleteButton = "[data-testid=delete]";

    private readonly Mock<IEntityService<WidgetDTO, int>> _service = new();
    private readonly Mock<IToastService> _toast = new();
    private readonly Mock<IAppDialogService> _dialogs = new();

    public EditableDetailPageBaseTests()
    {
        Services.AddSingleton(_service.Object);
        Services.AddSingleton(_toast.Object);
        Services.AddSingleton(_dialogs.Object);
        Reads(WidgetId, Result.Success(Widget("Stored")));
    }

    // == Load ==
    [Fact]
    public void Load_AdoptsTheRecord_AndRunsThePagesOwnReadsAfterIt()
    {
        var page = RenderPage().Instance;

        page.Shown!.Name.Should().Be("Stored");
        page.State.Should().Be(DetailLoadState.Loaded);
        page.LoadedNames.Should().Equal("Stored");
    }

    [Fact]
    public void Load_ReadsAgainOnlyWhenTheRouteNamesAnotherRecord()
    {
        Reads(8, Result.Success(Widget("Other", id: 8)));
        var cut = RenderPage();

        cut.Render(p => p.Add(x => x.Id, WidgetId));
        cut.Render(p => p.Add(x => x.Id, 8));

        ReadsOf(WidgetId, Times.Once());
        ReadsOf(8, Times.Once());
        cut.Instance.Shown!.Name.Should().Be("Other");
    }

    [Fact]
    public void Load_OfAMissingRecord_HoldsNoRecord()
    {
        Reads(8, Result.Failure<WidgetDTO>(Error.NotFound));
        var cut = RenderPage();

        cut.Render(p => p.Add(x => x.Id, 8));

        cut.Instance.State.Should().Be(DetailLoadState.NotFound);
        cut.Instance.Shown.Should().BeNull("the record of the previous route must not stay behind");
    }

    [Fact]
    public async Task ALateAnswerForTheRecordLeft_ChangesNothing()
    {
        var late = new TaskCompletionSource<Result<WidgetDTO>>();
        _service.Setup(x => x.GetByIdAsync(WidgetId, It.IsAny<bool>(), It.IsAny<CancellationToken>())).Returns(late.Task);
        Reads(8, Result.Success(Widget("Other", id: 8)));
        var cut = RenderPage();
        cut.Render(p => p.Add(x => x.Id, 8));

        await cut.InvokeAsync(() => late.SetResult(Result.Success(Widget("Late"))));

        cut.Instance.Shown!.Name.Should().Be("Other");
        cut.Instance.LoadedNames.Should().Equal("Other");
    }

    // == Edit ==
    [Fact]
    public async Task StartEditing_CopiesTheRecordIntoTheForm_WithoutReadingAgain()
    {
        var cut = RenderPage();

        await RunAsync(cut, page => page.StartEditAsync());

        cut.Instance.Editing.Should().BeTrue();
        cut.Instance.EditedName.Should().Be("Stored");
        ReadsOf(WidgetId, Times.Once());
    }

    // == Save ==
    [Fact]
    public async Task Save_PostsTheEdit_ShowsTheReloadedRecord_AndEndsTheEdit()
    {
        var cut = await EditingAsync("Edited");
        Updates(Result.Success());
        Reads(WidgetId, Result.Success(Widget("Edited")));

        await RunAsync(cut, page => page.SaveEditAsync());

        _service.Verify(x => x.UpdateAsync(It.Is<WidgetDTO>(w => w.Id == WidgetId && w.Name == "Edited"), It.IsAny<CancellationToken>()), Times.Once);
        cut.Instance.Shown!.Name.Should().Be("Edited");
        cut.Instance.SavedNames.Should().Equal("Edited");
        cut.Instance.Editing.Should().BeFalse();
        cut.Instance.Saving.Should().BeFalse();
        _toast.Verify(x => x.Success("Snackbar.Updated"), Times.Once);
    }

    [Fact]
    public async Task Save_OfAnInvalidForm_WarnsAndSendsNothing()
    {
        var cut = await EditingAsync(string.Empty);

        await RunAsync(cut, page => page.SaveEditAsync());

        NothingSent();
        cut.Instance.Editing.Should().BeTrue();
        _toast.Verify(x => x.Warning(ErrorMessages.ValidationError), Times.Once);
    }

    [Fact]
    public async Task Save_StoppedByThePagesOwnCheck_WarnsWithItsMessage()
    {
        var cut = await EditingAsync("Edited");
        cut.Instance.CheckMessage = "The end is before the start.";

        await RunAsync(cut, page => page.SaveEditAsync());

        NothingSent();
        cut.Instance.Editing.Should().BeTrue();
        _toast.Verify(x => x.Warning("The end is before the start."), Times.Once);
    }

    [Fact]
    public async Task Save_ThatTheServerRefuses_KeepsTheEditOpen()
    {
        var cut = await EditingAsync("Edited");
        Updates(Result.Failure(Error.Conflict("Widget.Taken", "taken")));

        await RunAsync(cut, page => page.SaveEditAsync());

        cut.Instance.Editing.Should().BeTrue();
        cut.Instance.Saving.Should().BeFalse();
        _toast.Verify(x => x.Success(It.IsAny<string>()), Times.Never);
        ReadsOf(WidgetId, Times.Once());
    }

    [Fact]
    public async Task ASecondSave_WhileTheFirstRuns_IsIgnored()
    {
        var cut = await EditingAsync("Edited");
        var answer = new TaskCompletionSource<Result>();
        _service.Setup(x => x.UpdateAsync(It.IsAny<WidgetDTO>(), It.IsAny<CancellationToken>())).Returns(answer.Task);

        var first = cut.InvokeAsync(() => cut.Instance.SaveEditAsync());
        await RunAsync(cut, page => page.SaveEditAsync());
        answer.SetResult(Result.Success());
        await first;

        _service.Verify(x => x.UpdateAsync(It.IsAny<WidgetDTO>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACommittedSaveWhoseReloadFails_EndsTheEdit_AndTheNextEditReadsFirst()
    {
        var cut = await EditingAsync("Edited");
        Updates(Result.Success());
        Reads(WidgetId, Result.Failure<WidgetDTO>(Error.Unexpected("Http.Timeout", "slow")));

        await RunAsync(cut, page => page.SaveEditAsync());

        cut.Instance.Editing.Should().BeFalse("the write is done");
        cut.Instance.Shown!.Name.Should().Be("Stored");
        _toast.Verify(x => x.Warning("Snackbar.SavedRefreshFailed"), Times.Once);
        _toast.Verify(x => x.Success(It.IsAny<string>()), Times.Never);

        Reads(WidgetId, Result.Success(Widget("Edited")));
        await RunAsync(cut, page => page.StartEditAsync());

        cut.Instance.EditedName.Should().Be("Edited", "a stale page reads the record again before it edits it");
        cut.Instance.Editing.Should().BeTrue();
    }

    [Fact]
    public async Task AStalePageWhoseRereadFails_OpensNoEditor()
    {
        var cut = await EditingAsync("Edited");
        Updates(Result.Success());
        Reads(WidgetId, Result.Failure<WidgetDTO>(Error.Unexpected("Http.Timeout", "slow")));
        await RunAsync(cut, page => page.SaveEditAsync());

        await RunAsync(cut, page => page.StartEditAsync());

        cut.Instance.Editing.Should().BeFalse();
    }

    [Fact]
    public async Task ASaveWhoseRecordIsGoneOnTheReload_ShowsNotFound()
    {
        var cut = await EditingAsync("Edited");
        Updates(Result.Success());
        Reads(WidgetId, Result.Failure<WidgetDTO>(Error.NotFound));

        await RunAsync(cut, page => page.SaveEditAsync());

        cut.Instance.State.Should().Be(DetailLoadState.NotFound);
        cut.Instance.Shown.Should().BeNull();
        cut.Instance.Editing.Should().BeFalse();
        _toast.Verify(x => x.Success("Snackbar.Updated"), Times.Once);
    }

    /// <summary>
    /// The update of the record left commits at the moment the reader opens another one: the answer
    /// belongs to a page that is gone, so it neither reads nor shows anything.
    /// </summary>
    [Fact]
    public async Task ASaveAnsweredAfterTheRecordChanged_LeavesTheNextRecordAlone()
    {
        Reads(8, Result.Success(Widget("Other", id: 8)));
        var cut = await EditingAsync("Edited");
        var answer = new TaskCompletionSource<Result>();
        _service.Setup(x => x.UpdateAsync(It.IsAny<WidgetDTO>(), It.IsAny<CancellationToken>())).Returns(answer.Task);
        var save = cut.InvokeAsync(() => cut.Instance.SaveEditAsync());

        cut.Render(p => p.Add(x => x.Id, 8));
        answer.SetResult(Result.Success());
        await save;

        cut.Instance.Shown!.Name.Should().Be("Other");
        cut.Instance.Saving.Should().BeFalse();
        ReadsOf(WidgetId, Times.Once());
        _toast.VerifyNoOtherCalls();
    }

    // == Delete ==
    [Fact]
    public async Task Delete_AfterTheConfirmation_DeletesAndGoesToTheList()
    {
        Confirms(true);
        _service.Setup(x => x.DeleteAsync(WidgetId, It.IsAny<CancellationToken>())).ReturnsAsync(Result.Success());
        var cut = RenderPage();

        await RunAsync(cut, page => page.DeleteAsync());

        _toast.Verify(x => x.Success("Snackbar.Deleted"), Times.Once);
        Services.GetRequiredService<BunitNavigationManager>().History.Should().ContainSingle().Which.Uri.Should().Be("/widgets");
    }

    [Fact]
    public async Task Delete_NotConfirmed_DoesNothing()
    {
        Confirms(false);
        var cut = RenderPage();

        await RunAsync(cut, page => page.DeleteAsync());

        _service.Verify(x => x.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_ThatTheServerRefuses_StaysOnThePage()
    {
        Confirms(true);
        _service.Setup(x => x.DeleteAsync(WidgetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Conflict("Widget.InUse", "in use")));
        var cut = RenderPage();

        await RunAsync(cut, page => page.DeleteAsync());

        Services.GetRequiredService<BunitNavigationManager>().History.Should().BeEmpty();
        _toast.Verify(x => x.Success(It.IsAny<string>()), Times.Never);
    }

    // == The page is busy while it deletes ==
    // The confirmation is answered later, as a person answers it: by then the click's own render is over,
    // so the page has to ask for the one that disables the button.
    [Fact]
    public async Task Delete_WhileItRuns_DisablesThePagesButtons_AndARefusalEnablesThemAgain()
    {
        var (confirmation, delete) = PendingDelete();
        var cut = RenderPage();
        var click = cut.Find(DeleteButton).ClickAsync(new MouseEventArgs());
        cut.Find(DeleteButton).HasAttribute("disabled").Should().BeFalse("nothing was sent yet");

        await cut.InvokeAsync(() => confirmation.SetResult(true));

        await cut.WaitForAssertionAsync(() => cut.Find(DeleteButton).HasAttribute("disabled").Should().BeTrue("the delete is on its way"));
        await cut.InvokeAsync(() => delete.SetResult(Result.Failure(Error.Conflict("Widget.InUse", "In use."))));
        await click;
        await cut.WaitForAssertionAsync(() => cut.Find(DeleteButton).HasAttribute("disabled").Should().BeFalse("the record is still there"));
        cut.Instance.Saving.Should().BeFalse();
    }

    [Fact]
    public async Task ASecondDelete_WhileTheFirstRuns_AsksAndSendsNothing()
    {
        var (confirmation, delete) = PendingDelete();
        var cut = RenderPage();
        var first = RunAsync(cut, page => page.DeleteAsync());
        await cut.InvokeAsync(() => confirmation.SetResult(true));

        var second = RunAsync(cut, page => page.DeleteAsync());
        await cut.InvokeAsync(() => delete.TrySetResult(Result.Success()));
        await Task.WhenAll(first, second);

        DeletesSent(Times.Once());
        _dialogs.Invocations.Should().ContainSingle("the question was answered once");
        _toast.Verify(x => x.Success("Snackbar.Deleted"), Times.Once);
    }

    [Fact]
    public async Task ADelete_WhileASaveRuns_AsksAndSendsNothing()
    {
        Confirms(true);
        var update = new TaskCompletionSource<Result>();
        _service.Setup(x => x.UpdateAsync(It.IsAny<WidgetDTO>(), It.IsAny<CancellationToken>())).Returns(update.Task);
        _service.Setup(x => x.DeleteAsync(WidgetId, It.IsAny<CancellationToken>())).ReturnsAsync(Result.Success());
        var cut = await EditingAsync("Edited");
        var save = RunAsync(cut, page => page.SaveEditAsync());

        await RunAsync(cut, page => page.DeleteAsync());
        await cut.InvokeAsync(() => update.SetResult(Result.Success()));
        await save;

        DeletesSent(Times.Never());
        _dialogs.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ASave_WhileADeleteRuns_SendsNothing()
    {
        var (confirmation, delete) = PendingDelete();
        Updates(Result.Success());
        var cut = await EditingAsync("Edited");
        var deleting = RunAsync(cut, page => page.DeleteAsync());
        await cut.InvokeAsync(() => confirmation.SetResult(true));

        await RunAsync(cut, page => page.SaveEditAsync());
        await cut.InvokeAsync(() => delete.SetResult(Result.Success()));
        await deleting;

        NothingSent();
    }

    // Control: a person who says no can press the button again.
    [Fact]
    public async Task ADeleteNotConfirmed_LeavesTheButtonsEnabled()
    {
        var (confirmation, _) = PendingDelete();
        var cut = RenderPage();
        var click = cut.Find(DeleteButton).ClickAsync(new MouseEventArgs());

        await cut.InvokeAsync(() => confirmation.SetResult(false));
        await click;

        cut.Find(DeleteButton).HasAttribute("disabled").Should().BeFalse();
        DeletesSent(Times.Never());
    }

    private static WidgetDTO Widget(string name, int id = WidgetId) => new() { Id = id, Name = name };

    private static Task RunAsync(IRenderedComponent<WidgetPage> cut, Func<WidgetPage, Task> action) =>
        cut.InvokeAsync(() => action(cut.Instance));

    private IRenderedComponent<WidgetPage> RenderPage() => Render<WidgetPage>(p => p.Add(x => x.Id, WidgetId));

    private async Task<IRenderedComponent<WidgetPage>> EditingAsync(string name)
    {
        var cut = RenderPage();
        await RunAsync(cut, page => page.StartEditAsync());
        cut.Instance.EditedName = name;
        cut.Render();
        return cut;
    }

    private void Reads(int id, Result<WidgetDTO> answer) =>
        _service.Setup(x => x.GetByIdAsync(id, It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(answer);

    private void ReadsOf(int id, Times times) =>
        _service.Verify(x => x.GetByIdAsync(id, true, It.IsAny<CancellationToken>()), times);

    private void Updates(Result answer) =>
        _service.Setup(x => x.UpdateAsync(It.IsAny<WidgetDTO>(), It.IsAny<CancellationToken>())).ReturnsAsync(answer);

    private void NothingSent() =>
        _service.Verify(x => x.UpdateAsync(It.IsAny<WidgetDTO>(), It.IsAny<CancellationToken>()), Times.Never);

    private void DeletesSent(Times times) =>
        _service.Verify(x => x.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), times);

    /// <summary>A confirmation and a delete that the test answers when it wants to.</summary>
    private (TaskCompletionSource<bool> Confirmation, TaskCompletionSource<Result> Delete) PendingDelete()
    {
        var confirmation = new TaskCompletionSource<bool>();
        var delete = new TaskCompletionSource<Result>();
        _dialogs.Setup(x => x.ConfirmAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<string>()))
            .Returns(confirmation.Task);
        _service.Setup(x => x.DeleteAsync(WidgetId, It.IsAny<CancellationToken>())).Returns(delete.Task);
        return (confirmation, delete);
    }

    private void Confirms(bool answer) =>
        _dialogs.Setup(x => x.ConfirmAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<string>()))
            .ReturnsAsync(answer);

    public sealed record WidgetDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public required string Name { get; init; }
    }

    private sealed class WidgetPage : EditableDetailPageBase<WidgetDTO, int>
    {
        [Inject] private IEntityService<WidgetDTO, int> Widgets { get; set; } = default!;

        public string EditedName { get; set; } = string.Empty;

        public string? CheckMessage { get; set; }

        public List<string> LoadedNames { get; } = [];

        public List<string> SavedNames { get; } = [];

        public WidgetDTO? Shown => Record;

        public DetailLoadState State => LoadState;

        public bool Editing => IsEditing;

        public bool Saving => IsSaving;

        protected override IEntityService<WidgetDTO, int> Service => Widgets;

        protected override IStringLocalizer Localizer { get; } = new KeyLocalizer();

        protected override string ListPath => "/widgets";

        public Task StartEditAsync() => StartEditingAsync();

        public Task SaveEditAsync() => SaveChangesAsync();

        public Task DeleteAsync() => DeleteRecordAsync();

        protected override string NameOf(WidgetDTO record) => record.Name;

        protected override void LoadEditModel(WidgetDTO record) => EditedName = record.Name;

        protected override WidgetDTO ApplyEdit(WidgetDTO record) => record with { Name = EditedName };

        protected override string? CheckEdit() => CheckMessage;

        protected override Task OnRecordLoadedAsync(WidgetDTO record, int generation, CancellationToken cancellationToken)
        {
            LoadedNames.Add(record.Name);
            return Task.CompletedTask;
        }

        protected override void OnRecordSaved(WidgetDTO record) => SavedNames.Add(record.Name);

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (IsEditing)
            {
                builder.OpenComponent<MudForm>(0);
                builder.AddAttribute(1, nameof(MudForm.ChildContent), (RenderFragment)(child =>
                {
                    child.OpenComponent<MudTextField<string>>(2);
                    child.AddAttribute(3, nameof(MudTextField<>.Value), EditedName);
                    child.AddAttribute(4, nameof(MudTextField<>.Required), true);
                    child.CloseComponent();
                }));
                builder.AddComponentReferenceCapture(5, form => Form = (MudForm)form);
                builder.CloseComponent();
            }

            builder.OpenComponent<DeleteConfirmation>(6);
            builder.AddComponentReferenceCapture(7, dialog => DeleteDialog = (DeleteConfirmation)dialog);
            builder.CloseComponent();

            builder.OpenElement(8, "button");
            builder.AddAttribute(9, "data-testid", "delete");
            builder.AddAttribute(10, "disabled", IsSaving);
            builder.AddAttribute(11, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, DeleteRecordAsync));
            builder.CloseElement();
        }
    }

    /// <summary>Answers every key with itself, so an assertion names the resource key a page must define.</summary>
    private sealed class KeyLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, name);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
