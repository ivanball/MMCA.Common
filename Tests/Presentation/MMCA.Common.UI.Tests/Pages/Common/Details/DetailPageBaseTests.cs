using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Components.PageState;
using MMCA.Common.UI.Pages.Common;

namespace MMCA.Common.UI.Tests.Pages.Common.Details;

/// <summary>
/// Tests for <see cref="DetailPageBase"/>: the inline edit lifecycle an unsaved-changes guard reads,
/// and a dispose that cancels the page's in-flight work, retires its load guard, runs a derived
/// page's own cleanup and tolerates a second call.
/// </summary>
public sealed class DetailPageBaseTests : BunitTestBase
{
    [Fact]
    public void BeginEdit_OpensACleanEditor()
    {
        var page = new ProbePage();
        page.CallMarkDirty();

        page.CallBeginEdit();

        page.Editing.Should().BeTrue();
        page.Dirty.Should().BeFalse();
    }

    [Fact]
    public void MarkDirty_ThenEndEdit_ClosesTheEditorAndClearsTheFlag()
    {
        var page = new ProbePage();
        page.CallBeginEdit();
        page.CallMarkDirty();
        page.Dirty.Should().BeTrue();

        page.CallEndEdit();

        page.Editing.Should().BeFalse();
        page.Dirty.Should().BeFalse();
    }

    [Fact]
    public void ClearDirty_ClearsTheFlagAndLeavesTheEditorAsItWas()
    {
        var editing = new ProbePage();
        editing.CallBeginEdit();
        editing.CallMarkDirty();
        var reading = new ProbePage();
        reading.CallMarkDirty();

        editing.CallClearDirty();
        reading.CallClearDirty();

        editing.Dirty.Should().BeFalse();
        editing.Editing.Should().BeTrue();
        reading.Dirty.Should().BeFalse();
        reading.Editing.Should().BeFalse();
    }

    [Fact]
    public void LoadState_StartsLoading() =>
        new ProbePage().State.Should().Be(DetailLoadState.Loading);

    [Fact]
    public void CompleteLoad_OnSuccess_IsLoadedAndAdoptsTheValue()
    {
        var page = new ProbePage();
        var (_, generation) = page.CallBeginLoad();

        var adopt = page.CallCompleteLoad(generation, Result.Success(42));

        adopt.Should().BeTrue();
        page.State.Should().Be(DetailLoadState.Loaded);
    }

    [Fact]
    public void CompleteLoad_OnNotFound_IsNotFound()
    {
        var page = new ProbePage();
        var (_, generation) = page.CallBeginLoad();

        var adopt = page.CallCompleteLoad(generation, Result.Failure<int>(Error.NotFound));

        adopt.Should().BeFalse();
        page.State.Should().Be(DetailLoadState.NotFound);
    }

    [Fact]
    public void CompleteLoad_OnAnyOtherFailure_IsFailed_AndARetryGoesBackToLoading()
    {
        var page = new ProbePage();
        var (_, generation) = page.CallBeginLoad();

        var adopt = page.CallCompleteLoad(generation, Result.Failure<int>(Error.Validation("Http.Unavailable", "Service unavailable")));

        adopt.Should().BeFalse();
        page.State.Should().Be(DetailLoadState.Failed);

        var (_, retryGeneration) = page.CallBeginLoad();
        page.State.Should().Be(DetailLoadState.Loading);

        page.CallCompleteLoad(retryGeneration, Result.Success(42)).Should().BeTrue();
        page.State.Should().Be(DetailLoadState.Loaded);
    }

    [Fact]
    public void CompleteLoad_ForASupersededLoad_LeavesTheStateToTheNewerLoad()
    {
        var page = new ProbePage();
        var (_, stale) = page.CallBeginLoad();
        var (_, current) = page.CallBeginLoad();

        var adopt = page.CallCompleteLoad(stale, Result.Failure<int>(Error.NotFound));

        adopt.Should().BeFalse();
        page.State.Should().Be(DetailLoadState.Loading);
        page.CallCompleteLoad(current, Result.Success(42)).Should().BeTrue();
        page.State.Should().Be(DetailLoadState.Loaded);
    }

    [Fact]
    public void Dispose_CancelsThePageTokenAndRetiresTheLoadGuard()
    {
        var page = new ProbePage();
        var token = page.Token;
        var (loadToken, generation) = page.Guard.Begin();

        page.Dispose();

        token.IsCancellationRequested.Should().BeTrue();
        loadToken.IsCancellationRequested.Should().BeTrue();
        page.Guard.IsCurrent(generation).Should().BeFalse();
    }

    [Fact]
    public void Dispose_RunsTheDerivedHookOnceAndToleratesASecondCall()
    {
        var page = new ProbePage();

        page.Dispose();
        var act = page.Dispose;

        act.Should().NotThrow();
        page.DisposeCalls.Should().Be(2);
        page.ReleasedOwnResources.Should().Be(1);
    }

    [Fact]
    public async Task RenderedPage_IsDisposedWithTheRenderer()
    {
        var cut = RenderUnderTest<ProbePage>(_ => { });
        var token = cut.Instance.Token;

        await DisposeComponentsAsync();

        token.IsCancellationRequested.Should().BeTrue();
    }

