using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace MMCA.Common.UI.Tests.Testing.Interaction;

/// <summary>
/// A form that, like <c>MudForm</c>, re-renders on a 300 ms timer. Every render creates its handlers
/// anew, so it retires the event handler ids of the render before.
/// </summary>
internal sealed class RevalidatingForm : ComponentBase, IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(300);

    private ITimer? _timer;

    [Inject]
    public TimeProvider Clock { get; set; } = null!;

    [Parameter]
    public Func<string, Task> OnEvent { get; set; } = _ => Task.CompletedTask;

    public int Renders { get; private set; }

    public void Dispose() => _timer?.Dispose();

    protected override void OnInitialized() =>
        _timer = Clock.CreateTimer(state => _ = InvokeAsync(StateHasChanged), null, Interval, Interval);

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        Renders++;

        builder.OpenRegion(0);
        BuildInput(builder, "first");
        builder.CloseRegion();

        builder.OpenRegion(1);
        BuildInput(builder, "second");
        builder.CloseRegion();

        builder.OpenRegion(2);
        BuildButton(builder, "Save changes", "save");
        builder.CloseRegion();

        builder.OpenRegion(3);
        BuildButton(builder, "Cancel", "cancel");
        builder.CloseRegion();
    }

    private void BuildInput(RenderTreeBuilder builder, string name)
    {
        builder.OpenElement(0, "input");
        builder.AddAttribute(1, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(
            this, args => OnEvent($"{name}={args.Value}")));
        builder.CloseElement();
    }

    private void BuildButton(RenderTreeBuilder builder, string text, string name)
    {
        builder.OpenElement(0, "button");
        builder.AddAttribute(1, "type", "button");
        builder.AddAttribute(2, "onclick", EventCallback.Factory.Create(this, () => OnEvent(name)));
        builder.AddContent(3, text);
        builder.CloseElement();
    }
}
