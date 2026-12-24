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
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Capabilities.Files;
using MMCA.Common.UI.Services.Capabilities.Interop;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Forms;

/// <summary>
/// D12 (Run 15): the opt-in authenticated download of <see cref="ApiFileDownloadButton"/>. A plain
/// browser link carries cookies but never a bearer token, so on a Blazor Server circuit (no
/// same-origin proxy) an authenticated endpoint answered 401. With <c>RequiresAuthentication</c> the
/// browser branch fetches through the authenticated API client and saves through the shipped
/// <c>saveFile</c> module (through the browser <see cref="BrowserSensitiveFileSaver"/>) instead; without it
/// the plain link is kept.
/// </summary>
public sealed class ApiFileDownloadButtonAuthenticatedTests : BunitTestBase
{
    private const string SaveFileModulePath = "./_content/MMCA.Common.UI/file-download.js";

    private static readonly byte[] PayloadBytes = "Name,Email\r\nAda,ada@example.com\r\n"u8.ToArray();

    private readonly Mock<IToastService> _toast = new();
    private int _requestsSeen;

    public ApiFileDownloadButtonAuthenticatedTests()
    {
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();
        Services.AddScoped<ISensitiveFileSaver, BrowserSensitiveFileSaver>();
        Services.AddSingleton(_toast.Object);

        // A Blazor Server head: no SameOriginApiEndpoint, so a link would reach the gateway bare.
        Services.AddSingleton(Options.Create(new ApiSettings
        {
            ApiEndpoint = "http://internal-gateway/",
            WasmApiEndpoint = "https://gateway.test/",
        }));
    }

