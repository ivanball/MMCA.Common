using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Services.Api;

namespace MMCA.Common.UI.Tests.Services.Api;

/// <summary>
/// <see cref="ApiFileFetcher"/>: the file read <c>ApiFileDownloadButton</c> and the apps' data-export
/// clients share. A success carries the bytes, the <c>Content-Disposition</c> file name and the content
/// type; a server failure keeps the API's error; a transport timeout becomes a failure; a body over the
/// cap is refused whether or not it states its length; the bearer comes from the caller's storage when
/// one is passed and from the client otherwise.
/// </summary>
public sealed class ApiFileFetcherTests
{
    private static readonly Uri ExportUri = new("users/7/export", UriKind.Relative);

    private static readonly byte[] Payload = "{\"name\":\"Ada\"}"u8.ToArray();

    [Fact]
    public async Task Success_CarriesTheBytesTheDispositionFileNameAndTheContentType()
    {
        using var client = Client(_ => FileResponse(new ByteArrayContent(Payload), "\"export-7.json\""));

        var result = await ApiFileFetcher.GetAsync(client, ExportUri, cancellationToken: TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Content.Should().Equal(Payload);
        result.Value.FileName.Should().Be("export-7.json", "the surrounding quotes are removed");
        result.Value.ContentType.Should().Be("application/json");
    }

    [Fact]
    public async Task Success_PrefersTheEncodedFileName()
    {
        using var client = Client(_ =>
        {
            var response = FileResponse(new ByteArrayContent(Payload), "\"export.json\"");
            response.Content.Headers.ContentDisposition!.FileNameStar = "exportacion-7.json";
            return response;
        });

        var result = await ApiFileFetcher.GetAsync(client, ExportUri, cancellationToken: TestContext.Current.CancellationToken);

        result.Value!.FileName.Should().Be("exportacion-7.json");
    }

    [Fact]
    public async Task Success_WithoutDispositionOrType_LeavesThemNull()
    {
        using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) });

        var result = await ApiFileFetcher.GetAsync(client, ExportUri, cancellationToken: TestContext.Current.CancellationToken);

        result.Value!.FileName.Should().BeNull();
        result.Value.ContentType.Should().BeNull();
    }

    [Fact]
    public async Task WithTokenStorage_TheCallersBearerIsSetOnTheRequest()
    {
        var handler = new CapturingHttpMessageHandler(_ => FileResponse(new ByteArrayContent(Payload), "\"a.json\""));
        using var client = new HttpClient(handler) { BaseAddress = HttpTestDoubles.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "handler-scope-token");

        await ApiFileFetcher.GetAsync(
            client, ExportUri, HttpTestDoubles.TokenStorage("circuit-token"), cancellationToken: TestContext.Current.CancellationToken);

        handler.Requests.Should().ContainSingle()
            .Which.Authorization.Should().Be("Bearer circuit-token", "the request header wins over the client default");
    }

    [Fact]
    public async Task WithoutTokenStorage_TheClientsOwnBearerIsUsed()
    {
        var handler = new CapturingHttpMessageHandler(_ => FileResponse(new ByteArrayContent(Payload), "\"a.json\""));
        using var client = new HttpClient(handler) { BaseAddress = HttpTestDoubles.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "service-token");

        await ApiFileFetcher.GetAsync(client, ExportUri, cancellationToken: TestContext.Current.CancellationToken);

        handler.Requests.Should().ContainSingle().Which.Authorization.Should().Be("Bearer service-token");
    }

    [Fact]
    public async Task AnEmptyStoredToken_SendsNoBearerOfItsOwn()
    {
        var handler = new CapturingHttpMessageHandler(_ => FileResponse(new ByteArrayContent(Payload), "\"a.json\""));
        using var client = new HttpClient(handler) { BaseAddress = HttpTestDoubles.BaseAddress };

        await ApiFileFetcher.GetAsync(
            client, ExportUri, HttpTestDoubles.TokenStorage(accessToken: null), cancellationToken: TestContext.Current.CancellationToken);

        handler.Requests.Should().ContainSingle().Which.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task AServerFailure_KeepsTheApisError()
    {
        using var client = Client(_ => HttpTestDoubles.ProblemResponse("Not yours", statusCode: HttpStatusCode.Forbidden));

        var result = await ApiFileFetcher.GetAsync(client, ExportUri, cancellationToken: TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Http.403");
        error.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public async Task ATransientFailure_IsRetriedWithAFreshRequest()
    {
        var statuses = new Queue<HttpStatusCode>([HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK]);
        var handler = new CapturingHttpMessageHandler(_ => statuses.Dequeue() == HttpStatusCode.OK
            ? FileResponse(new ByteArrayContent(Payload), "\"a.json\"")
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var client = new HttpClient(handler) { BaseAddress = HttpTestDoubles.BaseAddress };

        var result = await ApiFileFetcher.GetAsync(
            client, ExportUri, HttpTestDoubles.TokenStorage("circuit-token"), cancellationToken: TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        handler.Requests.Should().HaveCount(2).And.OnlyContain(r => r.Authorization == "Bearer circuit-token");
    }

    [Fact]
    public async Task AClientTimeout_BecomesAFailure()
    {
        using var client = Client(_ => throw new TaskCanceledException("client timeout"));

        var result = await ApiFileFetcher.GetAsync(client, ExportUri, cancellationToken: TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be(HttpResultExecutor.TimeoutErrorCode);
    }

    [Fact]
    public async Task TheCallersCancellation_Propagates()
    {
        using var client = Client(_ => FileResponse(new ByteArrayContent(Payload), "\"a.json\""));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => ApiFileFetcher.GetAsync(client, ExportUri, cancellationToken: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task AContentLengthOverTheCap_IsRefused()
    {
        using var client = Client(_ => FileResponse(new ByteArrayContent(Payload), "\"a.json\""));

        var result = await ApiFileFetcher.GetAsync(
            client, ExportUri, maxBytes: Payload.Length - 1, cancellationToken: TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be(ApiFileFetcher.TooLargeErrorCode);
    }

    [Fact]
    public async Task AChunkedBodyOverTheCap_IsRefused()
    {
        using var client = Client(_ => FileResponse(new UnknownLengthContent(Payload), "\"a.json\""));

        var result = await ApiFileFetcher.GetAsync(
            client, ExportUri, maxBytes: Payload.Length - 1, cancellationToken: TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be(ApiFileFetcher.TooLargeErrorCode);
    }

    [Fact]
    public async Task AChunkedBodyAtTheCap_IsRead()
    {
        using var client = Client(_ => FileResponse(new UnknownLengthContent(Payload), "\"a.json\""));

        var result = await ApiFileFetcher.GetAsync(
            client, ExportUri, maxBytes: Payload.Length, cancellationToken: TestContext.Current.CancellationToken);

        result.Value!.Content.Should().Equal(Payload);
    }

    [Fact]
    public async Task ANonPositiveCap_IsRejected()
    {
        using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var act = () => ApiFileFetcher.GetAsync(client, ExportUri, maxBytes: 0);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void TheDefaultCapIs25MiB() =>
        ApiFileFetcher.DefaultMaxBytes.Should().Be(25L * 1024 * 1024);

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new CapturingHttpMessageHandler(respond)) { BaseAddress = HttpTestDoubles.BaseAddress };

    private static HttpResponseMessage FileResponse(HttpContent content, string quotedFileName)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = quotedFileName };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>A body with no <c>Content-Length</c>, the shape of a chunked response.</summary>
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