    // -- A change of record --
    [Fact]
    public void AnotherRecord_CancelsTheCallsOfTheRecordLeft_AndHandsOutAFreshToken()
    {
        var cut = RenderAt(7);
        var token = cut.Instance.Token;
        var (loadToken, generation) = cut.Instance.CallBeginLoad();

        cut.Render(p => p.Add(x => x.Id, 42));

        token.IsCancellationRequested.Should().BeTrue();
        loadToken.IsCancellationRequested.Should().BeTrue();
        cut.Instance.CallCompleteLoad(generation, Result.Success(7)).Should().BeFalse("the first record's load is superseded before the page starts its own");
        cut.Instance.Token.IsCancellationRequested.Should().BeFalse("the page lives on and its next calls must run");
    }

    [Fact]
    public async Task ASaveStillInFlight_WhenTheRecordChanges_ChangesNothingOnTheNextRecord()
    {
        var answer = new TaskCompletionSource<string>();
        var cut = RenderAt(7);
        cut.Instance.CallBeginEdit();
        cut.Instance.CallMarkDirty();
        var save = cut.InvokeAsync(() => cut.Instance.SaveAsync(answer.Task));

        cut.Render(p => p.Add(x => x.Id, 42));
        Load(cut.Instance);
        cut.Instance.CallBeginEdit();
        answer.SetResult("the first record, saved");
        await save;

        cut.Instance.Saved.Should().BeNull("the answer belongs to the record the reader left");
        cut.Instance.Editing.Should().BeTrue("the late answer must not close the next record's editor");
    }

    [Fact]
    public void AnotherRecord_UntilItHasLoaded_OpensNoEditor()
    {
        var cut = RenderAt(7);
        cut.Render(p => p.Add(x => x.Id, 42));

        // An edit start that was still re-reading the first record when the reader moved on.
        cut.Instance.CallBeginEdit();
        cut.Instance.Editing.Should().BeFalse("the page still holds the first record");

        Load(cut.Instance);
        cut.Instance.CallBeginEdit();
        cut.Instance.Editing.Should().BeTrue();
    }

    [Fact]
    public void AnotherParentOfTheSameChildId_IsAnotherRecord()
    {
        var cut = RenderUnderTest<ProbePage>(p => p.Add(x => x.Id, 7).Add(x => x.ParentId, 1));
        cut.Instance.CallBeginEdit();

        cut.Render(p => p.Add(x => x.Id, 7).Add(x => x.ParentId, 2));

        cut.Instance.Editing.Should().BeFalse();
    }

    [Fact]
    public void TheSameRecordSuppliedAgain_KeepsTheEditAndTheToken()
    {
        var cut = RenderAt(7);
        var token = cut.Instance.Token;
        cut.Instance.CallBeginEdit();
        cut.Instance.CallMarkDirty();

        cut.Render(p => p.Add(x => x.Id, 7));

        cut.Instance.Editing.Should().BeTrue();
        cut.Instance.Dirty.Should().BeTrue();
        token.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void DetailPageBase_DerivesFromCancellablePageBase() =>
        typeof(DetailPageBase).BaseType.Should().Be<CancellablePageBase>();

    private IRenderedComponent<ProbePage> RenderAt(int id) => RenderUnderTest<ProbePage>(p => p.Add(x => x.Id, id));

    private static void Load(ProbePage page)
    {
        var (_, generation) = page.CallBeginLoad();
        page.CallCompleteLoad(generation, Result.Success(1)).Should().BeTrue();
    }

    private sealed class ProbePage : DetailPageBase
    {
        private bool _released;

        [Parameter]
        public int Id { get; set; }

        [Parameter]
        public int ParentId { get; set; }

        public string? Saved { get; private set; }

        public int DisposeCalls { get; private set; }

        public int ReleasedOwnResources { get; private set; }

        public bool Editing => IsEditing;

        public bool Dirty => IsDirty;

        public CancellationToken Token => PageToken;

        public MMCA.Common.UI.Common.LatestLoadGuard Guard => LoadGuard;

        public DetailLoadState State => LoadState;

        public (CancellationToken Token, int Generation) CallBeginLoad() => BeginLoad();

        public bool CallCompleteLoad(int generation, Result result) => CompleteLoad(generation, result);

        // What a page's save does with the API's answer.
        public async Task SaveAsync(Task<string> answer)
        {
            try
            {
                Saved = await answer.WaitAsync(PageToken);
                EndEdit();
            }
            catch (OperationCanceledException)
            {
                // The page moved to another record.
            }
        }

        public void CallBeginEdit() => BeginEdit();

        public void CallEndEdit() => EndEdit();

        public void CallMarkDirty() => MarkDirty();

        public void CallClearDirty() => ClearDirty();

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, "probe");

        protected override void Dispose(bool disposing)
        {
            DisposeCalls++;
            if (disposing && !_released)
            {
                _released = true;
                ReleasedOwnResources++;
            }

            base.Dispose(disposing);
        }
    }
}
