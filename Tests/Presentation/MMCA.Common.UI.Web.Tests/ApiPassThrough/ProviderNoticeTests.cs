using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MMCA.Common.UI.Web.ApiPassThrough;
using MMCA.Common.UI.Web.Tests.SameOriginProxy;

namespace MMCA.Common.UI.Web.Tests.ApiPassThrough;

/// <summary>
/// <c>MapProviderNotice</c>: a provider's POST reaches the hidden API byte for byte with its content
/// headers, the named headers and the caller's address, and with nothing else the caller sent. The
/// API's status and body come back, never its cookies. A body over the limit stops at the website, an
/// API that is down or silent is answered so that the provider sends the notice again, and the website
/// itself never sends one twice.
/// </summary>
public sealed class ProviderNoticeTests
{
    private const string NoticePath = "/notices/payments";
    private const string ApiPath = "/webhooks/payments";
    private const string SignatureHeader = "Stripe-Signature";
    private const string Signature = "t=1492774577,v1=5257a869e7ecebeda32affa62cdca3fa51cad7e77a0e56ff536d0ce8e108d8bd,v0=6ffbb59b2300";
    private const int DefaultLimit = 262_144;

    // Every byte value, and sequences that are no valid UTF-8: a body read as text and written back changes.
    private static readonly byte[] RawBody =
        [0xFF, 0xFE, 0x00, 0xC3, 0x28, 0xED, 0xA0, 0x80, 0x0D, 0x0A, 0x0A, .. Enumerable.Range(0, 256).Select(value => (byte)value)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheBody_ReachesTheApiByteForByte_WithItsTypeAndLength_WhateverForwardApiRequestsSays(bool forward)
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice, PassThroughSite.Forwarding(forward));
        using var request = Notice(RawBody, "application/json; charset=utf-8");

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Method.Should().Be("POST");
        received.Path.Should().Be(ApiPath);
        received.Body.Should().Equal(RawBody);
        received.Header("Content-Type").Should().Be("application/json; charset=utf-8");
        received.Header("Content-Length").Should().Be("267");
    }

    [Fact]
    public async Task TheNamedHeaders_GoAlongUnchanged()
    {
        await using var site = await PassThroughSite.StartAsync(
            endpoints => endpoints.MapProviderNotice(NoticePath, ApiPath, [SignatureHeader, "x-event-id"]));
        using var request = Notice([1, 2, 3]);
        request.Headers.TryAddWithoutValidation(SignatureHeader, Signature);
        request.Headers.TryAddWithoutValidation("X-Event-Id", "evt_1; a=\"b c\"");

        using var response = await site.SendAsync(request);

        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Header(SignatureHeader).Should().Be(Signature, "a signature is checked against exactly what the provider sent");
        received.Header("X-Event-Id").Should().Be("evt_1; a=\"b c\"", "header names have no case");
    }

    [Fact]
    public async Task NoOtherHeaderOfTheCaller_GoesAlong()
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice);
        using var request = Notice([1, 2, 3]);
        request.Content!.Headers.TryAddWithoutValidation("Content-Language", "planted");
        string[] planted =
        [
            "X-Unrelated", "Cookie", "Origin", "X-CSRF", "Forwarded",
            "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Prefix", "X-Internal-Caller-Key", "X-Synthetic-Traffic-Key",
        ];
        foreach (var name in planted)
        {
            request.Headers.TryAddWithoutValidation(name, "planted=planted");
        }

        request.Headers.TryAddWithoutValidation("Authorization", "Bearer planted");
        request.Headers.TryAddWithoutValidation("User-Agent", "planted/1.0");
        request.Headers.TryAddWithoutValidation("Referer", "https://planted.example/");

        using var response = await site.SendAsync(request);

        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Headers.Where(header => header.Value.Contains("planted", StringComparison.Ordinal)).Should().BeEmpty(
            "only the headers the mapping names may carry what a stranger wrote");
        received.Header("Cookie").Should().BeNull();
        received.Header("Authorization").Should().BeNull();
    }

    [Fact]
    public async Task ASignedInCallersSession_IsNeitherForwardedNorRefreshed()
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice);
        using var request = ProxyHost.Request(
            HttpMethod.Post, PassThroughSite.Origin + NoticePath, Jwt.Create(DateTime.UtcNow.AddMinutes(-5)), "refresh-1");
        request.Content = new ByteArrayContent([1, 2, 3]);

        using var response = await site.SendAsync(request);

        var received = site.Api.Received.Should().ContainSingle().Subject;
        received.Header("Cookie").Should().BeNull();
        received.Header("Authorization").Should().BeNull("a session cookie never becomes a bearer on a notice");
        site.Sessions.RefreshCalls.Should().Be(0);
        ProxyHost.SetCookies(response).Should().BeEmpty();
    }

    [Fact]
    public async Task AnAuthorizationHeaderTheMappingNames_GoesAlongUnchanged()
    {
        await using var site = await PassThroughSite.StartAsync(
            endpoints => endpoints.MapProviderNotice(NoticePath, ApiPath, ["Authorization"]));
        using var request = Notice([1, 2, 3]);
        request.Headers.TryAddWithoutValidation("Authorization", "Basic cHJvdmlkZXI6c2VjcmV0");

        using var response = await site.SendAsync(request);

        site.Api.Received.Should().ContainSingle().Which.Header("Authorization").Should().Be("Basic cHJvdmlkZXI6c2VjcmV0");
    }

    [Fact]
    public async Task TheQueryString_DoesNotGoAlong()
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice);
        using var request = Notice([1, 2, 3], path: NoticePath + "?tenant=other&debug=1");

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        site.Api.Received.Should().ContainSingle().Which.Query.Should().BeEmpty();
    }

    [Fact]
    public async Task ForwardedFor_IsTheCallersAddress_NeverTheOneTheCallerWrote()
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice);
        using var request = Notice([1, 2, 3]);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.66");

        using var response = await site.SendAsync(request);

        site.Api.Received.Should().ContainSingle().Which.Header("X-Forwarded-For").Should().Be(PassThroughSite.VisitorAddress);
    }

    [Fact]
    public async Task ForwardedFor_WhenTheCallersAddressIsUnknown_IsStillNotTakenFromTheCaller()
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice, visitorAddress: null);
        using var request = Notice([1, 2, 3]);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.66");

        using var response = await site.SendAsync(request);

        var received = site.Api.Received.Should().ContainSingle().Subject;
        (received.Header("X-Forwarded-For") ?? string.Empty).Should().NotContain("198.51.100.66");
    }

    // The error answers prove the second half too: the website never sends a notice again by itself,
    // not even on the 401 the same-origin proxy would refresh and replay.
    [Theory]
    [InlineData(200)]
    [InlineData(202)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task TheApisStatusAndBody_ComeBack_AndTheNoticeIsSentOnce(int status)
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice);
        site.Api.Answer = async context =>
        {
            context.Response.StatusCode = status;
            await context.Response.Body.WriteAsync(RawBody, context.RequestAborted);
        };
        using var request = ProxyHost.Request(
            HttpMethod.Post, PassThroughSite.Origin + NoticePath, Jwt.Create(DateTime.UtcNow.AddMinutes(10)), "refresh-1");
        request.Content = new ByteArrayContent([1, 2, 3]);

        using var response = await site.SendAsync(request);

        ((int)response.StatusCode).Should().Be(status);
        (await response.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(RawBody);
        site.Api.Received.Should().ContainSingle();
        site.Sessions.RefreshCalls.Should().Be(0);
    }

    [Fact]
    public async Task ASetCookieOfTheApi_DoesNotComeBack()
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice);
        site.Api.Answer = context =>
        {
            context.Response.Headers.Append("Set-Cookie", "affinity=node-3; Path=/; HttpOnly");
            context.Response.Headers.Append("Set-Cookie", "second=1; Path=/");
            return context.Response.WriteAsync("ok", context.RequestAborted);
        };
        using var request = Notice([1, 2, 3]);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        ProxyHost.SetCookies(response).Should().BeEmpty();
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("OPTIONS")]
    public async Task AnotherMethod_Is405_WithoutCallingTheApi(string method)
    {
        await using var site = await PassThroughSite.StartAsync(MapNotice);
        using var request = PassThroughSite.Request(new HttpMethod(method), NoticePath);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        site.Api.Received.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, DefaultLimit, true)]
    [InlineData(null, DefaultLimit + 1, false)]
    [InlineData(1000L, 1000, true)]
    [InlineData(1000L, 1001, false)]
    public async Task ADeclaredLengthAboveTheLimit_Is413_WithoutCallingTheApi(long? limit, int length, bool accepted)
    {
        await using var site = await PassThroughSite.StartAsync(endpoints =>
        {
            if (limit is { } bytes)
            {
                endpoints.MapProviderNotice(NoticePath, ApiPath, [SignatureHeader], maxRequestBodySize: bytes);
            }
            else
            {
                endpoints.MapProviderNotice(NoticePath, ApiPath, [SignatureHeader]);
            }
        });
        using var request = Notice(new byte[length]);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(accepted ? HttpStatusCode.NoContent : HttpStatusCode.RequestEntityTooLarge);
        site.Api.Received.Should().HaveCount(accepted ? 1 : 0);
    }

    // The contract speaks of a declared length only. Read here: a chunked body does not get around the
    // limit either. On Kestrel, because the in-process server enforces no body size.
    [Fact]
    public async Task ABodyOfUndeclaredLengthAboveTheLimit_Is413_AndNeverReachesTheApiWhole()
    {
        await using var site = await PassThroughSite.StartAsync(
            endpoints => endpoints.MapProviderNotice(NoticePath, ApiPath, [SignatureHeader], maxRequestBodySize: 1000),
            kestrel: true);
        using var client = new HttpClient { BaseAddress = site.KestrelAddress() };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(NoticePath, UriKind.Relative))
        {
            Content = new ByteArrayContent(new byte[2000]),
        };
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        site.Api.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task AnApiThatCannotBeReached_Is502_AfterOneAttempt()
    {
        using var upstream = new FailingUpstream(() => new HttpRequestException(HttpRequestError.ConnectionError, "connection refused"));
        await using var site = await PassThroughSite.StartAsync(MapNotice, upstream: upstream);
        using var request = Notice([1, 2, 3]);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway, "the provider sends a notice again that got no success");
        upstream.Attempts.Should().Be(1);
    }

    // What the transport throws when its own time ran out while the caller is still there.
    [Fact]
    public async Task AnApiThatDoesNotAnswerInTime_Is504_AfterOneAttempt()
    {
        using var upstream = new FailingUpstream(() => new TaskCanceledException("timed out", new TimeoutException()));
        await using var site = await PassThroughSite.StartAsync(MapNotice, upstream: upstream);
        using var request = Notice([1, 2, 3]);

        using var response = await site.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.GatewayTimeout);
        upstream.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task TheNotice_GoesToTheGatewayAddress()
    {
        await using var site = await PassThroughSite.StartAsync(
            MapNotice,
            new Dictionary<string, string?> { ["SameOriginApiProxy:GatewayAddress"] = "http://hidden-api:8080" });
        using var request = Notice([1, 2, 3]);

        using var response = await site.SendAsync(request);

        site.Api.Received.Should().ContainSingle().Which.Header("Host").Should().Be("hidden-api:8080");
    }

    private static void MapNotice(IEndpointRouteBuilder endpoints) =>
        endpoints.MapProviderNotice(NoticePath, ApiPath, [SignatureHeader]);

    private static HttpRequestMessage Notice(byte[] body, string contentType = "application/json", string path = NoticePath)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return PassThroughSite.Request(HttpMethod.Post, path, content);
    }
}
