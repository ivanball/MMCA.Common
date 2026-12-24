using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Testing.UI;

namespace MMCA.Common.UI.Tests.Testing.Interaction;

/// <summary>
/// The interaction helpers find an element and dispatch its event as one renderer step, so a re-render
/// a timer raises between the two cannot retire the handler id the element carries.
/// </summary>
public sealed class BunitInteractionExtensionsTests : BunitTestBase
{
    private readonly FakeTimeProvider _clock = new();
    private readonly List<string> _events = [];

    public BunitInteractionExtensionsTests() => Services.AddSingleton<TimeProvider>(_clock);

    // The control: found and clicked in two steps, the clash loses the click.
    [Fact]
    public void FindThenClick_WithARerenderBetween_LosesTheClick()
    {
        var cut = RenderInterrupted(Record);

        var act = () => cut.FindButtonByText("Save").Click();

        act.Should().Throw<Exception>().WithMessage("There is no event handler with ID*");
        _events.Should().BeEmpty();
    }

    [Fact]
    public void ClickButtonByText_WithARerenderBetween_ReachesTheHandler()
    {
        var cut = RenderInterrupted(Record);

        cut.ClickButtonByText("Save");

        _events.Should().Equal("save");
        cut.WaitForAssertion(() => cut.Instance.Renders.Should().Be(3, "the first render, the click's and the timer's all ran"));
    }

    [Fact]
    public async Task ClickButtonAsync_WithARerenderBetween_ReachesTheHandler()
    {
        var cut = RenderInterrupted(Record);

        await cut.ClickButtonAsync("Save");

        _events.Should().Equal("save");
    }

    [Fact]
    public async Task ClickAsync_WithARerenderBetween_ReachesTheHandlerOfTheIndexedMatch()
    {
        var cut = RenderInterrupted(Record);

        await cut.ClickAsync("button", 1);

        _events.Should().Equal("cancel");
    }

    [Fact]
    public async Task ChangeAsync_WithARerenderBetween_ReachesTheHandlerOfTheIndexedMatch()
    {
        var cut = RenderInterrupted(Record);

        await cut.ChangeAsync("input", "Grace", 1);

        _events.Should().Equal("second=Grace");
    }

    [Fact]
    public async Task ClickAsyncAndChangeAsync_WithoutAnIndex_TakeTheFirstMatch()
    {
        var cut = RenderForm(Record);

        await cut.ChangeAsync("input", "Ada");
        await cut.ClickAsync("button");

        _events.Should().Equal("first=Ada", "save");
    }

    [Fact]
    public async Task MissingButton_NamesTheButtonsPresent()
    {
        const string message = "*'Delete'*[Save changes | Cancel]*";
        var cut = RenderForm(Record);

        var click = () => cut.ClickButtonByText("Delete");
        var clickAsync = async () => await cut.ClickButtonAsync("Delete");

        click.Should().ThrowExactly<InvalidOperationException>().WithMessage(message);
        await clickAsync.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(message);
    }

    [Theory]
    [InlineData("button", 2, "*index 2*'button'*2 matched*")]
    [InlineData("button", -1, "*index -1*'button'*2 matched*")]
    [InlineData(".absent", 0, "*index 0*'.absent'*0 matched*")]
    public async Task MissingElement_NamesTheSelectorTheIndexAndTheCount(string selector, int index, string message)
    {
        var cut = RenderForm(Record);

        var click = async () => await cut.ClickAsync(selector, index);
        var change = async () => await cut.ChangeAsync(selector, "value", index);

        await click.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(message);
        await change.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public void ClickButtonByText_ReturnsWhileTheHandlerStillWaits()
    {
        var answer = new TaskCompletionSource();
        var cut = RenderForm(name => RecordAfterAsync(answer.Task, name));

        cut.ClickButtonByText("Save");

        _events.Should().BeEmpty("the handler waits for the answer the test has not given");
        answer.SetResult();
        cut.WaitForAssertion(() => _events.Should().Equal("save"));
    }

    [Fact]
    public async Task ClickButtonAsync_EndsWhenTheHandlerEnds()
    {
        var answer = new TaskCompletionSource();
        var cut = RenderForm(name => RecordAfterAsync(answer.Task, name));

        var click = cut.ClickButtonAsync("Save");

        click.IsCompleted.Should().BeFalse("the handler waits for the answer the test has not given");
        answer.SetResult();
        await click;
        _events.Should().Equal("save");
    }

    [Fact]
    public void ClickButtonByText_ThrowsWhatASynchronousHandlerThrows()
    {
        var cut = RenderForm(_ => throw new NotSupportedException("refused"));

        var act = () => cut.ClickButtonByText("Save");

        act.Should().ThrowExactly<NotSupportedException>().WithMessage("refused");
    }

    // A renderer busy on another thread queues the step; the failure must still reach the caller.
    [Fact]
    public async Task ClickButtonByText_WhileTheRendererIsBusy_StillThrowsForAMissingButton()
    {
        var cut = RenderForm(Record);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hold = Task.Run(
            () => cut.InvokeAsync(() =>
            {
                held.Set();
                release.Wait(Xunit.TestContext.Current.CancellationToken);
            }),
            Xunit.TestContext.Current.CancellationToken);
        held.Wait(Xunit.TestContext.Current.CancellationToken);

        Exception? thrown = null;
        var clicker = new Thread(() => thrown = Xunit.Record.Exception(() => cut.ClickButtonByText("Delete")));
        clicker.Start();
        SpinWait.SpinUntil(() => clicker.ThreadState is ThreadState.WaitSleepJoin or ThreadState.Stopped);
        release.Set();
        clicker.Join();
        await hold;

        thrown.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("'Delete'");
    }

    private IRenderedComponent<RevalidatingForm> RenderForm(Func<string, Task> onEvent) =>
        RenderUnderTest<RevalidatingForm>(parameters => parameters.Add(form => form.OnEvent, onEvent));

    // The form's timer comes due right after the helper has found its element.
    private InterruptedComponent<RevalidatingForm> RenderInterrupted(Func<string, Task> onEvent) =>
        new(RenderForm(onEvent), () => _clock.Advance(RevalidatingForm.Interval));

    private Task Record(string name)
    {
        _events.Add(name);
        return Task.CompletedTask;
    }

    private async Task RecordAfterAsync(Task answer, string name)
    {
        await answer;
        _events.Add(name);
    }
}
