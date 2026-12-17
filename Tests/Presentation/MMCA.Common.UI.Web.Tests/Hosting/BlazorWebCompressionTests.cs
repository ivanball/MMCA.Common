using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MMCA.Common.UI.Web.Tests.Hosting;

/// <summary>
/// Specifies the response compression of <c>UseMmcaBlazorWebPipeline</c> on a TestServer: every page a
/// head renders is compressed over https, streaming included, while a body that already carries its own
/// encoding passes through untouched and Development stays uncompressed.
/// </summary>
public sealed class BlazorWebCompressionTests
{
    private const string Html = "text/html; charset=utf-8";
    private const string TestScheme = "BlazorWebCompressionTest";

    /// <summary>A safety net for the streaming test only: a buffered response would otherwise hang it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private static readonly string Page = BuildPage("page");
    private static readonly string NotFoundPage = BuildPage("not found");
    private static readonly string ErrorPage = BuildPage("error");
    private static readonly string Css = string.Concat(Enumerable.Repeat(".mud-button { color: red; }\n", 400));

    /// <summary>How an endpoint hands over its body; each takes a different path through the middleware.</summary>
    public enum BodyWriter
    {
        /// <summary>The response stream, as the same-origin proxy copies a gateway answer.</summary>
        Stream,

        /// <summary>The response pipe, as Razor components render.</summary>
        Pipe,

        /// <summary>SendFileAsync, as static assets are served.</summary>
        File,
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Production_HtmlOverHttps_IsBrotliEncoded(bool signedIn)
    {
        var builder = BlazorWebHostHarness.CreateBuilder();
        if (signedIn)
        {
            builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, SignedInUserHandler>(TestScheme, _ => { });
            builder.Services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultScheme = TestScheme;
                options.DefaultAuthenticateScheme = TestScheme;
            });
        }

        bool? sawSignedInUser = null;
        await using var app = await BlazorWebHostHarness.StartAsync(
            builder,
            afterPipeline: web => web.MapGet("/page", (HttpContext context) =>
            {
                sawSignedInUser = context.User.Identity?.IsAuthenticated;
                return Results.Content(Page, Html);
            }).AllowAnonymous());

