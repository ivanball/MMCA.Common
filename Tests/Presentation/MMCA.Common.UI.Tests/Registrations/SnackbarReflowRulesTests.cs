using AwesomeAssertions;
using static MMCA.Common.UI.Tests.Infrastructure.CssStylesheet;

namespace MMCA.Common.UI.Tests.Registrations;

/// <summary>
/// The app.css snackbar rules that keep a top-centre toast readable on a narrow viewport (WCAG 1.4.10
/// reflow). MudBlazor centres the container with <c>left: 50%</c>, so a toast with no width floor
/// shrinks to half the viewport, and its message (<c>overflow-wrap: anywhere</c>) then wraps one letter
/// per line beside the action buttons. The rendered geometry is a device check; these pin the rules.
/// </summary>
public sealed class SnackbarReflowRulesTests
{
    private static readonly string Css = CssComment.Replace(ReadEmbedded("app.css"), string.Empty);

    [Fact]
    public void NoSnackbarRule_DropsTheWidthFloor() =>
        RuleBodies(Css, selector => selector == ".mud-snackbar")
            .Should().NotContain(body => body.Contains("min-width: 0", StringComparison.Ordinal),
                "a zero floor lets the toast shrink to half the viewport");

    [Fact]
    public void Snackbar_KeepsAFloorThatFitsTheViewport() =>
        RuleBodies(Css, selector => selector == ".mud-snackbar")
            .Should().Contain(body => body.Contains("min-width: min(288px, calc(100vw - 2rem))", StringComparison.Ordinal));

    [Fact]
    public void SnackbarMessage_WrapsAtWordBoundaries() =>
        RuleBodies(Css, selector => selector == ".mud-snackbar .mud-snackbar-content-message")
            .Should().Contain(body => body.Contains("overflow-wrap: break-word", StringComparison.Ordinal),
                "MudBlazor's overflow-wrap: anywhere lets a flex item shrink to one letter per line");
}
