using AwesomeAssertions;
using Microsoft.JSInterop;
using MMCA.Common.UI.Services.Auth;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Auth;

/// <summary>
/// Verifies <see cref="JsFetchSessionCookieSync"/>: the sync never sends tokens from the browser (the
/// server is the only writer of the session cookies), and the clear reports its outcome (M129): the
/// script's own 2xx verdict is returned, and an unavailable JS interop reports false rather than
/// passing for a cleared cookie.
/// </summary>
public sealed class JsFetchSessionCookieSyncTests
{
    [Fact]
    public async Task SyncAsync_SendsNothingFromTheBrowser_AndReportsSuccess()
    {
        var js = new Mock<IJSRuntime>(MockBehavior.Strict);
        var sut = new JsFetchSessionCookieSync(js.Object);

        var written = await sut.SyncAsync("access-token", "refresh-token");

        written.Should().BeTrue("the server already wrote the cookies when it obtained this token pair");
        js.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearAsync_ReturnsWhatTheScriptReported(bool scriptResult)
    {
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<bool>("mmcaAuthCookie.clear", It.IsAny<object?[]?>()))
            .ReturnsAsync(scriptResult);
        var sut = new JsFetchSessionCookieSync(js.Object);

        var cleared = await sut.ClearAsync();

        cleared.Should().Be(scriptResult);
    }

    [Fact]
    public async Task ClearAsync_WhenInteropIsUnavailable_ReturnsFalse()
    {
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<bool>("mmcaAuthCookie.clear", It.IsAny<object?[]?>()))
            .ThrowsAsync(new InvalidOperationException("prerendering"));
        var sut = new JsFetchSessionCookieSync(js.Object);

        var cleared = await sut.ClearAsync();

        cleared.Should().BeFalse();
    }
}
