using AwesomeAssertions;
using Microsoft.JSInterop;
using MMCA.Common.UI.Services.Capabilities;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Capabilities;

/// <summary>
/// G26-9: <see cref="CapabilitiesJsModule.InvokeOrDefaultAsync{T}"/> absorbs the shared JS-unavailable
/// set (including the JS interop timeout, which surfaces as a <see cref="TaskCanceledException"/> on a
/// token the caller never cancelled), and lets the caller's own cancellation propagate.
/// </summary>
public sealed class CapabilitiesJsModuleTests
{
    [Theory]
    [InlineData("prerender")]
    [InlineData("disconnected")]
    [InlineData("script")]
    [InlineData("timeout")]
    public async Task InvokeOrDefaultAsync_WhenInteropIsUnavailable_ReturnsDefault(string failure)
    {
        Exception exception = failure switch
        {
            "prerender" => new InvalidOperationException("prerendering"),
            "disconnected" => new JSDisconnectedException("circuit gone"),
            "script" => new JSException("navigator.share threw"),
            _ => new TaskCanceledException("JS interop timeout"),
        };
        await using var sut = new CapabilitiesJsModule(RuntimeWhoseCallThrows(exception).Object);

        var result = await sut.InvokeOrDefaultAsync<bool?>("shareLink", ["t", "https://example.com/"], TestContext.Current.CancellationToken);

        result.Should().BeNull();
    }

    [Fact]
    public async Task InvokeOrDefaultAsync_WhenTheCallerCancels_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await using var sut = new CapabilitiesJsModule(RuntimeWhoseCallThrows(new TaskCanceledException()).Object);

        await FluentActions.Awaiting(() => sut.InvokeOrDefaultAsync<bool?>("shareLink", ["t", "https://example.com/"], cts.Token).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task InvokeOrDefaultAsync_AnUnrelatedFailure_Propagates()
    {
        await using var sut = new CapabilitiesJsModule(RuntimeWhoseCallThrows(new FormatException("bad payload")).Object);

        await FluentActions.Awaiting(() => sut.InvokeOrDefaultAsync<bool?>("shareLink", ["t", "https://example.com/"], TestContext.Current.CancellationToken).AsTask())
            .Should().ThrowAsync<FormatException>();
    }

    private static Mock<IJSRuntime> RuntimeWhoseCallThrows(Exception failure)
    {
        var module = new Mock<IJSObjectReference>();
        module.Setup(m => m.InvokeAsync<bool?>("shareLink", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .ThrowsAsync(failure);
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<IJSObjectReference>("import", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .ReturnsAsync(module.Object);
        return js;
    }
}
