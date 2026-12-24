using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Account;
using MMCA.Common.UI.Services.Capabilities.Files;
using MMCA.Common.UI.Services.Capabilities.Interop;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Account;

/// <summary>
/// The profile's "Download my data" action: it fetches the signed-in user's export with their bearer
/// token and hands it to the head's saver under the name the server suggests.
/// </summary>
public sealed class DownloadMyDataButtonTests : BunitTestBase
{
    private static readonly byte[] Export = [1, 2, 3];

    private readonly Mock<ISensitiveFileSaver> _saver = new();
    private readonly Mock<IToastService> _toast = new();

    public DownloadMyDataButtonTests()
    {
        _saver.Setup(x => x.SaveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();
        Services.AddSingleton(_saver.Object);
        Services.AddSingleton(_toast.Object);
        Services.AddSingleton(HttpTestDoubles.TokenStorage("signed-in-token"));
    }

    [Theory]
    [InlineData("user-data-42-20261223.json", "user-data-42-20261223.json")]
    [InlineData("../outside.json", "outside.json")]
    [InlineData(null, "user-data-42.json")]
    public async Task TheExport_IsSavedUnderTheServersName(string? serverName, string savedName)
    {
        var handler = Answers(() => Exported(serverName));

        await ClickAsync();

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Path.Should().Be("/users/42/export");
        request.Authorization.Should().Be("Bearer signed-in-token");
        _saver.Verify(
            x => x.SaveAsync(savedName, "application/json", Export, "My data", It.IsAny<CancellationToken>()),
            Times.Once);
        _toast.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AFailedExport_SaysSo()
    {
        Answers(() => new HttpResponseMessage(HttpStatusCode.Forbidden));

        await ClickAsync();

        _toast.Verify(x => x.Warning("Your data could not be downloaded. Please try again."), Times.Once);
    }

    private static HttpResponseMessage Exported(string? serverName)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Export) };
        if (serverName is not null)
        {
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = serverName };
        }

        return response;
    }

    private CapturingHttpMessageHandler Answers(Func<HttpResponseMessage> answer)
    {
        var handler = new CapturingHttpMessageHandler(_ => answer());
        Services.AddSingleton(HttpTestDoubles.ClientFactory(handler));
        return handler;
    }

    private Task ClickAsync()
    {
        var cut = RenderUnderTest<DownloadMyDataButton>(p => p.Add(x => x.UserId, 42));
        cut.Find("button").TextContent.Should().Contain("Download my data");
        return cut.Find("button").ClickAsync(new MouseEventArgs());
    }
}
