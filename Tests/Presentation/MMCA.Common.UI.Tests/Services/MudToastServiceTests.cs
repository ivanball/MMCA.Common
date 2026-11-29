using AwesomeAssertions;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Services;
using Moq;
using MudBlazor;

namespace MMCA.Common.UI.Tests.Services;

/// <summary>
/// Unit tests for <see cref="MudToastService"/>, the one place in the framework that names
/// MudBlazor's <see cref="ISnackbar"/>. The interesting surface is <c>ShowAction</c>: it is the only
/// method that configures the snackbar rather than just handing it a message, so what it writes into
/// the options lambda is the whole behaviour. The lambda is captured off the mock and invoked against
/// a real <see cref="SnackbarOptions"/>, which is what MudBlazor itself would do.
/// </summary>
public sealed class MudToastServiceTests
{
    private readonly Mock<ISnackbar> _snackbar = new();

    private MudToastService Toast => new(_snackbar.Object);

    [Fact]
    public void ShowAction_RendersALabelledActionButtonOnThePrimaryColour()
    {
        var options = CaptureOptions(toast =>
            toast.ShowAction("Item deleted", "Undo", () => Task.CompletedTask));

        options.Action.Should().Be("Undo");
        options.ActionColor.Should().Be(Color.Primary);
    }

    [Fact]
    public async Task ShowAction_RunsTheCallbackWhenTheToastIsClicked()
    {
        var ran = false;
        var options = CaptureOptions(toast =>
            toast.ShowAction("Item deleted", "Undo", () =>
            {
                ran = true;
                return Task.CompletedTask;
            }));

        options.OnClick.Should().NotBeNull();
        await options.OnClick(null!);

        ran.Should().BeTrue();
    }

    [Fact]
    public async Task ShowAction_DoesNotSwallowACallbackFailure()
    {
        // Documented contract: nothing wraps the callback, so a caller whose work can fail guards it
        // itself instead of discovering the failure as a swallowed no-op.
        var options = CaptureOptions(toast =>
            toast.ShowAction("Item deleted", "Undo", () => throw new InvalidOperationException("boom")));

        var act = async () => await options.OnClick!(null!);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    // Store run 6 D2: a second identical action toast must not be dropped as a duplicate, or its
    // action (an Undo for a different line) is lost. MudToastServiceDuplicateActionTests renders it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShowAction_OptsOutOfDuplicatePrevention(bool requireInteraction)
    {
        var options = CaptureOptions(toast =>
            toast.ShowAction("Item removed", "Undo", () => Task.CompletedTask, requireInteraction: requireInteraction));

        options.DuplicatesBehavior.Should().Be(SnackbarDuplicatesBehavior.Allow);
    }

    [Fact]
    public void ShowAction_WithoutRequireInteraction_LeavesTheHostTimerDefaultsAlone()
    {
        var options = CaptureOptions(toast =>
            toast.ShowAction("Item deleted", "Undo", () => Task.CompletedTask));

        // Untouched, not written false: the host's snackbar configuration decides how long an
        // ordinary action toast lives.
        options.RequireInteraction.Should().BeNull();
    }

    [Fact]
    public void ShowAction_WithRequireInteraction_PinsTheToastOpenAndFillsIt()
    {
        var options = CaptureOptions(toast =>
            toast.ShowAction("Session expiring", "Stay signed in", () => Task.CompletedTask, requireInteraction: true));

        options.RequireInteraction.Should().BeTrue();
        options.SnackbarVariant.Should().Be(Variant.Filled);
        options.Action.Should().Be("Stay signed in");
    }

    [Theory]
    [InlineData(ToastSeverity.Normal, Severity.Normal)]
    [InlineData(ToastSeverity.Info, Severity.Info)]
    [InlineData(ToastSeverity.Success, Severity.Success)]
    [InlineData(ToastSeverity.Warning, Severity.Warning)]
    [InlineData(ToastSeverity.Error, Severity.Error)]
    public void ShowAction_MapsTheVendorNeutralSeverity(ToastSeverity severity, Severity expected)
    {
        Toast.ShowAction("Message", "Action", () => Task.CompletedTask, severity);

        _snackbar.Verify(
            s => s.Add("Message", expected, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()),
            Times.Once);
    }

    [Fact]
    public void ShowAction_PassesTheMessageThroughUnchanged()
    {
        Toast.ShowAction("Item deleted", "Undo", () => Task.CompletedTask);

        _snackbar.Verify(
            s => s.Add("Item deleted", Severity.Info, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()),
            Times.Once);
    }

    /// <summary>
    /// The screen-reader half of the contract is NOT this service's: the toast text reaches a screen
    /// reader because <c>MmcaThemeProviders</c> hosts the snackbar provider inside a
    /// <c>role="status" aria-live="polite"</c> element (asserted by
    /// <c>MmcaThemeProvidersTests.Render_HostsTheSnackbarProviderInsideAPoliteLiveRegion</c>). This
    /// service must therefore raise the snackbar and nothing else: a second copy of the text would
    /// be announced twice and would make every text locator ambiguous.
    /// </summary>
    [Theory]
    [InlineData(ToastSeverity.Normal, Severity.Normal)]
    [InlineData(ToastSeverity.Info, Severity.Info)]
    [InlineData(ToastSeverity.Success, Severity.Success)]
    [InlineData(ToastSeverity.Warning, Severity.Warning)]
    [InlineData(ToastSeverity.Error, Severity.Error)]
    public void Show_RaisesExactlyOneSnackbarAndNothingElse(ToastSeverity severity, Severity expected)
    {
        Toast.Show("Saved", severity);

        _snackbar.Verify(
            s => s.Add("Saved", expected, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()),
            Times.Once);
        _snackbar.VerifyNoOtherCalls();
    }

    [Fact]
    public void SeverityShorthands_EachRaiseTheirOwnLevel()
    {
        var toast = Toast;

        toast.Success("Created");
        toast.Info("Heads up");
        toast.Warning("Careful");
        toast.Error("Broken");

        _snackbar.Verify(
            s => s.Add("Created", Severity.Success, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()),
            Times.Once);
        _snackbar.Verify(
            s => s.Add("Heads up", Severity.Info, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()),
            Times.Once);
        _snackbar.Verify(
            s => s.Add("Careful", Severity.Warning, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()),
            Times.Once);
        _snackbar.Verify(
            s => s.Add("Broken", Severity.Error, It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()),
            Times.Once);
        _snackbar.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Runs <paramref name="act"/> against the service, captures the options lambda it handed the
    /// snackbar, and applies it to a fresh <see cref="SnackbarOptions"/> carrying MudBlazor's own
    /// defaults, so an assertion sees exactly what the rendered snackbar would.
    /// </summary>
    private SnackbarOptions CaptureOptions(Action<MudToastService> act)
    {
        Action<SnackbarOptions>? configure = null;
        _snackbar
            .Setup(s => s.Add(
                It.IsAny<string>(),
                It.IsAny<Severity>(),
                It.IsAny<Action<SnackbarOptions>>(),
                It.IsAny<string>()))
            .Callback<string, Severity, Action<SnackbarOptions>, string>((_, _, cfg, _) => configure = cfg);

        act(Toast);

        configure.Should().NotBeNull("the service must configure the snackbar it raises");

        var options = new SnackbarOptions(Severity.Info, new SnackbarConfiguration());
        configure(options);
        return options;
    }
}
