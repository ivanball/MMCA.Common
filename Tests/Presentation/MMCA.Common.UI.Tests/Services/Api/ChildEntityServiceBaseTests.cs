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
/// Pins the join-entity contract of <see cref="ChildEntityServiceBase"/> through a minimal concrete
/// subclass: POST of the join payload to the configured endpoint (both the overload that reads the
/// created DTO back and the one for a 204 endpoint), each POST carrying an <c>Idempotency-Key</c>
/// held across every retry attempt, DELETE by id under it (404 arrives as a
/// <see cref="ErrorType.NotFound"/> failure rather than <see langword="false"/>), the named
/// APIClient, the Bearer-token plumbing via <see cref="AuthenticatedServiceBase"/>, and domain-error
/// extraction via <see cref="MMCA.Common.Shared.Http.ProblemDetailsResultReader"/>.
/// </summary>
public sealed class ChildEntityServiceBaseTests
{
    private sealed record MembershipDto
    {
        public required int Id { get; init; }

        public int MemberId { get; init; }
    }

    private sealed class MembershipService(IHttpClientFactory httpClientFactory, ITokenStorageService tokenStorageService)
        : ChildEntityServiceBase(httpClientFactory, tokenStorageService, "teams/5/members")
    {
        /// <summary>The endpoint that answers with the created join row.</summary>
        public Task<Result<MembershipDto>> AddAsync(object request, CancellationToken cancellationToken) =>
            PostAsync<MembershipDto>(request, cancellationToken);

        /// <summary>The endpoint that answers 204, so no body is asked for.</summary>
        public Task<Result> AddWithoutResponseAsync(object request, CancellationToken cancellationToken) =>
            PostAsync(request, cancellationToken);

        public Task<Result> RemoveAsync(string id, CancellationToken cancellationToken) =>
            DeleteByIdAsync(id, cancellationToken);
    }

    private sealed record Mocks(StubHttpMessageHandler Handler, StubHttpClientFactory Factory);

    private const string DomainErrorJson =
        """{"title":"Domain Exception","detail":"Member already belongs to the team."}""";

    private const string ValidationErrorJson =
        """{"title":"Validation Exception","errors":{"MemberId":["The member does not exist."]}}""";

    private static (MembershipService Sut, Mocks Mocks) CreateSut(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        string? token = "stored-access-token")
    {
        var handler = new StubHttpMessageHandler(responder);
        var factory = new StubHttpClientFactory(handler);
        var tokenStorage = new Mock<ITokenStorageService>();
        tokenStorage.Setup(s => s.GetAccessTokenAsync()).ReturnsAsync(token);
        return (new MembershipService(factory, tokenStorage.Object), new Mocks(handler, factory));
    }

    private static string? IdempotencyKeyOf(HttpRequestMessage request) =>
        request.Headers.TryGetValues(IdempotencyHeaders.IdempotencyKey, out var values)
            ? string.Join(",", values)
            : null;

    private static HttpResponseMessage CreatedMembership() =>
        new(HttpStatusCode.Created)
        {
            Content = JsonContent.Create(new MembershipDto { Id = 9, MemberId = 42 }),
        };

    // == PostAsync with a response body ==
    [Fact]
    public async Task PostAsync_PostsJoinPayloadToEndpoint_ReturnsCreatedDto()
    {
        var (sut, mocks) = CreateSut(_ => CreatedMembership());

        var result = await sut.AddAsync(new { TeamId = 5, MemberId = 42 }, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Id.Should().Be(9);
        mocks.Factory.LastClientName.Should().Be("APIClient");
        mocks.Handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        mocks.Handler.LastRequest.Uri!.PathAndQuery.Should().Be("/teams/5/members");
        mocks.Handler.LastRequest.Body.Should().Contain("42");
        mocks.Handler.LastRequest.Authorization!.ToString().Should().Be("Bearer stored-access-token");
    }

    // == PostAsync without a response body ==
    [Fact]
    public async Task PostAsyncWithoutResponse_OnNoContent_Succeeds()
    {
        // A join endpoint that answers 204 is not a failure: the overload that asks for no value is
        // the one to use there, and the generic overload would report an empty body instead.
        var (sut, mocks) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var result = await sut.AddWithoutResponseAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        mocks.Handler.LastRequest.Uri!.PathAndQuery.Should().Be("/teams/5/members");
    }

    // == Idempotency-Key on the join POSTs (G21-5) ==
    [Fact]
    public async Task PostAsync_BothOverloads_SendAFreshIdempotencyKeyPerCall()
    {
        var keys = new List<string?>();
        var (sut, _) = CreateSut(request =>
        {
            keys.Add(IdempotencyKeyOf(request));
            return CreatedMembership();
        });

        await sut.AddAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);
        await sut.AddWithoutResponseAsync(new { MemberId = 43 }, TestContext.Current.CancellationToken);

        keys.Should().HaveCount(2);
        keys.Should().AllSatisfy(key => key.Should().MatchRegex("^[0-9a-f]{32}$", "the key is a compact-form GUID"));
        keys[0].Should().NotBe(keys[1], "each logical join create is its own operation");
    }

