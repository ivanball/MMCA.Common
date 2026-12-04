using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Startup.Pipeline;

namespace MMCA.Common.API.Tests.Startup.Pipeline;

/// <summary>
/// The JSON body ceiling as the default pipeline applies it: the <see cref="MiddlewarePipelineStepNames.JsonBodySizeLimit"/>
/// step of <see cref="MiddlewarePipelineBuilder.CreateDefault"/> runs right after routing in a real host.
/// A JSON request to an endpoint that states no request size of its own is refused with 413 above
/// <c>Api:MaxJsonBodyBytes</c> (default 1 MiB); a multipart upload, and an endpoint carrying
/// <c>[RequestSizeLimit]</c> or <c>[DisableRequestSizeLimit]</c>, are unaffected.
/// </summary>
public sealed class JsonBodySizeLimitStepTests
{
    private const int OneMebibyte = 1024 * 1024;

    // ── Over the default ceiling ──
    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("text/json")]
    [InlineData("application/merge-patch+json")]
    public async Task JsonBody_OneMebibytePlusOneByte_ToAnEndpointWithoutItsOwnLimit_Is413(string contentType)
    {
        await using WebApplication app = await CreateTestServerHostAsync();
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await PostAsync(client, "/json", JsonContent(OneMebibyte + 1, contentType));

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task JsonBody_ExactlyOneMebibyte_ToAnEndpointWithoutItsOwnLimit_IsAccepted()
    {
        await using WebApplication app = await CreateTestServerHostAsync();
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await PostAsync(client, "/json", JsonContent(OneMebibyte));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the ceiling is inclusive of 1 MiB");
    }

    // ── Unaffected requests ──
    [Fact]
    public async Task MultipartUpload_OneMebibytePlusOneByte_ToAnEndpointWithItsOwnLimit_IsAccepted()
    {
        await using WebApplication app = await CreateTestServerHostAsync();
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await PostAsync(client, "/upload-with-limit", MultipartContent(OneMebibyte + 1));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .Should().Be((OneMebibyte + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "the whole file must reach the endpoint");
    }

    [Fact]
    public async Task MultipartUpload_OneMebibytePlusOneByte_ToAnEndpointWithoutItsOwnLimit_IsAccepted()
    {
        await using WebApplication app = await CreateTestServerHostAsync();
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await PostAsync(client, "/upload", MultipartContent(OneMebibyte + 1));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "only JSON content types are in scope of the ceiling");
    }

    [Theory]
    [InlineData("/json-with-limit")]
    [InlineData("/json-unlimited")]
    public async Task JsonBody_OverOneMebibyte_ToAnEndpointWithExplicitSizeMetadata_IsAccepted(string path)
    {
        await using WebApplication app = await CreateTestServerHostAsync();
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await PostAsync(client, path, JsonContent(2 * OneMebibyte));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "an endpoint that states its own request size keeps it");
    }

    // ── Api:MaxJsonBodyBytes ──
    [Fact]
    public async Task JsonBody_OverAConfiguredMaxJsonBodyBytes_Is413_AndAtTheLimitIsAccepted()
    {
        await using WebApplication app = await CreateTestServerHostAsync(maxJsonBodyBytes: "1000");
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage atLimit = await PostAsync(client, "/json", JsonContent(1000));
        using HttpResponseMessage overLimit = await PostAsync(client, "/json", JsonContent(1001));

        atLimit.StatusCode.Should().Be(HttpStatusCode.OK);
        overLimit.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    // ── A body with no Content-Length (chunked) through Kestrel ──
    [Fact]
    public async Task ChunkedJsonBody_OneMebibytePlusOneByte_ThroughKestrel_Is413()
    {
        await using WebApplication app = await CreateKestrelHostAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/json", UriKind.Relative))
        {
            Content = JsonContent(OneMebibyte + 1),
        };
        request.Content.Headers.ContentLength = null;
        request.Headers.TransferEncodingChunked = true;
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, "a body without a declared length must be cut off at the same ceiling");
    }

    [Fact]
    public async Task ChunkedJsonBody_UnderOneMebibyte_ThroughKestrel_IsAccepted()
    {
        await using WebApplication app = await CreateKestrelHostAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/json", UriKind.Relative))
        {
            Content = JsonContent(1_000_000),
        };
        request.Content.Headers.ContentLength = null;
        request.Headers.TransferEncodingChunked = true;
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ── Helpers ──
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = content };
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>A valid JSON object of exactly <paramref name="totalBytes"/> UTF-8 bytes.</summary>
    private static ByteArrayContent JsonContent(int totalBytes, string contentType = "application/json")
    {
        const string prefix = "{\"d\":\"";
        const string suffix = "\"}";
        var json = prefix + new string('x', totalBytes - prefix.Length - suffix.Length) + suffix;
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        bytes.Length.Should().Be(totalBytes);

        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return content;
    }

    private static MultipartFormDataContent MultipartContent(int totalBytes)
    {
        var file = new ByteArrayContent(new byte[totalBytes]);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var content = new MultipartFormDataContent();
        content.Add(file, "file", "upload.bin");
        return content;
    }

    private static Task<WebApplication> CreateTestServerHostAsync(string? maxJsonBodyBytes = null) =>
        CreateHostAsync(useTestServer: true, maxJsonBodyBytes);

    private static Task<WebApplication> CreateKestrelHostAsync() =>
        CreateHostAsync(useTestServer: false, maxJsonBodyBytes: null);

    private static async Task<WebApplication> CreateHostAsync(bool useTestServer, string? maxJsonBodyBytes)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        if (useTestServer)
        {
            builder.WebHost.UseTestServer();
        }
        else
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        }

        builder.Logging.ClearProviders();
        if (maxJsonBodyBytes is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Api:MaxJsonBodyBytes"] = maxJsonBodyBytes,
            });
        }

        WebApplication app = builder.Build();

        // The default pipeline's routing step followed by the ceiling step, exactly as
        // UseCommonMiddlewarePipeline applies them.
        IReadOnlyList<MiddlewarePipelineStep> steps = MiddlewarePipelineBuilder.CreateDefault().Build();
        steps.Single(step => step.Name == MiddlewarePipelineStepNames.Routing).Configure(app);
        steps.Single(step => step.Name == MiddlewarePipelineStepNames.JsonBodySizeLimit).Configure(app);

        app.MapPost("/json", ReadJsonBodyAsync);
        app.MapPost("/json-with-limit", (JsonElement body) => Results.Ok())
            .WithMetadata(new RequestSizeLimitAttribute(16 * OneMebibyte));
        app.MapPost("/json-unlimited", (JsonElement body) => Results.Ok())
            .WithMetadata(new DisableRequestSizeLimitAttribute());
        app.MapPost("/upload", ReadUploadAsync);
        app.MapPost("/upload-with-limit", ReadUploadAsync)
            .WithMetadata(new RequestSizeLimitAttribute(16 * OneMebibyte));

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    /// <summary>Reads the whole body whatever its JSON media type, so the ceiling is the only thing that can refuse it.</summary>
    private static async Task<IResult> ReadJsonBodyAsync(HttpRequest request)
    {
        await using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, request.HttpContext.RequestAborted);
        return Results.Text(buffer.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task<IResult> ReadUploadAsync(HttpRequest request)
    {
        IFormCollection form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        long length = form.Files.Sum(file => file.Length);
        return Results.Text(length.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
