using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using MMCA.Common.API.Controllers;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Auth;

public sealed class AuthControllerBaseTests
{
    private readonly Mock<IAuthenticationService> _authServiceMock = new();
    private readonly Mock<ICurrentUserService> _currentUserServiceMock = new();

    private TestAuthController CreateController() =>
        new(_authServiceMock.Object, _currentUserServiceMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

    private static AuthenticationResponse CreateAuthResponse() =>
        new("access-token", "refresh-token", DateTime.UtcNow.AddHours(1));

    // ── LoginAsync ──
    [Fact]
    public async Task LoginAsync_Success_ReturnsOkWithAuthResponse()
    {
        AuthenticationResponse authResponse = CreateAuthResponse();
        var request = new LoginRequest("test@example.com", "Password123!");
        _authServiceMock.Setup(x => x.LoginAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(authResponse));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.LoginAsync(request, CancellationToken.None);

        var okResult = result.Result as OkObjectResult;
        okResult.Should().NotBeNull();
        okResult!.StatusCode.Should().Be(StatusCodes.Status200OK);
        okResult.Value.Should().Be(authResponse);
    }

    [Fact]
    public async Task LoginAsync_Failure_ReturnsHandleFailure()
    {
        var request = new LoginRequest("test@example.com", "wrong");
        _authServiceMock.Setup(x => x.LoginAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidCredentials", "Invalid credentials")));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.LoginAsync(request, CancellationToken.None);

        var objectResult = result.Result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }

    // The login lockout (too many failed attempts) is a throttle: it answers 429, not 401, and the
    // code stays Auth.TooManyAttempts so clients can still branch on it.
    [Fact]
    public async Task LoginAsync_WhenLockedOut_Returns429WithTheLockoutCode()
    {
        var request = new LoginRequest("test@example.com", "wrong");
        _authServiceMock.Setup(x => x.LoginAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<AuthenticationResponse>(
                Error.TooManyRequests("Auth.TooManyAttempts", "Too many failed login attempts. Please try again later.")));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.LoginAsync(request, CancellationToken.None);

        var objectResult = result.Result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status429TooManyRequests);
    }

    // ── RegisterAsync ──
    [Fact]
    public async Task RegisterAsync_Success_Returns201Created()
    {
        AuthenticationResponse authResponse = CreateAuthResponse();
        var request = new RegisterRequest("new@example.com", "Password123!", "John", "Doe");
        _authServiceMock.Setup(x => x.RegisterAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(authResponse));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.RegisterAsync(request, CancellationToken.None);

        var objectResult = result.Result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status201Created);
        objectResult.Value.Should().Be(authResponse);
    }

    [Fact]
    public async Task RegisterAsync_Failure_ReturnsHandleFailure()
    {
        var request = new RegisterRequest("existing@example.com", "Password123!", "John", "Doe");
        _authServiceMock.Setup(x => x.RegisterAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<AuthenticationResponse>(
                Error.Conflict("Auth.EmailTaken", "Email already registered")));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.RegisterAsync(request, CancellationToken.None);

        var objectResult = result.Result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }

    [Fact]
    public async Task RegisterAsync_WhenConfirmationIsPending_Returns202WithTheTrimmedAddress_AndNoStore()
    {
        var request = new RegisterRequest("  new@example.com ", "Password123!", "John", "Doe");
        _authServiceMock.Setup(x => x.RegisterAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(RegistrationOutcome.ConfirmationPending));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.RegisterAsync(request, CancellationToken.None);

        var objectResult = result.Result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status202Accepted, "the account exists but no session was opened");
        objectResult.Value.Should().Be(new RegistrationPendingResponse("new@example.com"));
        sut.HttpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task RegisterAsync_WhenASessionWasOpened_Returns201WithoutTheNoStoreHeader()
    {
        AuthenticationResponse authResponse = CreateAuthResponse();
        var request = new RegisterRequest("new@example.com", "Password123!", "John", "Doe");
        _authServiceMock.Setup(x => x.RegisterAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(authResponse));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.RegisterAsync(request, CancellationToken.None);

        var objectResult = result.Result as ObjectResult;
        objectResult!.StatusCode.Should().Be(StatusCodes.Status201Created);
        objectResult.Value.Should().Be(authResponse);
        objectResult.Value.Should().NotBeOfType<RegistrationPendingResponse>();
    }