    [Fact]
    public async Task PostAsync_WhenAnAttemptFails_RetriesWithTheSameKey()
    {
        var keys = new List<string?>();
        var (sut, _) = CreateSut(request =>
        {
            keys.Add(IdempotencyKeyOf(request));
            return keys.Count == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : CreatedMembership();
        });

        var result = await sut.AddAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue("the shared retry policy resends a keyed POST after a 503");
        result.Value!.Id.Should().Be(9);
        keys.Should().HaveCount(2);
        keys[0].Should().MatchRegex("^[0-9a-f]{32}$");
        keys[1].Should().Be(
            keys[0],
            "a fresh key per attempt would let a retried join create meet a duplicate-row refusal instead of a replay");
    }

    [Fact]
    public async Task PostAsyncWithoutResponse_WhenAnAttemptFails_RetriesWithTheSameKey()
    {
        var keys = new List<string?>();
        var (sut, _) = CreateSut(request =>
        {
            keys.Add(IdempotencyKeyOf(request));
            return new HttpResponseMessage(keys.Count == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.NoContent);
        });

        var result = await sut.AddWithoutResponseAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        keys.Should().HaveCount(2);
        keys[1].Should().Be(keys[0]);
    }

    [Fact]
    public async Task DeleteByIdAsync_SendsNoIdempotencyKey()
    {
        string? key = "unset";
        var (sut, _) = CreateSut(request =>
        {
            key = IdempotencyKeyOf(request);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        await sut.RemoveAsync("42", TestContext.Current.CancellationToken);

        key.Should().BeNull("a DELETE is naturally idempotent");
    }

    // UI-402: the join DELETE goes through the shared retry path like EntityServiceBase.DeleteAsync.
    [Fact]
    public async Task DeleteByIdAsync_WhenAnAttemptFails_RetriesThroughTheSharedPolicy()
    {
        var attempts = 0;
        var (sut, _) = CreateSut(_ =>
        {
            attempts++;
            return new HttpResponseMessage(attempts == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent);
        });

        var result = await sut.RemoveAsync("42", TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue("a DELETE is replay-safe, so a 503 is retried instead of failing the remove");
        attempts.Should().Be(2);
    }

    // == Bearer-token plumbing ==
    [Fact]
    public async Task PostAsyncAndDeleteByIdAsync_AttachBearerTokenToEveryRequest()
    {
        var (sut, mocks) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await sut.AddWithoutResponseAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);
        await sut.RemoveAsync("42", TestContext.Current.CancellationToken);

        mocks.Handler.Requests.Should().HaveCount(2);
        mocks.Handler.Requests.Should().AllSatisfy(r =>
            r.Authorization!.ToString().Should().Be("Bearer stored-access-token"));
    }

    [Fact]
    public async Task PostAsync_WithNoStoredToken_SendsAnonymousRequest()
    {
        var (sut, mocks) = CreateSut(_ => CreatedMembership(), token: null);

        var result = await sut.AddAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        mocks.Handler.LastRequest.Authorization.Should().BeNull();
    }

    // == Failure mapping ==
    [Fact]
    public async Task PostAsync_WithDomainErrorPayload_FailsWithTheDetailAsMessage()
    {
        var (sut, _) = CreateSut(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.BadRequest, DomainErrorJson));

        var result = await sut.AddAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Http.400");
        error.Message.Should().Be("Member already belongs to the team.");
        error.Type.Should().Be(ErrorType.Validation);
    }

    [Fact]
    public async Task PostAsync_WithValidationErrors_FailsOncePerMessageKeyedByProperty()
    {
        var (sut, _) = CreateSut(_ => StubHttpMessageHandler.CreateResponse(
            HttpStatusCode.BadRequest, ValidationErrorJson));

        var result = await sut.AddAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Validation.MemberId");
        error.Target.Should().Be("MemberId");
        error.Message.Should().Be("The member does not exist.");
    }

    [Fact]
    public async Task PostAsync_WithUnrecognizedFailure_FailsWithTheStatusCode()
    {
        var (sut, _) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.Conflict));

        var result = await sut.AddAsync(new { MemberId = 42 }, TestContext.Current.CancellationToken);

        // A body-less 409 still types itself: the status is the only thing the reader has, and it is
        // enough for the page to say the join already exists.
        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Http.409");
        error.Type.Should().Be(ErrorType.Conflict);
    }

    // == DeleteByIdAsync ==
    [Fact]
    public async Task DeleteByIdAsync_DeletesChildRoute_Succeeds()
    {
        var (sut, mocks) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var result = await sut.RemoveAsync("42", TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        mocks.Handler.LastRequest.Method.Should().Be(HttpMethod.Delete);
        mocks.Handler.LastRequest.Uri!.PathAndQuery.Should().Be("/teams/5/members/42");
    }

    [Fact]
    public async Task DeleteByIdAsync_OnNotFound_FailsAsNotFound()
    {
        // The old contract collapsed "there was nothing to remove" and "the remove failed" into one
        // false. A typed NotFound failure keeps the two apart at the call site.
        var (sut, _) = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await sut.RemoveAsync("42", TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Http.404");
        error.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task DeleteByIdAsync_WithDomainErrorPayload_ReturnsTheDescribedFailure()
    {
        var (sut, _) = CreateSut(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.BadRequest, DomainErrorJson));

        var result = await sut.RemoveAsync("42", TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Message.Should().Be("Member already belongs to the team.");
    }
}
