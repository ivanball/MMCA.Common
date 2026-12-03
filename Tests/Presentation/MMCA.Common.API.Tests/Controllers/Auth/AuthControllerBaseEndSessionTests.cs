using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Controllers;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Shared.Auth.Requests;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Auth;

/// <summary>
/// <c>POST auth/session/end</c> (<see cref="AuthControllerBase.EndSessionAsync"/>, UI-502): the
/// anonymous, token-only sign-out the Blazor web head calls when the browser deletes its session
/// cookies. It hands the token to <see cref="IAuthSessionIssuer.SignOutByRefreshTokenAsync"/> and
/// always answers 204, so the response says nothing about the token.
/// </summary>
public sealed class AuthControllerBaseEndSessionTests
{
    private readonly Mock<IAuthSessionIssuer> _issuer = new();

    [Fact]
    public async Task EndSession_HandsTheRefreshTokenToTheTokenOnlySignOut_AndAnswers204()
    {
        var result = await CreateController().EndSessionAsync(new EndSessionRequest("refresh-1"), _issuer.Object, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _issuer.Verify(i => i.SignOutByRefreshTokenAsync("refresh-1", It.IsAny<CancellationToken>()), Times.Once);
        _issuer.Verify(i => i.SignOutAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _issuer.Verify(i => i.SignOutEverywhereAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("")]
    [InlineData("refresh-unknown")]
    public async Task EndSession_ForATokenThatEndsNothing_StillAnswers204(string refreshToken)
    {
        var result = await CreateController().EndSessionAsync(new EndSessionRequest(refreshToken), _issuer.Object, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>("the answer must not reveal whether the token named a live session");
    }

    [Fact]
    public void EndSession_IsAnonymousNonIdempotentAndRoutedAtSessionEnd()
    {
        var action = typeof(AuthControllerBase).GetMethod(nameof(AuthControllerBase.EndSessionAsync))!;

        action.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull("the browser's cookies are the only credential the UI host holds");
        action.GetCustomAttribute<NonIdempotentAttribute>().Should().NotBeNull();
        action.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be("session/end");
        action.GetCustomAttribute<ProducesResponseTypeAttribute>()!.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        var body = action.GetParameters().Single(p => p.GetCustomAttribute<FromBodyAttribute>() is not null).ParameterType;
        body.Should().Be<EndSessionRequest>();
        body.GetProperties().Select(p => p.Name).Should().Equal(
            [nameof(EndSessionRequest.RefreshToken)],
            "the published contract asks only for the refresh token the endpoint reads");
    }

    private static TestAuthController CreateController() =>
        new(Mock.Of<IAuthenticationService>(), Mock.Of<ICurrentUserService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
}
