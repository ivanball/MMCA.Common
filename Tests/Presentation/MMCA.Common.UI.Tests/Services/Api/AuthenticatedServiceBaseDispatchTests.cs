using System.Net;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Services.Api;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Tests.Infrastructure;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Api;

/// <summary>
/// Pins the central dispatch on <see cref="AuthenticatedServiceBase"/> (G21-4): a non-CRUD service
/// that derives from it directly, not from <see cref="EntityServiceBase{TEntityDTO, TId}"/>, sends
/// through the shared retry policy with its <c>Idempotency-Key</c> and <c>If-Match</c> held across
/// every attempt, reads the outcome back as a <see cref="Result"/>, and can build the same keyed,
/// authenticated client by hand for a dispatch the helper cannot express.
/// </summary>
public sealed class AuthenticatedServiceBaseDispatchTests
{
    private sealed record ReportDto(int Id);

    private sealed class ReportService(IHttpClientFactory httpClientFactory, ITokenStorageService tokenStorageService)
        : AuthenticatedServiceBase(httpClientFactory, tokenStorageService)
    {
        public Task<Result<ReportDto>> RunAsync(string? key, string? ifMatch, CancellationToken cancellationToken) =>
            SendRequestAsync<ReportDto>(
                httpClient => httpClient.PostAsJsonAsync(new Uri("reports/run", UriKind.Relative), new { Year = 2026 }, cancellationToken),
                cancellationToken,
                key,
                ifMatch);

        public Task<Result> ArchiveAsync(CancellationToken cancellationToken) =>
            SendRequestAsync(
                httpClient => httpClient.PutAsync(new Uri("reports/7/archive", UriKind.Relative), content: null, cancellationToken),
                cancellationToken);

        public Task<HttpClient> BuildClientAsync(string? key, string? ifMatch) => CreateRequestClientAsync(key, ifMatch);
    }

    [Fact]
    public async Task SendRequestAsync_HoldsTheKeyAndIfMatchAcrossARetry_AndReadsTheBody()
    {
        var keys = new List<string?>();
        var tags = new List<string?>();
        var (sut, _) = CreateSut(request =>
        {
            keys.Add(HeaderOf(request, IdempotencyHeaders.IdempotencyKey));
            tags.Add(HeaderOf(request, ConcurrencyETag.IfMatchHeaderName));
            return keys.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ReportDto(7)) };
        });

        var result = await sut.RunAsync("key-1", "\"v1\"", TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(new ReportDto(7));
        keys.Should().Equal("key-1", "key-1");
        tags.Should().Equal("\"v1\"", "\"v1\"");
    }

    [Fact]
    public async Task SendRequestAsync_ReturnsTheApiFailure_AsAResult()
    {
        var (sut, _) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.Conflict));

        var result = await sut.RunAsync("key-1", ifMatch: null, TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Conflict);
    }

    [Fact]
    public async Task SendRequestAsyncWithoutBody_SucceedsOnNoContent_AndSendsNoKey()
    {
        string? key = "unset";
        var (sut, mocks) = CreateSut(request =>
        {
            key = HeaderOf(request, IdempotencyHeaders.IdempotencyKey);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var result = await sut.ArchiveAsync(TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        key.Should().BeNull();
        mocks.LastRequest.Authorization!.ToString().Should().Be("Bearer stored-access-token");
    }

    [Fact]
    public async Task CreateRequestClientAsync_AttachesTheBearerKeyAndIfMatch()
    {
        var (sut, _) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        using var client = await sut.BuildClientAsync("key-1", "\"v1\"");

        client.DefaultRequestHeaders.Authorization!.ToString().Should().Be("Bearer stored-access-token");
        client.DefaultRequestHeaders.GetValues(IdempotencyHeaders.IdempotencyKey).Should().Equal("key-1");
        client.DefaultRequestHeaders.GetValues(ConcurrencyETag.IfMatchHeaderName).Should().Equal("\"v1\"");
    }

    [Fact]
    public async Task CreateRequestClientAsync_AddsNoOptionalHeader_WhenNoneIsGiven()
    {
        var (sut, _) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        using var client = await sut.BuildClientAsync(null, " ");

        client.DefaultRequestHeaders.Contains(IdempotencyHeaders.IdempotencyKey).Should().BeFalse();
        client.DefaultRequestHeaders.Contains(ConcurrencyETag.IfMatchHeaderName).Should().BeFalse();
    }

    private static (ReportService Sut, StubHttpMessageHandler Handler) CreateSut(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHttpMessageHandler(responder);
        var tokenStorage = new Mock<ITokenStorageService>();
        tokenStorage.Setup(s => s.GetAccessTokenAsync()).ReturnsAsync("stored-access-token");
        return (new ReportService(new StubHttpClientFactory(handler), tokenStorage.Object), handler);
    }

    private static string? HeaderOf(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
}
