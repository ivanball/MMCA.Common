using System.Net;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Components.Forms;
using MMCA.Common.UI.Services.Capabilities.Files;
using MMCA.Common.UI.Services.Capabilities.Interop;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Forms;

/// <summary>
/// bUnit tests for <see cref="ApiFileDownloadButton"/> (ADR-042): browsers get a plain download
/// link built on the browser-reachable API base, while native heads (link-intercepting hosts) fetch
/// the bytes and hand them to the head's <see cref="ISensitiveFileSaver"/> (which stages them in its
/// purged folder and opens the share sheet; MauiSensitiveFileSaverTests covers that half) with the
/// caller's file name, content type and title. Every failure path has to toast rather than escape:
/// on the native heads an unhandled exception in an OnClick callback is fatal to the host.
/// </summary>
public sealed class ApiFileDownloadButtonTests : BunitTestBase
{
    private static readonly byte[] PayloadBytes = "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n"u8.ToArray();

    private readonly Mock<ISensitiveFileSaver> _saver = new();
    private int _requestsSeen;

    public ApiFileDownloadButtonTests()
    {
        // The button injects both capabilities unconditionally (it branches on InterceptsLinks at
        // render time), so the null fallback stands in for the web head; the native-head
        // arrangements below override it with a plain Add (last registration wins).
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();
        Services.AddSingleton(_saver.Object);
        _saver
            .Setup(x => x.SaveAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    [Fact]
    public void OnWeb_RendersDownloadLinkOnBrowserReachableApiBase()
    {
        // The Server head's ApiEndpoint may be container-internal; the anchor must prefer
        // WasmApiEndpoint (the externally reachable gateway URL).
        ArrangeWebHead();

        var cut = RenderButton();

        var anchor = cut.Find("a");
        anchor.GetAttribute("href").Should().Be("https://gateway.test/Sessions/42/ics");
        anchor.GetAttribute("aria-label").Should().Be("Add to calendar");
    }

    [Fact]
    public void OnWeb_WhenTheHostRunsTheSameOriginProxy_LinksThroughTheProxy()
    {
        // A plain anchor carries cookies, never an Authorization header, and an opted-in browser holds
        // only a claims copy of the token: the download must reach the proxy, which attaches the real
        // bearer from the HttpOnly session cookie.
        ArrangeWebHead();
        Services.AddSingleton(Options.Create(new ApiSettings
        {
            ApiEndpoint = "https://gateway.test/",
            SameOriginApiEndpoint = "https://app.test/api/",
        }));

        var cut = RenderButton();

        cut.Find("a").GetAttribute("href").Should().Be("https://app.test/api/Sessions/42/ics");
    }

    [Fact]
    public void OnWeb_WhenTheHostDoesNotRunTheProxy_LinksStraightToTheGateway()
    {
        // The WASM client of a host that did not opt in: no SameOriginApiEndpoint, so the anchor keeps
        // the gateway URL exactly as before.
        ArrangeWebHead();
        Services.AddSingleton(Options.Create(new ApiSettings { ApiEndpoint = "https://gateway.test/" }));

        var cut = RenderButton();

        cut.Find("a").GetAttribute("href").Should().Be("https://gateway.test/Sessions/42/ics");
    }

    // An optional endpoint left empty in configuration is one the host does not use, so the link goes to
    // the next address and is never relative to the page.
    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, "")]
    [InlineData(null, "   ")]
    [InlineData("", "")]
    public void OnWeb_WithABlankOptionalEndpoint_LinksToTheConfiguredApi(string? wasmApiEndpoint, string? sameOriginApiEndpoint)
    {
        ArrangeWebHead();
        Services.AddSingleton(Options.Create(new ApiSettings
        {
            ApiEndpoint = "https://gateway.test/",
            WasmApiEndpoint = wasmApiEndpoint,
            SameOriginApiEndpoint = sameOriginApiEndpoint,
        }));

        var cut = RenderButton();

        cut.Find("a").GetAttribute("href").Should().Be("https://gateway.test/Sessions/42/ics");
    }

    [Fact]
    public void OnWeb_WithABlankProxyEndpoint_StillPrefersTheBrowserReachableApiBase()
    {
        ArrangeWebHead();
        Services.AddSingleton(Options.Create(new ApiSettings
        {
            ApiEndpoint = "http://internal-gateway/",
            WasmApiEndpoint = "https://gateway.test/",
            SameOriginApiEndpoint = string.Empty,
        }));

        var cut = RenderButton();

        cut.Find("a").GetAttribute("href").Should().Be("https://gateway.test/Sessions/42/ics");
    }

    [Fact]
    public void OnWeb_WithoutAnAriaLabel_FallsBackToTheLocalizedDefault()
    {
        ArrangeWebHead();

        var cut = RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Sessions/42/ics")
            .Add(c => c.FileName, "session-42.ics")
            .Add(c => c.ShareTitle, "Intro to Blazor"));