    // API-107: the base action itself answers 202 through RegistrationResult when the host requires a
    // confirmed address, so the base declares it. The type matches the one the ADC and Store overrides
    // declare: MVC reads action attributes with inherit, and a second 202 of another type would collide.
    [Fact]
    public void RegisterAsync_TheBaseActionDeclaresThe202PendingResponseBesideThe201()
    {
        var action = typeof(AuthControllerBase).GetMethod(nameof(AuthControllerBase.RegisterAsync))!;

        action.GetCustomAttributes<ProducesResponseTypeAttribute>()
            .Should().ContainSingle(a => a.StatusCode == StatusCodes.Status202Accepted)
            .Which.Type.Should().Be<RegistrationPendingResponse>();
        action.GetCustomAttributes<ProducesResponseTypeAttribute>()
            .Should().Contain(a => a.StatusCode == StatusCodes.Status201Created);
    }

    // The registration throttle answers 429 with a Retry-After, and nothing on the register path
    // answers 401 any more, so the contract declares the one and not the other.
    [Fact]
    public void RegisterAsync_DeclaresTheThrottle429AndNo401()
    {
        var action = typeof(AuthControllerBase).GetMethod(nameof(AuthControllerBase.RegisterAsync))!;
        var declared = action.GetCustomAttributes<ProducesResponseTypeAttribute>().Select(a => a.StatusCode).ToList();

        declared.Should().Contain(StatusCodes.Status429TooManyRequests);
        declared.Should().NotContain(StatusCodes.Status401Unauthorized);
    }

    // ── RefreshAsync ──
    [Fact]
    public async Task RefreshAsync_Success_ReturnsOkWithAuthResponse()
    {
        AuthenticationResponse authResponse = CreateAuthResponse();
        var request = new RefreshTokenRequest("expired-access-token", "valid-refresh-token");
        _authServiceMock.Setup(x => x.RefreshTokenAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(authResponse));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.RefreshAsync(request, CancellationToken.None);

        var okResult = result.Result as OkObjectResult;
        okResult.Should().NotBeNull();
        okResult!.StatusCode.Should().Be(StatusCodes.Status200OK);
        okResult.Value.Should().Be(authResponse);
    }