    [Fact]
    public async Task RequiresAuthentication_OnBrowser_FetchesThroughTheClientAndSavesWithoutALink()
    {
        var handler = ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PayloadBytes) });
        var module = JSInterop.SetupModule(SaveFileModulePath);
        module.SetupVoid("saveFile", _ => true).SetVoidResult();

        var cut = RenderButton(requiresAuthentication: true);

        cut.FindAll("a").Should().BeEmpty("an authenticated download never renders a bare link");
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        handler.Requests.Should().ContainSingle()
            .Which.Uri!.AbsoluteUri.Should().Be("https://gateway.test/Tickets/roster.csv");
        var invocation = module.VerifyInvoke("saveFile");
        invocation.Arguments[0].Should().Be("roster.csv");
        invocation.Arguments[1].Should().Be("text/csv");
        _toast.Verify(t => t.Warning(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task RequiresAuthentication_OnAServerCircuit_SendsTheBearerTheComponentScopeHolds()
    {
        // A Blazor Server circuit: the component's scope holds the signed-in token, but
        // IHttpClientFactory builds the AuthDelegatingHandler in its own DI scope, whose storage
        // knows nothing of this circuit (modelled here as an empty one).
        var handler = new CapturingHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PayloadBytes) });
        using var bearer = new AuthDelegatingHandler(HttpTestDoubles.TokenStorage(accessToken: null)) { InnerHandler = handler };
        Services.AddSingleton(HttpTestDoubles.ClientFactory(bearer));
        Services.AddSingleton(HttpTestDoubles.TokenStorage("circuit-token"));
        var module = JSInterop.SetupModule(SaveFileModulePath);
        module.SetupVoid("saveFile", _ => true).SetVoidResult();

        var cut = RenderButton(requiresAuthentication: true);
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        handler.Requests.Should().ContainSingle()
            .Which.Authorization.Should().Be("Bearer circuit-token", "the download carries the circuit's own bearer");
        _toast.Verify(t => t.Warning(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task RequiresAuthentication_OnBrowser_WhenTheFetchFails_ShowsTheFailureToast()
    {
        ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var module = JSInterop.SetupModule(SaveFileModulePath);
        module.SetupVoid("saveFile", _ => true).SetVoidResult();

        var cut = RenderButton(requiresAuthentication: true);
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        _toast.Verify(t => t.Warning("Could not download the file"), Times.Once);
        module.Invocations.Should().NotContain(i => i.Identifier == "saveFile");
    }

    [Fact]
    public async Task RequiresAuthentication_WhenContentLengthIsOverMaxBytes_RefusesWithTheFailureToast()
    {
        ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PayloadBytes) });
        var module = JSInterop.SetupModule(SaveFileModulePath);
        module.SetupVoid("saveFile", _ => true).SetVoidResult();

        var cut = RenderButton(requiresAuthentication: true, maxBytes: PayloadBytes.Length - 1);
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        _toast.Verify(t => t.Warning("Could not download the file"), Times.Once);
        module.Invocations.Should().NotContain(i => i.Identifier == "saveFile", "an over-cap payload is never handed to the browser");
    }

    [Fact]
    public async Task RequiresAuthentication_WhenAChunkedBodyPassesMaxBytes_RefusesWithTheFailureToast()
    {
        ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(PayloadBytes) });
        var module = JSInterop.SetupModule(SaveFileModulePath);
        module.SetupVoid("saveFile", _ => true).SetVoidResult();

        var cut = RenderButton(requiresAuthentication: true, maxBytes: PayloadBytes.Length - 1);
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        _toast.Verify(t => t.Warning("Could not download the file"), Times.Once);
        module.Invocations.Should().NotContain(i => i.Identifier == "saveFile", "the counting copy stops a body with no Content-Length");
    }

    [Fact]
    public async Task RequiresAuthentication_AChunkedBodyAtMaxBytes_IsSaved()
    {
        ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(PayloadBytes) });
        var module = JSInterop.SetupModule(SaveFileModulePath);
        module.SetupVoid("saveFile", _ => true).SetVoidResult();

        var cut = RenderButton(requiresAuthentication: true, maxBytes: PayloadBytes.Length);
        await cut.Find("button").ClickAsync(new MouseEventArgs());

        module.VerifyInvoke("saveFile");
        _toast.Verify(t => t.Warning(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void MaxBytes_DefaultsTo25MiB() =>
        new ApiFileDownloadButton().MaxBytes.Should().Be(ApiFileDownloadButton.DefaultMaxBytes).And.Be(25L * 1024 * 1024);

    [Fact]
    public void WithoutRequiresAuthentication_OnBrowser_StillRendersThePlainLink()
    {
        ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var cut = RenderButton(requiresAuthentication: false);

        cut.Find("a").GetAttribute("href").Should().Be("https://gateway.test/Tickets/roster.csv");
        _requestsSeen.Should().Be(0, "the anonymous path streams through the browser, not the client");
    }

    [Theory]
    [InlineData(true, "button")]
    [InlineData(false, "a")]
    public void ALabel_IsShownAsText(bool requiresAuthentication, string element)
    {
        ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var cut = RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Tickets/roster.csv")
            .Add(c => c.FileName, "roster.csv")
            .Add(c => c.ShareTitle, "Ticket roster")
            .Add(c => c.Label, "Download the roster")
            .Add(c => c.RequiresAuthentication, requiresAuthentication));

        cut.Find(element).TextContent.Should().Contain("Download the roster");
    }

    [Fact]
    public async Task ABusyLabel_ReplacesTheLabelWhileTheFileIsFetched()
    {
        var saving = new TaskCompletionSource<bool>();
        var saver = new Mock<ISensitiveFileSaver>();
        saver.Setup(x => x.SaveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(saving.Task);
        Services.AddSingleton(saver.Object);
        ArrangeClient(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PayloadBytes) });
        var cut = RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Tickets/roster.csv")
            .Add(c => c.FileName, "roster.csv")
            .Add(c => c.ShareTitle, "Ticket roster")
            .Add(c => c.Label, "Download the roster")
            .Add(c => c.BusyLabel, "Preparing")
            .Add(c => c.RequiresAuthentication, true));

        var click = cut.Find("button").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Find("button").TextContent.Should().Contain("Preparing"));
        cut.Find("button").HasAttribute("disabled").Should().BeTrue();
        saving.SetResult(true);
        await click;
        cut.Find("button").TextContent.Should().Contain("Download the roster");
    }

    private IRenderedComponent<ApiFileDownloadButton> RenderButton(
        bool requiresAuthentication,
        long maxBytes = ApiFileDownloadButton.DefaultMaxBytes) =>
        RenderUnderTest<ApiFileDownloadButton>(p => p
            .Add(c => c.RelativeApiPath, "Tickets/roster.csv")
            .Add(c => c.FileName, "roster.csv")
            .Add(c => c.ShareTitle, "Ticket roster")
            .Add(c => c.ContentType, "text/csv")
            .Add(c => c.RequiresAuthentication, requiresAuthentication)
            .Add(c => c.MaxBytes, maxBytes));

    /// <summary>A body with no <c>Content-Length</c>, the shape of a chunked response.</summary>
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private CapturingHttpMessageHandler ArrangeClient(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new CapturingHttpMessageHandler(request =>
        {
            _requestsSeen++;
            return respond(request);
        });
        Services.AddSingleton(HttpTestDoubles.ClientFactory(handler));
        return handler;
    }
}