        cut.Find("a").GetAttribute("aria-label").Should().Be("Download");
    }

    // DEV-4: the native head stages through the one ISensitiveFileSaver (the head's dedicated,
    // purged folder) instead of a second staging path of its own.
    [Fact]
    public async Task OnNativeHead_FetchesTheFileAndHandsItToTheSaver()
    {
        ArrangeWebHead();
        ArrangeLinkInterceptingHead();

        using var handler = new CapturingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(PayloadBytes),
        });
        Services.AddSingleton(HttpTestDoubles.ClientFactory(handler));

        var cut = RenderButton();
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        handler.Requests.Should().ContainSingle()
            .Which.Uri!.AbsoluteUri.Should().Be("https://gateway.test/Sessions/42/ics");
        _saver.Verify(
            x => x.SaveAsync(
                "session-42.ics",
                "text/calendar",
                It.Is<byte[]>(b => b.SequenceEqual(PayloadBytes)),
                "Intro to Blazor",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task OnNativeHead_WhenNoShareSurfaceAccepts_WarnsWithTheCallersMessage()
    {
        var toast = ArrangeNativeHead(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(PayloadBytes),
        });
        _saver
            .Setup(x => x.SaveAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var cut = RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Sessions/43/ics")
            .Add(c => c.FileName, "session-43.ics")
            .Add(c => c.ShareTitle, "Intro to Blazor")
            .Add(c => c.UnavailableMessage, "Calendar export is not available on this device"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        VerifyToast(toast, "Calendar export is not available on this device");
    }

    [Fact]
    public async Task OnNativeHead_WhenTheDownloadTimesOut_WarnsInsteadOfKillingTheHost()
    {
        // No token is passed to the download, so an HttpClient timeout surfaces as an
        // OperationCanceledException. This is an OnClick callback, and on the native heads an
        // escaping exception is fatal to the host.
        var toast = ArrangeNativeHead(_ => throw new TaskCanceledException("timeout"));

        var cut = RenderButton();
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        VerifyToast(toast, "Could not download the file");
    }

    [Fact]
    public async Task OnNativeHead_WhenTheServerFails_WarnsInsteadOfKillingTheHost()
    {
        var toast = ArrangeNativeHead(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var cut = RenderButton();
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        VerifyToast(toast, "Could not download the file");
    }

    [Fact]
    public async Task OnNativeHead_WhenStagingOrSharingFails_WarnsInsteadOfKillingTheHost()
    {
        // The saver throws on a failed staging write (ISensitiveFileSaver's contract), and the share
        // sheet runs inside it too.
        var toast = ArrangeNativeHead(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(PayloadBytes),
        });
        _saver
            .Setup(x => x.SaveAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("the staging write failed"));

        var cut = RenderButton();
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        VerifyToast(toast, "Could not download the file");
    }

    // The FileName parameter is caller-supplied and a consumer may build it from entity data, so
    // the saver only ever sees the reduced name.
    [Theory]
    [InlineData("../../evil.ics")]
    [InlineData("/tmp/sub/evil.ics")]
    public async Task OnNativeHead_HandsTheSaverOnlyTheReducedFileName(string fileName)
    {
        ArrangeNativeHead(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(PayloadBytes),
        });

        var cut = RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Sessions/42/ics")
            .Add(c => c.FileName, fileName)
            .Add(c => c.ShareTitle, "Intro to Blazor"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        _saver.Verify(
            x => x.SaveAsync(
                "evil.ics", It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("some/directory/")]
    public async Task OnNativeHead_WithAnUnusableFileName_WarnsWithoutFetching(string fileName)
    {
        var toast = ArrangeNativeHead(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(PayloadBytes),
        });

        var cut = RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Sessions/42/ics")
            .Add(c => c.FileName, fileName)
            .Add(c => c.ShareTitle, "Intro to Blazor"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        VerifyToast(toast, "Could not download the file");
        _requestsSeen.Should().Be(0, "a name that cannot be saved must not cost a download");
        _saver.Verify(
            x => x.SaveAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnNativeHead_DefaultsToTheOctetStreamContentType()
    {
        ArrangeNativeHead(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(PayloadBytes),
        });

        var cut = RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Exports/44")
            .Add(c => c.FileName, "export-44.bin")
            .Add(c => c.ShareTitle, "Export"));
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        _saver.Verify(
            x => x.SaveAsync(
                It.IsAny<string>(), "application/octet-stream", It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private IRenderedComponent<ApiFileDownloadButton> RenderButton() =>
        RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Sessions/42/ics")
            .Add(c => c.FileName, "session-42.ics")
            .Add(c => c.ShareTitle, "Intro to Blazor")
            .Add(c => c.ContentType, "text/calendar")
            .Add(c => c.AriaLabel, "Add to calendar"));

    private void ArrangeWebHead()
    {
        // The client factory is injected even on the web path (only the click handler uses it), so
        // a never-called double keeps the anchor-rendering tests focused on the URL.
        Services.AddSingleton(HttpTestDoubles.ClientFactory(
            new CapturingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))));
        ArrangeApiSettings();
    }

    private void ArrangeApiSettings() =>
        Services.AddSingleton(Options.Create(new ApiSettings
        {
            ApiEndpoint = "http://internal-gateway/",
            WasmApiEndpoint = "https://gateway.test/",
        }));

    private void ArrangeLinkInterceptingHead()
    {
        var externalLink = new Mock<IExternalLinkService>();
        externalLink.SetupGet(x => x.InterceptsLinks).Returns(true);
        Services.AddSingleton(externalLink.Object);
    }

    private Mock<IToastService> ArrangeNativeHead(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        ArrangeWebHead();
        ArrangeLinkInterceptingHead();

        var handler = new CapturingHttpMessageHandler(request =>
        {
            _requestsSeen++;
            return respond(request);
        });
        Services.AddSingleton(HttpTestDoubles.ClientFactory(handler));

        // Last registration wins, so this recording double replaces the base's real toast service.
        var toast = new Mock<IToastService>();
        Services.AddSingleton(toast.Object);

        return toast;
    }

    private static void VerifyToast(Mock<IToastService> toast, string message) =>
        toast.Verify(t => t.Warning(message), Times.Once);
}
