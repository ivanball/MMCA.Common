using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace MMCA.Common.Testing.UI;

/// <summary>
/// Thin, intention-revealing helpers over bUnit's element API so component tests express user
/// actions (click a labelled button, read rendered text) instead of hand-rolling DOM queries.
/// Prefers accessible text over brittle CSS-path selectors.
/// </summary>
/// <remarks>
/// <para>
/// The click and change helpers find the element and dispatch its event as one step on the renderer. A
/// timer (<c>MudForm</c> re-validates 300 ms after a field change) can re-render between two separate
/// steps; the found element then carries a retired handler id and the event is lost ("There is no event
/// handler with ID").
/// </para>
/// <para>
/// Await <c>ClickButtonAsync</c>, <c>ClickAsync</c> and <c>ChangeAsync</c> by default. When the handler waits
/// for something the test does later (it opens a dialog the test answers), awaiting at once never returns: use
/// <c>ClickButtonByText</c>, or keep the task and await it after the answer. Do not wrap such a call in
/// <c>InvokeAsync(() =&gt; click = cut.ClickButtonAsync(...))</c>: the assignment is an expression of type
/// <c>Task</c>, so the lambda binds the overload that awaits it.
/// </para>
/// <para>
/// A handler that fails before its first wait throws out of the helper. One that fails later does not: bUnit
/// ends the handler's task normally and reports the exception through <c>Renderer.UnhandledException</c>.
/// </para>
/// </remarks>
public static class BunitInteractionExtensions
{
    extension<TComponent>(IRenderedComponent<TComponent> cut)
        where TComponent : IComponent
    {
        /// <summary>Finds the first <c>&lt;button&gt;</c> whose visible text contains <paramref name="text"/> (case-insensitive). Throws with the available button texts if none match.</summary>
        public IElement FindButtonByText(string text)
        {
            var buttons = cut.FindAll("button");
            return buttons.FirstOrDefault(b => b.TextContent.Contains(text, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"No <button> containing text '{text}' was found. Buttons present: " +
                    $"[{string.Join(" | ", buttons.Select(b => b.TextContent.Trim()))}]");
        }

        /// <summary>
        /// Clicks the first <c>&lt;button&gt;</c> whose visible text contains <paramref name="text"/>, and returns
        /// without waiting for an asynchronous handler to end. Throws what a synchronous handler throws, and
        /// throws with the available button texts if none match.
        /// </summary>
        /// <remarks>
        /// The wait covers the find and the handler's synchronous part only. It matters when the renderer is
        /// busy on another thread: the step is then queued, and without the wait its exception would be lost.
        /// </remarks>
#pragma warning disable VSTHRD002 // Synchronous wait: this helper is sync by contract and the renderer step is async only.
        public void ClickButtonByText(string text)
            => cut.InvokeAsync(() => cut.FindButtonByText(text).Click()).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

        /// <summary>
        /// Clicks the first <c>&lt;button&gt;</c> whose visible text contains <paramref name="text"/>. The task ends
        /// when the handler ends, and faults with the available button texts if none match.
        /// </summary>
        public Task ClickButtonAsync(string text)
            => cut.InvokeAsync(() => cut.FindButtonByText(text).ClickAsync(new MouseEventArgs()));

        /// <summary>
        /// Clicks the match at <paramref name="index"/> of the CSS <paramref name="selector"/>. The task ends when
        /// the handler ends, and faults if there is no such match.
        /// </summary>
        public Task ClickAsync(string selector, int index = 0)
            => cut.InvokeAsync(() => FindMatch(cut, selector, index).ClickAsync(new MouseEventArgs()));

        /// <summary>
        /// Changes the value of the match at <paramref name="index"/> of the CSS <paramref name="selector"/>. The
        /// task ends when the handler ends, and faults if there is no such match.
        /// </summary>
        public Task ChangeAsync(string selector, string value, int index = 0)
            => cut.InvokeAsync(() => FindMatch(cut, selector, index).ChangeAsync(new ChangeEventArgs { Value = value }));

        /// <summary>True if the component's current markup contains <paramref name="text"/> (case-insensitive).</summary>
        public bool HasText(string text)
            => cut.Markup.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    private static IElement FindMatch<TComponent>(IRenderedComponent<TComponent> cut, string selector, int index)
        where TComponent : IComponent
    {
        var matches = cut.FindAll(selector);
        return matches.ElementAtOrDefault(index)
            ?? throw new InvalidOperationException(
                $"No element at index {index} for selector '{selector}' was found: {matches.Count} matched.");
    }
}