    [Fact]
    public async Task RefreshAsync_Failure_ReturnsHandleFailure()
    {
        var request = new RefreshTokenRequest("expired-access-token", "invalid-refresh-token");
        _authServiceMock.Setup(x => x.RefreshTokenAsync(request, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidRefreshToken", "Refresh token is invalid")));
        TestAuthController sut = CreateController();

        ActionResult<AuthenticationResponse> result = await sut.RefreshAsync(request, CancellationToken.None);

        var objectResult = result.Result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }

    // ── Every user-scoped action answers 401 without a user id, before touching the service ──
    [Theory]
    [InlineData(nameof(TestAuthController.RevokeAsync))]
    [InlineData(nameof(TestAuthController.GetMySessionsAsync))]
    [InlineData(nameof(TestAuthController.GetMySignInsAsync))]
    [InlineData(nameof(TestAuthController.RevokeSessionAsync))]
    [InlineData(nameof(TestAuthController.RevokeCurrentSessionAsync))]
    public async Task UserScopedAction_WhenUserIdNull_ReturnsUnauthorized(string action)
    {
        _currentUserServiceMock.Setup(x => x.UserId).Returns((int?)null);
        TestAuthController sut = CreateController();

        IActionResult? result = action switch
        {
            nameof(TestAuthController.RevokeAsync) => await sut.RevokeAsync(CancellationToken.None),
            nameof(TestAuthController.GetMySessionsAsync) => (await sut.GetMySessionsAsync(CancellationToken.None)).Result,
            nameof(TestAuthController.GetMySignInsAsync) => (await sut.GetMySignInsAsync(CancellationToken.None)).Result,
            nameof(TestAuthController.RevokeSessionAsync) => await sut.RevokeSessionAsync(Guid.NewGuid(), CancellationToken.None),
            nameof(TestAuthController.RevokeCurrentSessionAsync) => await sut.RevokeCurrentSessionAsync(CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown action."),
        };

        result.Should().BeOfType<UnauthorizedResult>();
        _authServiceMock.VerifyNoOtherCalls();
    }

    // ── RevokeAsync ──
    [Fact]
    public async Task RevokeAsync_Success_ReturnsNoContent()
    {
        const int userId = 42;
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock.Setup(x => x.RevokeAllSessionsAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        TestAuthController sut = CreateController();

        ActionResult result = await sut.RevokeAsync(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task RevokeAsync_Failure_ReturnsHandleFailure()
    {
        const int userId = 42;
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock.Setup(x => x.RevokeAllSessionsAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.NotFoundError("Auth.UserNotFound", "User not found")));
        TestAuthController sut = CreateController();

        ActionResult result = await sut.RevokeAsync(CancellationToken.None);

        var objectResult = result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }

    // ── GetMySessionsAsync ──
    [Fact]
    public async Task GetMySessionsAsync_Success_ReturnsOkWithTheSessions()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        IReadOnlyList<RefreshSessionSummaryResponse> sessions =
            [new RefreshSessionSummaryResponse(sessionId, DateTime.UtcNow, DateTime.UtcNow.AddDays(7), "203.0.113.7", "Firefox", true)];
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.GetSessionsAsync(userId, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(sessions));
        TestAuthController sut = CreateController();

        ActionResult<IReadOnlyList<RefreshSessionSummaryResponse>> result =
            await sut.GetMySessionsAsync(CancellationToken.None);

        var okResult = result.Result as OkObjectResult;
        okResult.Should().NotBeNull();
        okResult!.StatusCode.Should().Be(StatusCodes.Status200OK);
        okResult.Value.Should().BeSameAs(sessions);
    }

    [Fact]
    public async Task GetMySessionsAsync_PassesTheCallersSidClaimThrough()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.GetSessionsAsync(userId, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success<IReadOnlyList<RefreshSessionSummaryResponse>>([]));
        TestAuthController sut = CreateController();
        sut.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D"))],
            authenticationType: "Test"));

        await sut.GetMySessionsAsync(CancellationToken.None);

        _authServiceMock.Verify(
            x => x.GetSessionsAsync(userId, sessionId, It.IsAny<CancellationToken>()),
            Times.Once,
            "the current-device marker comes off the caller's own token, not from client state");
    }

    [Fact]
    public async Task GetMySessionsAsync_WithNoSidClaim_PassesNull()
    {
        const int userId = 42;
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.GetSessionsAsync(userId, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success<IReadOnlyList<RefreshSessionSummaryResponse>>([]));
        TestAuthController sut = CreateController();

        await sut.GetMySessionsAsync(CancellationToken.None);

        _authServiceMock.Verify(
            x => x.GetSessionsAsync(userId, null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── GetMySignInsAsync ──
    // Spec A assertion 4 (endpoint half): the endpoint takes no user id from the request, so the
    // only history it can read is the caller's own.
    [Fact]
    public async Task GetMySignInsAsync_AsksOnlyForTheCallersOwnHistory_AndPassesTheSidThrough()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        IReadOnlyList<SignInSummaryResponse> signIns =
            [new SignInSummaryResponse(sessionId, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, "203.0.113.7", "Firefox", null, null, true)];
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.GetSignInsAsync(It.IsAny<UserIdentifierType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(signIns));
        TestAuthController sut = CreateController();
        sut.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D"))],
            authenticationType: "Test"));

        ActionResult<IReadOnlyList<SignInSummaryResponse>> result =
            await sut.GetMySignInsAsync(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(signIns);
        _authServiceMock.Verify(x => x.GetSignInsAsync(userId, sessionId, It.IsAny<CancellationToken>()), Times.Once);
        _authServiceMock.Verify(
            x => x.GetSignInsAsync(It.Is<UserIdentifierType>(id => id != userId), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "another user's sign-ins are never read from my-sign-ins");
    }

    [Fact]
    public void GetMySignInsAsync_TakesNoUserIdFromTheRequest() =>
        typeof(AuthControllerBase).GetMethod(nameof(AuthControllerBase.GetMySignInsAsync))!
            .GetParameters()
            .Should().OnlyContain(p => p.ParameterType == typeof(CancellationToken));

    // ── RevokeSessionAsync ──
    [Fact]
    public async Task RevokeSessionAsync_Success_ReturnsNoContent()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.RevokeSessionByIdAsync(userId, sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        TestAuthController sut = CreateController();

        ActionResult result = await sut.RevokeSessionAsync(sessionId, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task RevokeSessionAsync_NotFound_Returns404ProblemDetails()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.RevokeSessionByIdAsync(userId, sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.NotFoundError("Auth.SessionNotFound", "The session was not found.")));
        TestAuthController sut = CreateController();

        ActionResult result = await sut.RevokeSessionAsync(sessionId, CancellationToken.None);

        var objectResult = result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }

    // ── RevokeCurrentSessionAsync (Store Run 4 C-64 / AI-27: Logout ends this device only) ──
    [Fact]
    public async Task RevokeCurrentSessionAsync_WithASessionClaim_RevokesOnlyThatSession()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.RevokeSessionByIdAsync(userId, sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        TestAuthController sut = CreateController();
        sut.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D"))],
            "Test"));

        ActionResult result = await sut.RevokeCurrentSessionAsync(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _authServiceMock.Verify(x => x.RevokeSessionByIdAsync(userId, sessionId, It.IsAny<CancellationToken>()), Times.Once);
        _authServiceMock.Verify(
            x => x.RevokeAllSessionsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the account's other devices stay signed in");
    }

    [Fact]
    public async Task RevokeCurrentSessionAsync_WhenTheSessionIsAlreadyGone_StillReturnsNoContent()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.RevokeSessionByIdAsync(userId, sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.NotFoundError("Auth.SessionAlreadyRevoked", "The session was already revoked.")));
        TestAuthController sut = CreateController();
        sut.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D"))],
            "Test"));

