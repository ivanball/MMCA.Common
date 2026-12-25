using AwesomeAssertions;
using Microsoft.JSInterop;
using MMCA.Common.UI.Services.Capabilities;
using MMCA.Common.UI.Services.Capabilities.Interop;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Interop;

/// <summary>
/// Verifies <see cref="BrowserExternalLinkService"/> passes the script's verdict through (L70), and
/// reports false when JS interop is unavailable (prerender, a torn-down circuit) instead of
/// claiming an open that never happened. A scheme off the allow-list is refused before any script loads.
/// </summary>
public sealed class BrowserExternalLinkServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenAsync_ReturnsWhatTheScriptReported(bool scriptResult)
    {
        var module = new Mock<IJSObjectReference>();
        module.Setup(m => m.InvokeAsync<bool?>("openExternal", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .ReturnsAsync(scriptResult);
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<IJSObjectReference>("import", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .ReturnsAsync(module.Object);
        await using var capabilities = new CapabilitiesJsModule(js.Object);
        var sut = new BrowserExternalLinkService(capabilities);

        var opened = await sut.OpenAsync(new Uri("https://example.com/"), TestContext.Current.CancellationToken);

        opened.Should().Be(scriptResult);
    }

    [Fact]
    public async Task OpenAsync_WhenInteropIsUnavailable_ReturnsFalse()
    {
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<IJSObjectReference>("import", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .ThrowsAsync(new InvalidOperationException("prerendering"));
        await using var capabilities = new CapabilitiesJsModule(js.Object);
        var sut = new BrowserExternalLinkService(capabilities);

        var opened = await sut.OpenAsync(new Uri("https://example.com/"), TestContext.Current.CancellationToken);

        opened.Should().BeFalse();
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("file:///etc/passwd")]
    [InlineData("someapp://open?id=1")]
    [InlineData("/relative/path")]
    public async Task OpenAsync_WhenTheSchemeIsNotAllowed_ReturnsFalse_WithoutLoadingTheScript(string target)
    {
        // The script would report success, so only the refusal itself can produce false.
        var module = new Mock<IJSObjectReference>();
        module.Setup(m => m.InvokeAsync<bool?>("openExternal", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .ReturnsAsync(true);
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<IJSObjectReference>("import", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .ReturnsAsync(module.Object);
        await using var capabilities = new CapabilitiesJsModule(js.Object);
        var sut = new BrowserExternalLinkService(capabilities);

        var opened = await sut.OpenAsync(new Uri(target, UriKind.RelativeOrAbsolute), TestContext.Current.CancellationToken);

        opened.Should().BeFalse();
        js.Invocations.Should().BeEmpty("a refused target must not import the script, let alone reach window.open");
        module.Invocations.Should().BeEmpty();
    }
}
