using AwesomeAssertions;
using Microsoft.JSInterop;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Theme;

namespace MMCA.Common.UI.Tests.Common;

/// <summary>
/// <see cref="JsInteropFailure.IsUnavailable"/>: the one "interop could not do its job" set every
/// best-effort interop call shares (it replaced copies that had drifted into three different sets),
/// and the theme path that used to let an interop timeout escape the root layout.
/// </summary>
public sealed class JsInteropFailureTests
{
    [Theory]
    [InlineData("prerender")]
    [InlineData("disconnected")]
    [InlineData("browser")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    public void IsUnavailable_ForEveryInteropFailure_IsTrue(string failure) =>
        JsInteropFailure.IsUnavailable(Failure(failure)).Should().BeTrue();

    [Fact]
    public void IsUnavailable_ForAnUnrelatedFault_IsFalse() =>
        JsInteropFailure.IsUnavailable(new FormatException("not an interop failure")).Should().BeFalse("a bug must still surface");

    [Fact]
    public async Task ThemeInterop_WhenTheCallOutlivesTheInteropTimeout_ReportsFailureInsteadOfThrowing()
    {
        var succeeded = await ThemeInterop.TryAsync(() => Task.FromException(new TaskCanceledException("timed out")));

        succeeded.Should().BeFalse("an interop timeout must not escape the root layout and end the circuit");
    }

    [Fact]
    public async Task ThemeInterop_WhenTheCallSucceeds_ReportsSuccess() =>
        (await ThemeInterop.TryAsync(() => Task.CompletedTask)).Should().BeTrue();

    private static Exception Failure(string failure) => failure switch
    {
        "prerender" => new InvalidOperationException("JavaScript interop calls cannot be issued at this time."),
        "disconnected" => new JSDisconnectedException("The circuit is gone."),
        "browser" => new JSException("Could not find the module."),
        "timeout" => new TaskCanceledException("The JS interop call timed out."),
        _ => new OperationCanceledException(),
    };
}