        using var response = await GetAsync(app, "/page", "br");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sawSignedInUser.Should().Be(signedIn);
        await AssertBrotliAsync(response, Page);
    }

    [Fact]
    public async Task Production_WithoutAcceptEncoding_IsNotEncoded()
    {
        await using var app = await StartWithPagesAsync(Environments.Production);

        using var response = await GetAsync(app, "/page", acceptEncoding: null);

        await AssertPlainAsync(response, Page);
    }

    [Fact]
    public async Task Development_IsNotEncoded()
    {
        await using var app = await StartWithPagesAsync(Environments.Development);

        using var response = await GetAsync(app, "/page", "br");

        await AssertPlainAsync(response, Page);
    }

    [Fact]
    public async Task TheReExecutedNotFoundPage_IsEncoded_AndKeepsIts404()
    {
        await using var app = await StartWithPagesAsync(Environments.Production);

        using var response = await GetAsync(app, "/no-such-page", "br");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertBrotliAsync(response, NotFoundPage);
    }

    [Fact]
    public async Task TheErrorPage_IsEncoded_AndKeepsIts500()
    {
        await using var app = await StartWithPagesAsync(Environments.Production);

        using var response = await GetAsync(app, "/boom", "br");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        await AssertBrotliAsync(response, ErrorPage);
    }

    /// <summary>
    /// Precompressed static assets and the same-origin proxy write bytes that are already encoded and say
    /// so. The twin endpoint serves the same stylesheet plain and IS compressed, which proves that only
    /// the existing Content-Encoding header keeps the middleware away.
    /// </summary>
    [Theory]
    [InlineData(BodyWriter.Stream, "gzip")]
    [InlineData(BodyWriter.Stream, "br")]
    [InlineData(BodyWriter.Stream, "zstd, br, gzip")]
    [InlineData(BodyWriter.Pipe, "gzip")]
    [InlineData(BodyWriter.Pipe, "zstd, br, gzip")]
    [InlineData(BodyWriter.File, "gzip")]
    [InlineData(BodyWriter.File, "zstd, br, gzip")]
    public async Task AnAlreadyEncodedResponse_PassesThroughByteIdentical(BodyWriter writer, string acceptEncoding)
    {
        var plain = Encoding.UTF8.GetBytes(Css);
        var gzipped = Gzip(plain);
        await using var app = await BlazorWebHostHarness.StartAsync(
            BlazorWebHostHarness.CreateBuilder(),
            afterPipeline: web =>
            {
                web.MapGet("/encoded.css", context =>
                {
                    context.Response.Headers.ContentEncoding = "gzip";
                    return WriteCssAsync(context.Response, gzipped, writer);
                }).AllowAnonymous();
                web.MapGet("/plain.css", context => WriteCssAsync(context.Response, plain, writer)).AllowAnonymous();
            });

        using var encoded = await GetAsync(app, "/encoded.css", acceptEncoding);
        using var twin = await GetAsync(app, "/plain.css", acceptEncoding);

        twin.Content.Headers.ContentEncoding.Should().ContainSingle("the middleware compresses this type when nothing else has");
        encoded.StatusCode.Should().Be(HttpStatusCode.OK);
        encoded.Content.Headers.GetValues("Content-Encoding").Should().Equal("gzip");
        (await encoded.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().Equal(gzipped);
    }

    /// <summary>
    /// Streaming rendering sends the page shell first and the slow part later. Compression must flush with
    /// the page, or the visitor sees nothing until the slow part is done.
    /// </summary>
    [Fact]
    public async Task AStreamedPage_DeliversItsFirstChunkBeforeTheRestIsReady()
    {
        const string shell = "<!DOCTYPE html><html><body><p>Loading</p>";
        const string rest = "<p>Loaded</p></body></html>";
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await BlazorWebHostHarness.StartAsync(
            BlazorWebHostHarness.CreateBuilder(),
            afterPipeline: web => web.MapGet("/streamed", async context =>
            {
                context.Response.ContentType = Html;
                await context.Response.WriteAsync(shell, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                await gate.Task.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync(rest, context.RequestAborted);
            }).AllowAnonymous());
        using var client = app.GetTestClient();

        try
        {
            using var request = CreateRequest("/streamed", "br");
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .WaitAsync(HangGuard, cancellationToken);
            response.Content.Headers.ContentEncoding.Should().Equal("br");
            await using var body = new BrotliStream(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                CompressionMode.Decompress);

            var first = new byte[shell.Length];
            await body.ReadExactlyAsync(first, cancellationToken).AsTask().WaitAsync(HangGuard, cancellationToken);
            Encoding.UTF8.GetString(first).Should().Be(shell);
            gate.Task.IsCompleted.Should().BeFalse("the first chunk arrived while the endpoint was still waiting");

            gate.SetResult();
            using var reader = new StreamReader(body, Encoding.UTF8);
            (await reader.ReadToEndAsync(cancellationToken)).Should().Be(rest);
        }
        finally
        {
            // A failed assertion must not leave the endpoint waiting while the host shuts down.
            gate.TrySetResult();
        }
    }

    private static Task<WebApplication> StartWithPagesAsync(string environmentName) =>
        BlazorWebHostHarness.StartAsync(
            BlazorWebHostHarness.CreateBuilder(environmentName),
            afterPipeline: web =>
            {
                web.MapGet("/page", () => Results.Content(Page, Html)).AllowAnonymous();
                web.MapGet("/not-found", () => Results.Content(NotFoundPage, Html)).AllowAnonymous();
                web.MapGet("/boom", string () => throw new InvalidOperationException("boom")).AllowAnonymous();
                web.MapGet("/Error", () => Results.Content(ErrorPage, Html)).AllowAnonymous();
            });

    private static HttpRequestMessage CreateRequest(string path, string? acceptEncoding)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://localhost" + path));
        if (acceptEncoding is not null)
        {
            request.Headers.Add("Accept-Encoding", acceptEncoding);
        }

        return request;
    }

    private static async Task<HttpResponseMessage> GetAsync(WebApplication app, string path, string? acceptEncoding)
    {
        // The TestServer client decompresses nothing, so the test reads the bytes as they were sent.
        using var client = app.GetTestClient();
        using var request = CreateRequest(path, acceptEncoding);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task AssertBrotliAsync(HttpResponseMessage response, string expectedBody)
    {
        response.Content.Headers.ContentEncoding.Should().Equal("br");
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        response.Headers.Vary.Should().Contain("Accept-Encoding");
        await using var body = new BrotliStream(
            await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken),
            CompressionMode.Decompress);
        using var reader = new StreamReader(body, Encoding.UTF8);
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be(expectedBody);
    }

    private static async Task AssertPlainAsync(HttpResponseMessage response, string expectedBody)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentEncoding.Should().BeEmpty();
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be(expectedBody);
    }

    private static async Task WriteCssAsync(HttpResponse response, byte[] body, BodyWriter writer)
    {
        response.ContentType = "text/css";
        response.ContentLength = body.Length;
        var cancellationToken = response.HttpContext.RequestAborted;
        switch (writer)
        {
            case BodyWriter.Stream:
                await response.Body.WriteAsync(body, cancellationToken);
                break;
            case BodyWriter.Pipe:
                await response.BodyWriter.WriteAsync(body, cancellationToken);
                break;
            case BodyWriter.File:
                var path = Path.Combine(Path.GetTempPath(), $"mmca-compression-{Guid.NewGuid():N}.css");
                await File.WriteAllBytesAsync(path, body, cancellationToken);
                try
                {
                    await response.SendFileAsync(path, cancellationToken);
                }
                finally
                {
                    File.Delete(path);
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(writer), writer, "Unknown body writer.");
        }
    }

    private static byte[] Gzip(byte[] plain)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(plain);
        }

        return buffer.ToArray();
    }

    private static string BuildPage(string name) =>
        $"<!DOCTYPE html><html><head><title>{name}</title></head><body>"
        + string.Concat(Enumerable.Repeat($"<p>{name}</p>", 200))
        + "</body></html>";

    /// <summary>Authenticates every request as one fixed user.</summary>
    private sealed class SignedInUserHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-42")], TestScheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), TestScheme)));
        }
    }
}
