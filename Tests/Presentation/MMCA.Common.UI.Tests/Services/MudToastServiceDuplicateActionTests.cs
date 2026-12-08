using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Common.Interfaces;

namespace MMCA.Common.UI.Tests.Services;

/// <summary>
/// Store run 6 D2: removing two cart lines in quick succession posts the same "Item removed." text
/// twice, each with its own Undo. MudBlazor keys a snackbar on its message and, under its default
/// <c>PreventDuplicates</c>, dropped the second one while the first was still on screen, so the second
/// Undo never existed. These tests raise the toasts through the real Mud-backed
/// <see cref="IToastService"/> into a rendered <c>MudSnackbarProvider</c> and click the buttons, which
/// is exactly what the user does.
/// </summary>
public sealed class MudToastServiceDuplicateActionTests : BunitTestBase
{
    [Fact]
    public async Task TwoActionToastsWithTheSameText_BothRender_AndEachActionRunsItsOwnCallback()
    {
        var providers = RenderMudProviders();
        var toast = Services.GetRequiredService<IToastService>();
        var restored = new List<string>();

        await providers.Snackbar.InvokeAsync(() =>
        {
            toast.ShowAction("Item removed from cart.", "Undo", () => Restore("first line"));
            toast.ShowAction("Item removed from cart.", "Undo", () => Restore("second line"));
        });

        await providers.Snackbar.WaitForAssertionAsync(() =>
            providers.Snackbar.FindAll(".mud-snackbar").Count.Should().Be(
                2, "every action toast is its own offer and must not be folded into an identical one"));

        // Newest-first or oldest-first is the host's position choice, so the assertion is on the set:
        // clicking every Undo restores every line, each exactly once. The buttons are found and clicked in
        // one dispatcher work item: across awaits, a snackbar timer's re-render could land between the
        // clicks and retire the second button's event handler id.
        await providers.Snackbar.InvokeAsync(() =>
        {
            foreach (var button in providers.Snackbar.FindAll(".mud-snackbar button").ToList())
            {
                button.Click();
            }
        });

        restored.Should().BeEquivalentTo("first line", "second line");

        Task Restore(string line)
        {
            restored.Add(line);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task TwoPlainToastsWithTheSameText_StillCollapseToOne()
    {
        // The de-duplication stays for plain notices: two identical "Saved" toasts carry nothing the
        // first one did not, so the host's PreventDuplicates default keeps applying to them.
        var providers = RenderMudProviders();
        var toast = Services.GetRequiredService<IToastService>();

        await providers.Snackbar.InvokeAsync(() =>
        {
            toast.Success("Saved");
            toast.Success("Saved");
        });

        await providers.Snackbar.WaitForAssertionAsync(() =>
            providers.Snackbar.FindAll(".mud-snackbar").Count.Should().Be(1));
    }
}
