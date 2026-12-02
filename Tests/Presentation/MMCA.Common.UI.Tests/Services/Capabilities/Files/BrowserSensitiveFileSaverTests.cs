using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MMCA.Common.UI.Services.Capabilities;
using MMCA.Common.UI.Services.Capabilities.Files;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Files;

/// <summary>
/// The browser and default <see cref="ISensitiveFileSaver"/> (G25-4): a browser head saves the bytes
/// through the shipped <c>file-download.js</c> under the reduced file name, a gone circuit reports
/// nothing presented, the default presents nothing, and each registration picks its implementation.
/// </summary>
public sealed class BrowserSensitiveFileSaverTests : BunitTestBase
{
    private const string SaveFileModulePath = "./_content/MMCA.Common.UI/file-download.js";

    private static readonly byte[] Payload = "{\"user\":42}"u8.ToArray();

    [Fact]
    public async Task SaveAsync_SavesThroughTheFileDownloadModuleUnderTheReducedName()
    {
        var module = JSInterop.SetupModule(SaveFileModulePath);
        module.SetupVoid("saveFile", _ => true).SetVoidResult();
        var saver = new BrowserSensitiveFileSaver(JSInterop.JSRuntime);

        var presented = await saver.SaveAsync("../user-data-42.json", "application/json", Payload, "My data");

        presented.Should().BeTrue();
        var invocation = module.VerifyInvoke("saveFile");
        invocation.Arguments[0].Should().Be("user-data-42.json", "directory segments never reach the save");
        invocation.Arguments[1].Should().Be("application/json");
        invocation.Arguments[2].Should().BeOfType<DotNetStreamReference>();
    }

    [Fact]
    public async Task SaveAsync_WhenTheCircuitIsGone_ReportsNothingPresented()
    {
        var js = new Mock<IJSRuntime>();
        js.Setup(x => x.InvokeAsync<IJSObjectReference>("import", It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .Throws(new JSDisconnectedException("Circuit gone."));
        var saver = new BrowserSensitiveFileSaver(js.Object);

        var presented = await saver.SaveAsync("user-data-42.json", "application/json", Payload, "My data");

        presented.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("exports/")]
    public async Task SaveAsync_FileNameWithNothingUsable_Throws(string fileName)
    {
        var saver = new BrowserSensitiveFileSaver(JSInterop.JSRuntime);

        await FluentActions.Invoking(() => saver.SaveAsync(fileName, "application/json", Payload, "My data"))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task NullSaver_PresentsNothing() =>
        (await new NullSensitiveFileSaver().SaveAsync("user-data-42.json", "application/json", Payload, "My data"))
            .Should().BeFalse();

    /// <summary>
    /// G26-14: the default applies the same file-name check as the real heads, so a caller bug is not
    /// hidden behind a plain "nothing presented" on a head or test that runs on the default.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("exports/")]
    public async Task NullSaver_FileNameWithNothingUsable_Throws(string fileName) =>
        await FluentActions.Invoking(() => new NullSensitiveFileSaver().SaveAsync(fileName, "application/json", Payload, "My data"))
            .Should().ThrowAsync<ArgumentException>();

    [Fact]
    public async Task Defaults_RegisterTheNullSaver_AndBrowserCapabilitiesOverrideIt()
    {
        var defaults = new ServiceCollection();
        defaults.AddDeviceCapabilityDefaults();
        await using (var provider = defaults.BuildServiceProvider())
        {
            provider.GetRequiredService<ISensitiveFileSaver>().Should().BeOfType<NullSensitiveFileSaver>();
        }

        var browser = new ServiceCollection();
        browser.AddSingleton(Mock.Of<IJSRuntime>());
        browser.AddDeviceCapabilityDefaults();
        browser.AddBrowserDeviceCapabilities();
        await using var browserProvider = browser.BuildServiceProvider();
        await using var scope = browserProvider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ISensitiveFileSaver>().Should().BeOfType<BrowserSensitiveFileSaver>();
    }
}
