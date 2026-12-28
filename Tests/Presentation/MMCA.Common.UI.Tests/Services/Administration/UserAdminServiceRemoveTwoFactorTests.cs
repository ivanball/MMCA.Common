using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Services.Administration;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Tests.Infrastructure;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Administration;

/// <summary>
/// <see cref="IUserAdminActionsUIService.RemoveTwoFactorAsync"/>: one bearer-authenticated
/// <c>POST Admin/Users/{id}/two-factor/remove</c> carrying the identity check, its answer, the API's own
/// refusal as a failed <see cref="Result"/>, and no second attempt when the first one failed.
/// </summary>
public sealed class UserAdminServiceRemoveTwoFactorTests : IDisposable
{
    private const string StoredAccessToken = "stored-access-token";
    private const string Check = "Passport shown on a video call";

    private readonly Mock<ITokenStorageService> _tokenStorage = new();

    private StubHttpMessageHandler _handler = StubHttpMessageHandler.RespondingWith(HttpStatusCode.NotFound);

    public UserAdminServiceRemoveTwoFactorTests() =>
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).ReturnsAsync(StoredAccessToken);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _handler.Dispose();

    [Fact]
    public async Task RemoveTwoFactorAsync_PostsTheCheckToTheUsersRemovalEndpoint_WithTheBearerToken()
    {
        var sut = CreateSut(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, """{ "personNotified": true }"""));

        await sut.RemoveTwoFactorAsync(42, Check, Ct);

        _handler.CallCount.Should().Be(1);
        _handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        _handler.LastRequest.Uri!.PathAndQuery.Should().Be("/Admin/Users/42/two-factor/remove", "the check belongs in no address");
        _handler.LastRequest.Authorization!.Parameter.Should().Be(StoredAccessToken);
        JsonElement.Parse(_handler.LastRequest.Body!).GetProperty("identityCheck").GetString().Should().Be(Check);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoveTwoFactorAsync_SaysWhetherThePersonWasNotified(bool notified)
    {
        var body = notified ? """{ "personNotified": true }""" : """{ "personNotified": false }""";
        var sut = CreateSut(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.OK, body));

        var result = await sut.RemoveTwoFactorAsync(42, Check, Ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(new TwoFactorRemovalResponse(notified));
    }

    [Fact]
    public async Task RemoveTwoFactorAsync_WhenRefused_ReportsTheApisOwnFailure()
    {
        const string body = """{ "title": "Conflict", "status": 409, "errors": [ { "code": "Authentication.TwoFactorNotEnrolled", "message": "Not on.", "type": "Conflict" } ] }""";
        var sut = CreateSut(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.Conflict, body));

        var result = await sut.RemoveTwoFactorAsync(42, Check, Ct);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Authentication.TwoFactorNotEnrolled");
        error.Type.Should().Be(ErrorType.Conflict);
    }

    // The first attempt may have removed the factor before its answer was lost: a second one would
    // report a conflict for a removal that worked.
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RemoveTwoFactorAsync_WhenTheApiFails_IsNotSentAgain(HttpStatusCode status)
    {
        var sut = CreateSut(_ => StubHttpMessageHandler.CreateResponse(status));

        var result = await sut.RemoveTwoFactorAsync(42, Check, Ct);

        result.IsFailure.Should().BeTrue();
        _handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task RemoveTwoFactorAsync_WhenTheConnectionFails_IsNotSentAgain()
    {
        var sut = CreateSut(_ => throw new HttpRequestException("connection reset"));

        bool succeeded;
        try
        {
            succeeded = (await sut.RemoveTwoFactorAsync(42, Check, Ct)).IsSuccess;
        }
        catch (HttpRequestException)
        {
            succeeded = false;
        }

        succeeded.Should().BeFalse();
        _handler.CallCount.Should().Be(1);
    }

    private UserAdminService<AdminUserDto> CreateSut(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _handler.Dispose();
        _handler = new StubHttpMessageHandler(responder);
        return new UserAdminService<AdminUserDto>(new StubHttpClientFactory(_handler), _tokenStorage.Object);
    }

    /// <summary>Stand-in for an app's administration user DTO; the removal never reads it.</summary>
    public sealed record AdminUserDto(UserIdentifierType Id);
}