        ActionResult result = await sut.RevokeCurrentSessionAsync(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>("the device is signed out either way");
    }

    [Fact]
    public async Task RevokeCurrentSessionAsync_WithoutASessionClaim_RevokesEverySession()
    {
        const int userId = 42;
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock.Setup(x => x.RevokeAllSessionsAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        TestAuthController sut = CreateController();

        ActionResult result = await sut.RevokeCurrentSessionAsync(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _authServiceMock.Verify(
            x => x.RevokeAllSessionsAsync(userId, It.IsAny<CancellationToken>()),
            Times.Once,
            "a token minted before sid shipped names no session, so it falls back to the old sign-out");
    }

    [Fact]
    public async Task RevokeCurrentSessionAsync_OnAFailureOtherThanNotFound_ReturnsTheError()
    {
        const int userId = 42;
        var sessionId = Guid.NewGuid();
        _currentUserServiceMock.Setup(x => x.UserId).Returns(userId);
        _authServiceMock
            .Setup(x => x.RevokeSessionByIdAsync(userId, sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("Auth.StoreUnavailable", "The session store is unavailable.")));
        TestAuthController sut = CreateController();
        sut.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AuthClaimTypes.SessionId, sessionId.ToString("D"))],
            "Test"));

        ActionResult result = await sut.RevokeCurrentSessionAsync(CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().NotBe(StatusCodes.Status204NoContent);
    }

    // ── Route + authorization contract ──
    [Theory]
    [InlineData(nameof(AuthControllerBase.GetMySessionsAsync), "my-sessions")]
    [InlineData(nameof(AuthControllerBase.GetMySignInsAsync), "my-sign-ins")]
    [InlineData(nameof(AuthControllerBase.RevokeSessionAsync), "revoke/{sessionId:guid}")]
    [InlineData(nameof(AuthControllerBase.RevokeCurrentSessionAsync), "revoke/current")]
    [InlineData(nameof(AuthControllerBase.RecordCurrentSessionDeviceAsync), "sessions/current/device")]
    public void SessionActions_CarryTheirDocumentedRoute(string actionName, string expectedTemplate)
    {
        MethodInfo action = typeof(AuthControllerBase).GetMethod(actionName)!;

        action.GetCustomAttributes<HttpMethodAttribute>().Single().Template.Should().Be(expectedTemplate);
    }

    [Theory]
    [InlineData(nameof(AuthControllerBase.GetMySessionsAsync))]
    [InlineData(nameof(AuthControllerBase.GetMySignInsAsync))]
    [InlineData(nameof(AuthControllerBase.RevokeSessionAsync))]
    [InlineData(nameof(AuthControllerBase.RevokeCurrentSessionAsync))]
    [InlineData(nameof(AuthControllerBase.RecordCurrentSessionDeviceAsync))]
    public void SessionActions_RequireAuthentication(string actionName)
    {
        MethodInfo action = typeof(AuthControllerBase).GetMethod(actionName)!;

        action.GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull(
            "a device list and a per-device sign-out are both about the caller's own account");
        action.GetCustomAttribute<AllowAnonymousAttribute>().Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(AuthControllerBase.RevokeSessionAsync))]
    [InlineData(nameof(AuthControllerBase.RevokeCurrentSessionAsync))]
    public void RevokeActions_DeclareThemselvesNonIdempotent(string actionName)
    {
        MethodInfo action = typeof(AuthControllerBase).GetMethod(actionName)!;

        action.GetCustomAttribute<NonIdempotentAttribute>().Should().NotBeNull(
            "a replayed 204 would report success for a revoke that never reached the store");
    }

    [Fact]
    public void RegisterAsync_DeclaresItselfNonIdempotent()
    {
        // M137: register returns a token pair, which must never land in the replay cache.
        MethodInfo action = typeof(AuthControllerBase).GetMethod(nameof(AuthControllerBase.RegisterAsync))!;

        action.GetCustomAttribute<NonIdempotentAttribute>().Should().NotBeNull(
            "a replayed 201 would hand out cached tokens, even after the session was revoked");
        action.GetCustomAttribute<IdempotentAttribute>().Should().BeNull();
    }
}

internal sealed class TestAuthController(
    IAuthenticationService authenticationService,
    ICurrentUserService currentUserService) : AuthControllerBase(authenticationService, currentUserService);
