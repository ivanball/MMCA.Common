using Microsoft.Playwright;
using MMCA.Common.Testing.E2E.Infrastructure;
using MMCA.Common.UI.E2E.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace MMCA.Common.UI.E2E.Tests.Layout;

/// <summary>
/// Store run 7 D1: typing a state's name into the State field selected another state ("Texas" gave South
/// Carolina), silently, on the address of a paid order. Real key presses, because the fix is a script that
/// takes them before MudSelect does.
/// </summary>
public sealed class UsStateSelectTypingE2ETests : GalleryAxeTestBase
{
    public UsStateSelectTypingE2ETests(PlaywrightFixture playwright, GalleryHostFixture gallery)
        : base(playwright, gallery)
    {
    }

    [Theory]
    [InlineData("Texas", "TX")]
    [InlineData("Georgia", "GA")]
    [InlineData("New York", "NY")]
    [InlineData("north carolina", "NC")]
    [InlineData("West Virginia", "WV")]
    [InlineData("Virginia", "VA")]
    [InlineData("tx", "TX")]
    [InlineData("MA", "MA")]
    [InlineData("Maine", "ME")]
    public async Task TypingAState_ByNameOrCode_SelectsThatState(string typed, string code)
    {
        var state = await OpenPageAndFocusStateAsync();

        await state.PressSequentiallyAsync(typed, new() { Delay = 40 });

        await Expect(Page.GetByTestId("state-code")).ToHaveTextAsync(code);
        await Expect(Page.Locator(".mud-popover-open .mud-list-item")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task TypingWithTheListOpen_SelectsThatState_AndTheListStillClosesByKeyboard()
    {
        var state = await OpenPageAndFocusStateAsync();
        await Page.Keyboard.PressAsync("Space");
        await Expect(Page.Locator(".mud-popover-open .mud-list-item").First).ToBeVisibleAsync();

        await state.PressSequentiallyAsync("New York", new() { Delay = 40 });
        await Expect(Page.GetByTestId("state-code")).ToHaveTextAsync("NY");

        await Page.Keyboard.PressAsync("Escape");
        await Expect(Page.Locator(".mud-popover-open .mud-list-item")).ToHaveCountAsync(0);
        await Expect(Page.GetByTestId("state-code")).ToHaveTextAsync("NY");
    }

    [Fact]
    public async Task ArrowDownAfterTyping_MovesOnFromTheTypedState()
    {
        var state = await OpenPageAndFocusStateAsync();
        await state.PressSequentiallyAsync("Texas", new() { Delay = 40 });
        await Expect(Page.GetByTestId("state-code")).ToHaveTextAsync("TX");

        // The first press opens the list on the typed state, as MudSelect does after any selection.
        await Page.Keyboard.PressAsync("ArrowDown");
        await Expect(Page.Locator(".mud-popover-open .mud-list-item").First).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("ArrowDown");

        await Expect(Page.GetByTestId("state-code")).ToHaveTextAsync("UT");
    }

    private async Task<ILocator> OpenPageAndFocusStateAsync()
    {
        await Page.GotoAndWaitForBlazorAsync("/layers");

        // The type-ahead script loads after the first render; until then the field has no listener.
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await Page.EvaluateAsync("() => import('/_content/MMCA.Common.UI/us-state-select.js')");
        var state = Page.GetByLabel("State").First;
        await state.FocusAsync();
        return state;
    }
}
