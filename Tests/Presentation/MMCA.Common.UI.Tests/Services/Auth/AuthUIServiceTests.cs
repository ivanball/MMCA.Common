#pragma warning disable VSTHRD002 // Synchronous wait on an already-completed task raised by the auth state provider

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Passkeys;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Services;
using MMCA.Common.UI.Services.Api;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Auth.Transitions;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Services.Capabilities.Notifications;
using MMCA.Common.UI.Tests.Infrastructure;
using Moq;
using TestContext = Xunit.TestContext;

namespace MMCA.Common.UI.Tests.Services.Auth;

/// <summary>
/// Verifies <see cref="AuthUIService"/> now that every API call returns a <see cref="Result"/>
/// instead of a nullable payload plus a <c>LastError</c> property.
/// <para>
/// Three contracts are pinned here. First, the <b>failure travels with the call</b>: the server's own
/// code, message and <see cref="ErrorType"/> survive the round trip through
/// <see cref="MMCA.Common.Shared.Http.ProblemDetailsResultReader"/>, and a request that never reached
/// a server becomes a transport failure rather than an exception. Second, a <b>2xx is not
/// automatically a success</b>: tokens that cannot be persisted (SSR prerender) and a response
/// carrying no access token are both reported as failures with their own codes. Third, the
/// <b>sign-out path is unconditional</b>: local tokens are cleared and auth state is notified whatever
/// the server or the push unregistration did.
/// </para>
/// </summary>
public sealed class AuthUIServiceTests : IDisposable
{
    private const string StoredAccessToken = "stored-access-token";

    /// <summary>The list page whose persisted search leaked to the next account (Store Run 3 D7).</summary>
    private const string MyOrdersRoute = "/my-orders";

    /// <summary>An MMCA error array: every field round-trips, including the <c>type</c>.</summary>
    private const string MmcaErrorBody = """{ "title": "Unauthorized", "status": 401, "errors": [ { "code": "Auth.InvalidCredentials", "message": "Email or password is incorrect.", "type": "Unauthorized" } ] }""";

    /// <summary>A plain ProblemDetails body: no machine-readable code, so one is synthesized.</summary>
    private const string PlainProblemBody = """{ "title": "Unauthorized", "status": 401, "detail": "Your session has ended." }""";

    /// <summary>The ASP.NET Core validation-dictionary shape.</summary>
    private const string ValidationProblemBody = """{ "title": "One or more validation errors occurred.", "status": 400, "errors": { "Email": [ "That email address is already registered." ] } }""";

    /// <summary>The register answer behind the email gate (202 Accepted): the address, no tokens.</summary>
    private const string PendingBody = """{ "email": "user@test.com" }""";

    /// <summary>Exactly the camelCase wire shape the sessions endpoint emits.</summary>
    private const string SessionsBody = """[ { "sessionId": "11111111-1111-1111-1111-111111111111", "createdAt": "2026-08-01T09:30:00Z", "expiresAt": "2026-09-01T09:30:00Z", "ipAddress": "203.0.113.7", "userAgent": "Mozilla/5.0 (Windows NT 10.0) Chrome/126.0.0.0", "isCurrent": true }, { "sessionId": "22222222-2222-2222-2222-222222222222", "createdAt": "2026-08-02T11:00:00Z", "expiresAt": "2026-09-02T11:00:00Z", "ipAddress": null, "userAgent": null, "isCurrent": false } ]""";

    private readonly Mock<ITokenStorageService> _tokenStorage = new();
    private readonly Mock<IPushRegistrationService> _pushRegistration = new();
    private readonly Mock<ILocalCacheStore> _localCache = new();
    private readonly JwtAuthenticationStateProvider _authStateProvider;
    private readonly List<AuthenticationState> _authStates = [];

    private StubHttpMessageHandler _handler = StubHttpMessageHandler.RespondingWith(HttpStatusCode.NotFound);

    // The provider CreateSutWithListPageState built, so a test can observe its notifications.
    private JwtAuthenticationStateProvider? _currentProvider;

    public AuthUIServiceTests()
    {
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).ReturnsAsync(StoredAccessToken);

        // The real provider, not a stub: the service only notifies when the registered
        // AuthenticationStateProvider IS a JwtAuthenticationStateProvider, so a double would pass a
        // test the app cannot.
        _authStateProvider = new JwtAuthenticationStateProvider(_tokenStorage.Object, participants: LocalCacheParticipant());
        _authStateProvider.AuthenticationStateChanged += task => _authStates.Add(task.GetAwaiter().GetResult());
    }

    public void Dispose() => _handler.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The framework's own participant over the mocked store: the cache wipe now runs through the
    // provider's identity transitions, so the service tests reach it the way the app does.
    private IIdentityTransitionParticipant[] LocalCacheParticipant() =>
        [new LocalCacheIdentityTransitionParticipant(_localCache.Object)];

    private AuthUIService CreateSut(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _handler.Dispose();
        _handler = new StubHttpMessageHandler(responder);
        return new AuthUIService(
            new StubHttpClientFactory(_handler),
            _tokenStorage.Object,
            _authStateProvider,
            _pushRegistration.Object);
    }

    private AuthUIService CreateSut(HttpStatusCode statusCode, string? json = null) =>
        CreateSut(_ => StubHttpMessageHandler.CreateResponse(statusCode, json));

    private static HttpResponseMessage AuthResponse(string accessToken, string refreshToken = "refresh-token") =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(
                new AuthenticationResponse(accessToken, refreshToken, DateTime.UtcNow.AddMinutes(15))),
        };

    /// <summary>A parseable JWT: <c>NotifyUserAuthentication</c> reads the claims out of the real token.</summary>
    private static string Jwt(string email = "user@test.com")
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(new byte[32]), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: "test",
            audience: "test",
            // Written under the short JWT names: ReadJwtToken applies no inbound claim mapping, so
            // what is written here is exactly what the auth state carries.
            claims: [new Claim("sub", "1"), new Claim("email", email)],
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static LoginRequest Credentials() => new("user@test.com", "P@ssw0rd!");

    private static RegisterRequest Registration() => new("user@test.com", "P@ssw0rd!", "Test", "User");

    // ==================== Login ====================
    [Fact]
    public async Task LoginAsync_PostsCredentialsToAuthLoginOnTheApiClient()
    {
        var sut = CreateSut(_ => AuthResponse(Jwt()));

        await sut.LoginAsync(Credentials(), Ct);

        _handler.CallCount.Should().Be(1);
        _handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/login");
        _handler.LastRequest.Body.Should().Contain("user@test.com");
    }

    [Fact]
    public async Task LoginAsync_OnSuccess_StoresTokensAndReturnsTheResponse()
    {
        var accessToken = Jwt();
        var sut = CreateSut(_ => AuthResponse(accessToken, "rotating-refresh"));

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.AccessToken.Should().Be(accessToken);
        result.Value.RefreshToken.Should().Be("rotating-refresh");
        _tokenStorage.Verify(s => s.SetTokensAsync(accessToken, "rotating-refresh"), Times.Once);
    }

    [Fact]
    public async Task LoginAsync_OnSuccess_NotifiesAuthenticatedState()
    {
        var sut = CreateSut(_ => AuthResponse(Jwt("signed-in@test.com")));

        await sut.LoginAsync(Credentials(), Ct);

        _authStates.Should().ContainSingle();
        _authStates[0].User.Identity!.IsAuthenticated.Should().BeTrue();
        _authStates[0].User.FindFirst("email")!.Value.Should().Be("signed-in@test.com");
    }

    [Fact]
    public async Task LoginAsync_WhenApiReturnsMmcaErrorArray_CarriesTheServerCodeMessageAndType()
    {
        var sut = CreateSut(HttpStatusCode.Unauthorized, MmcaErrorBody);

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Auth.InvalidCredentials");
        error.Message.Should().Be("Email or password is incorrect.");
        error.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task LoginAsync_WhenApiReturnsPlainProblemDetails_SynthesizesAStatusCodedError()
    {
        var sut = CreateSut(HttpStatusCode.Unauthorized, PlainProblemBody);

        var result = await sut.LoginAsync(Credentials(), Ct);

        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Http.401");
        error.Message.Should().Be("Your session has ended.");
        error.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task LoginAsync_WhenApiReturnsANonJsonBody_StillTypesTheFailureFromTheStatus()
    {
        var sut = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("<html><body>Denied</body></html>"),
        });

        var result = await sut.LoginAsync(Credentials(), Ct);

        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Http.401");
        error.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task LoginAsync_OnFailure_StoresNothingAndNotifiesNothing()
    {
        var sut = CreateSut(HttpStatusCode.Unauthorized, MmcaErrorBody);

        await sut.LoginAsync(Credentials(), Ct);

        _tokenStorage.Verify(s => s.SetTokensAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _authStates.Should().BeEmpty();
    }

    [Fact]
    public async Task LoginAsync_WhenTokenStorageIsUnavailable_FailsWithTokenStorageUnavailableCode()
    {
        // The SSR-prerender shape: valid credentials, but nothing on this device can hold them.
        _tokenStorage
            .Setup(s => s.SetTokensAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("JS interop is not available"));
        var sut = CreateSut(_ => AuthResponse(Jwt()));

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(AuthUIService.TokenStorageUnavailableCode);
        error.Type.Should().Be(ErrorType.Unexpected);
        error.Source.Should().Be("JS interop is not available");
        _authStates.Should().BeEmpty();
    }

    // L133: the server minted a session the device cannot hold, and the storage already took the
    // access token in memory; reporting failure must not leave either behind.
    [Fact]
    public async Task LoginAsync_WhenTokenStorageIsUnavailable_RevokesTheOrphanedSessionAndClearsTheInMemoryToken()
    {
        _tokenStorage
            .Setup(s => s.SetTokensAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("JS interop is not available"));
        var jwt = Jwt();
        var sut = CreateSut(request => request.RequestUri!.AbsolutePath == "/auth/revoke/current"
            ? StubHttpMessageHandler.CreateResponse(HttpStatusCode.NoContent)
            : AuthResponse(jwt));

        await sut.LoginAsync(Credentials(), Ct);

        _handler.Requests.Should().ContainSingle(r => r.Uri!.AbsolutePath == "/auth/revoke/current" && r.Method == HttpMethod.Post)
            .Which.Authorization!.Parameter.Should().Be(jwt);
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
    }

    [Fact]
    public async Task LoginAsync_When2xxCarriesNoAccessToken_FailsWithMissingAccessTokenCode()
    {
        var sut = CreateSut(_ => AuthResponse(string.Empty));

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Subject.Code.Should().Be(AuthUIService.MissingAccessTokenCode);
        _tokenStorage.Verify(s => s.SetTokensAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _authStates.Should().BeEmpty();
    }

    [Fact]
    public async Task LoginAsync_WhenTheRequestNeverReachesAServer_ReturnsATransportFailure()
    {
        var sut = CreateSut(_ => throw new HttpRequestException("Connection refused"));

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(HttpResultExecutor.TransportErrorCode);
        error.Type.Should().Be(ErrorType.Unexpected);
    }

    [Fact]
    public async Task LoginAsync_WhenTheCallerCancels_StillThrows()
    {
        // A page owns its own cancellation; it must not come back as an error to render.
        var sut = CreateSut(_ => AuthResponse(Jwt()));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await sut.LoginAsync(Credentials(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ==================== Register ====================
    [Fact]
    public async Task RegisterAsync_PostsToAuthRegisterAndStoresTheReturnedPair()
    {
        var accessToken = Jwt();
        var sut = CreateSut(_ => AuthResponse(accessToken, "new-refresh"));

        var result = await sut.RegisterAsync(Registration(), Ct);

        result.IsSuccess.Should().BeTrue();
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/register");
        _handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        _tokenStorage.Verify(s => s.SetTokensAsync(accessToken, "new-refresh"), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task RegisterAsync_WhenApiReturnsAValidationDictionary_CarriesOneErrorPerMessage()
    {
        var sut = CreateSut(HttpStatusCode.BadRequest, ValidationProblemBody);

        var result = await sut.RegisterAsync(Registration(), Ct);

        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Validation.Email");
        error.Target.Should().Be("Email");
        error.Message.Should().Be("That email address is already registered.");
        error.Type.Should().Be(ErrorType.Validation);
    }

    // v1.314.0 F3 (design 2.3): behind the email gate the API answers register with 202 Accepted and the
    // address only. That is a success carrying RegistrationOutcome.ConfirmationPending, with nothing
    // stored, no auth-state sign-in and no device report; every other token-less success still fails.
    [Fact]
    public async Task RegisterAsync_On202_ReturnsConfirmationPending_WithoutTouchingTokenStorageOrAuthState()
    {
        var reporter = new Mock<MMCA.Common.UI.Services.Auth.Devices.IDeviceMetadataReporter>();
        _handler.Dispose();
        _handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.Accepted, PendingBody));
        var sut = new AuthUIService(
            new StubHttpClientFactory(_handler),
            _tokenStorage.Object,
            _authStateProvider,
            _pushRegistration.Object,
            deviceMetadataReporter: reporter.Object);

        var result = await sut.RegisterAsync(Registration(), Ct);

        result.IsSuccess.Should().BeTrue("the account exists and the confirmation mail is on its way");
        result.Value.IsConfirmationPending().Should().BeTrue();
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/register");
        _tokenStorage.Verify(s => s.SetTokensAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Never);
        _authStates.Should().BeEmpty("no session was opened, so the auth state must not change");
        reporter.Verify(r => r.ReportAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RegisterAsync_On201WithTokens_StillStoresThePairAndSignsIn()
    {
        var accessToken = Jwt();
        var sut = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = JsonContent.Create(new AuthenticationResponse(accessToken, "created-refresh", DateTime.UtcNow.AddMinutes(15))),
        });

        var result = await sut.RegisterAsync(Registration(), Ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.IsConfirmationPending().Should().BeFalse();
        _tokenStorage.Verify(s => s.SetTokensAsync(accessToken, "created-refresh"), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task RegisterAsync_On201WithoutTokens_IsStillMissingAccessToken()
    {
        // Only the 202 means "pending": a 201 that lost its tokens is still a broken answer.
        var sut = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = JsonContent.Create(new AuthenticationResponse(string.Empty, string.Empty, DateTime.UtcNow)),
        });

        var result = await sut.RegisterAsync(Registration(), Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(AuthUIService.MissingAccessTokenCode);
    }

    [Fact]
    public async Task LoginAsync_On202_IsStillMissingAccessToken()
    {
        // The pending outcome is register-only: a sign-in answered 202 opened no session either.
        var sut = CreateSut(HttpStatusCode.Accepted, PendingBody);

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(AuthUIService.MissingAccessTokenCode);
        _tokenStorage.Verify(s => s.SetTokensAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _authStates.Should().BeEmpty();
    }

    // ==================== OAuth exchange ====================
    [Fact]
    public async Task ExchangeOAuthCodeAsync_PostsTheCodeAndStoresTheReturnedPair()
    {
        var accessToken = Jwt();
        var sut = CreateSut(_ => AuthResponse(accessToken, "oauth-refresh"));

        var result = await sut.ExchangeOAuthCodeAsync("single-use-code", null, null, Ct);

        result.IsSuccess.Should().BeTrue();
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/oauth/exchange");
        _handler.LastRequest.Body.Should().Contain("single-use-code");
        _tokenStorage.Verify(s => s.SetTokensAsync(accessToken, "oauth-refresh"), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ExchangeOAuthCodeAsync_WithNoCode_FailsWithoutCallingTheApi(string? code)
    {
        var sut = CreateSut(_ => AuthResponse(Jwt()));

        var result = await sut.ExchangeOAuthCodeAsync(code!, null, null, Ct);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Auth.OAuth.MissingCode");
        error.Type.Should().Be(ErrorType.Validation);
        _handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task ExchangeOAuthCodeAsync_WhenTheCodeIsRejected_CarriesTheServerFailure()
    {
        var sut = CreateSut(HttpStatusCode.Unauthorized, MmcaErrorBody);

        var result = await sut.ExchangeOAuthCodeAsync("expired-code", null, null, Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Subject.Type.Should().Be(ErrorType.Unauthorized);
        _authStates.Should().BeEmpty();
    }

    [Fact]
    public async Task ExchangeOAuthCodeAsync_WithASecondFactorCode_SendsItBesideTheCodeAndTheVerifier()
    {
        var sut = CreateSut(_ => AuthResponse(Jwt()));

        await sut.ExchangeOAuthCodeAsync("single-use-code", "the-verifier", "123456", Ct);

        using var body = System.Text.Json.JsonDocument.Parse(_handler.LastRequest.Body!);
        body.RootElement.GetProperty("code").GetString().Should().Be("single-use-code");
        body.RootElement.GetProperty("codeVerifier").GetString().Should().Be("the-verifier");
        body.RootElement.GetProperty("twoFactorCode").GetString().Should().Be("123456");
    }

    [Fact]
    public async Task ExchangeOAuthCodeAsync_WhenASecondFactorIsRequired_CarriesTheCodeThePageActsOn_AndStoresNothing()
    {
        // Control: the page can only show its code step if the refusal keeps its code on the way through.
        var sut = CreateSut(
            HttpStatusCode.Unauthorized,
            """{"status":401,"title":"Operation failed","errors":[{"code":"Authentication.TwoFactorRequired","message":"A code is required.","type":"Unauthorized"}]}""");

        var result = await sut.ExchangeOAuthCodeAsync("single-use-code", null, null, Ct);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be("Authentication.TwoFactorRequired");
        _tokenStorage.Verify(s => s.SetTokensAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _authStates.Should().BeEmpty();
    }

    // ==================== Offline snapshots do not survive sign-out or sign-in (SEC-Common-86, T1) ====================
    [Fact]
    public async Task LogoutAsync_WipesTheDeviceLocalDocumentCache()
    {
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _localCache.Verify(
            c => c.ClearAsync(It.IsAny<CancellationToken>()),
            Times.Once,
            "offline snapshots are plaintext, survive restarts, and are keyed by surface rather than by "
            + "user, so leaving them would show the previous account's rows to whoever signs in next");
    }

    [Fact]
    public async Task LoginAsync_OnSuccess_WipesTheDeviceLocalDocumentCache()
    {
        var sut = CreateSut(_ => AuthResponse(Jwt()));

        await sut.LoginAsync(Credentials(), Ct);

        _localCache.Verify(
            c => c.ClearAsync(It.IsAny<CancellationToken>()),
            Times.Once,
            "a sign-in is not always preceded by a sign-out (a session revoked while a WASM tab was not "
            + "running), so the previous account's snapshots must also go here");
    }

    [Fact]
    public async Task LogoutAsync_WhenWipingTheLocalCacheIsUnavailable_StillSignsOut()
    {
        _localCache
            .Setup(c => c.ClearAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("JS interop unavailable"));
        var sut = CreateSut(HttpStatusCode.NoContent);

        Func<Task> logout = sut.LogoutAsync;

        await logout.Should().NotThrowAsync("a failing store must never strand a user inside a session");
    }

    // ==================== List-page state does not survive sign-out (Store Run 3 D7) ====================
    // The search and filters a list page persisted (sessionStorage, mmca.lps:{route}) outlive the
    // session in the same tab, so the next account signing in saw the previous one's search applied.
    [Fact]
    public async Task LogoutAsync_ForgetsTheListPageSearchAndFilters()
    {
        var (sut, listPageState, module) = CreateSutWithListPageState(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        ShouldHaveForgottenTheListPageState(listPageState, module);
    }

    [Fact]
    public async Task RevokeAllSessionsAsync_On204_ForgetsTheListPageSearchAndFilters()
    {
        var (sut, listPageState, module) = CreateSutWithListPageState(HttpStatusCode.NoContent);

        await sut.RevokeAllSessionsAsync(Ct);

        ShouldHaveForgottenTheListPageState(listPageState, module);
    }

    [Fact]
    public async Task RevokeAllSessionsAsync_On503_KeepsTheListPageState()
    {
        var (sut, listPageState, module) = CreateSutWithListPageState(HttpStatusCode.ServiceUnavailable);

        await sut.RevokeAllSessionsAsync(Ct);

        listPageState.GetState(MyOrdersRoute).Should().NotBeNull("the session is still live");
        module.Invocations["sessionRemoveByPrefix"].Should().BeEmpty();
    }

    // Run 18 D6 (X-39): a sign-out does not always run before the next sign-in. In WASM a session
    // revoked from another device while the tab was closed ends without SessionEnded, and a different
    // account can sign in over a tab that still looks signed in, so the sign-in itself forgets the
    // previous account's search. It does so on every sign-in (the same account's included): the
    // previous account's identity is gone in the revoked-tab case, so the accounts cannot be told apart.
    [Fact]
    public async Task LoginAsync_OnSuccess_ForgetsThePreviousAccountsListPageSearch()
    {
        var (sut, listPageState, module) = CreateSutWithListPageState(_ => AuthResponse(Jwt("next@test.com")));

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsSuccess.Should().BeTrue();
        ShouldHaveForgottenTheListPageState(listPageState, module);
    }

    [Fact]
    public async Task LoginAsync_OnSuccess_ForgetsTheStateBeforeAnnouncingTheNewAccount()
    {
        var (sut, listPageState, _) = CreateSutWithListPageState(_ => AuthResponse(Jwt("next@test.com")));
        ListPageState? seenByTheNewAccount = new();
        _currentProvider!.AuthenticationStateChanged += _ => seenByTheNewAccount = listPageState.GetState(MyOrdersRoute);

        await sut.LoginAsync(Credentials(), Ct);

        seenByTheNewAccount.Should().BeNull("a page re-rendering for the new account must not find the old search");
    }

    [Fact]
    public async Task LoginAsync_OnFailure_KeepsTheListPageState()
    {
        var (sut, listPageState, module) = CreateSutWithListPageState(
            _ => StubHttpMessageHandler.CreateResponse(HttpStatusCode.Unauthorized, MmcaErrorBody));

        var result = await sut.LoginAsync(Credentials(), Ct);

        result.IsFailure.Should().BeTrue();
        listPageState.GetState(MyOrdersRoute).Should().NotBeNull("no new session started");
        module.Invocations["sessionRemoveByPrefix"].Should().BeEmpty();
    }

    private (AuthUIService Sut, ListPageStateService ListPageState, BunitJSModuleInterop Module) CreateSutWithListPageState(
        HttpStatusCode statusCode) =>
        CreateSutWithListPageState(_ => StubHttpMessageHandler.CreateResponse(statusCode, null));

    private (AuthUIService Sut, ListPageStateService ListPageState, BunitJSModuleInterop Module) CreateSutWithListPageState(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var interop = new BunitJSInterop();
        var module = interop.SetupModule("./_content/MMCA.Common.UI/nav-interop.js");
        module.SetupVoid("sessionRemoveByPrefix", _ => true).SetVoidResult();
        var listPageState = new ListPageStateService(interop.JSRuntime);
        listPageState.SaveState(
            MyOrdersRoute,
            new ListPageState { Filters = new Dictionary<string, string> { ["search"] = "previous account's search" } });

        _handler.Dispose();
        _handler = new StubHttpMessageHandler(responder);
        _currentProvider = new JwtAuthenticationStateProvider(_tokenStorage.Object, listPageState, LocalCacheParticipant());
        var sut = new AuthUIService(
            new StubHttpClientFactory(_handler),
            _tokenStorage.Object,
            _currentProvider,
            _pushRegistration.Object);
        return (sut, listPageState, module);
    }

    private static void ShouldHaveForgottenTheListPageState(ListPageStateService listPageState, BunitJSModuleInterop module)
    {
        listPageState.GetState(MyOrdersRoute).Should().BeNull("the in-memory copy belongs to the session that ended");
        module.Invocations["sessionRemoveByPrefix"].Should().ContainSingle()
            .Which.Arguments.Should().ContainSingle().Which.Should().Be("mmca.lps:", "only the list-page keys are removed");
    }

    // ==================== Logout ====================
    [Fact]
    public async Task LogoutAsync_RevokesOnTheServerWithTheBearerTokenThenSignsOutLocally()
    {
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _handler.CallCount.Should().Be(1);
        _handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/revoke/current", "Logout ends this device only; RevokeAllSessionsAsync is the sign-out everywhere");
        _handler.LastRequest.Authorization!.Scheme.Should().Be("Bearer");
        _handler.LastRequest.Authorization.Parameter.Should().Be(StoredAccessToken);
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
        _authStates[0].User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task LogoutAsync_UnregistersThisDeviceForPushBeforeClearingTokens()
    {
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _pushRegistration.Verify(p => p.UnregisterAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LogoutAsync_WhenPushUnregistrationThrows_StillSignsOut()
    {
        _pushRegistration
            .Setup(p => p.UnregisterAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no push token"));
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task LogoutAsync_WhenTheServerRevokeFails_StillSignsOutLocally()
    {
        var sut = CreateSut(HttpStatusCode.InternalServerError);

        await sut.LogoutAsync();

        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
        _authStates[0].User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task LogoutAsync_WhenTheServerRevokeThrows_StillSignsOutLocally()
    {
        // A user who asked to leave must never be kept signed in by a dropped connection.
        var sut = CreateSut(_ => throw new HttpRequestException("Connection reset"));

        await sut.LogoutAsync();

        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task LogoutAsync_WithNoStoredAccessToken_SkipsTheServerRevoke()
    {
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).ReturnsAsync((string?)null);
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _handler.CallCount.Should().Be(0);
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task LogoutAsync_WhenClearingTokensIsUnavailable_StillNotifiesLogout()
    {
        _tokenStorage.Setup(s => s.ClearTokensAsync()).ThrowsAsync(new InvalidOperationException("JS interop"));
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _authStates.Should().ContainSingle();
        _authStates[0].User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    // UI-202: each remote step of a sign-out is bounded, so a hung push unregister or a hung token
    // read (one that refreshes against an unresponsive backend) cannot hold the local sign-out.
    [Fact]
    public async Task LogoutAsync_WhenThePushUnregisterHangs_StillSignsOutWithinTheStepBound()
    {
        _pushRegistration
            .Setup(p => p.UnregisterAsync(It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource().Task);
        var sut = CreateSutWithStepTimeout(TimeSpan.FromMilliseconds(100));

        await sut.LogoutAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task LogoutAsync_WhenTheTokenReadHangs_SkipsTheRevokeAndStillSignsOut()
    {
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).Returns(new TaskCompletionSource<string?>().Task);
        var sut = CreateSutWithStepTimeout(TimeSpan.FromMilliseconds(100));

        await sut.LogoutAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        _handler.CallCount.Should().Be(0, "no bearer was read in time, so nothing is revoked");
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task LogoutAsync_WhenTheTokenReadThrows_SkipsTheRevokeAndStillSignsOut()
    {
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).ThrowsAsync(new HttpRequestException("refresh failed"));
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _handler.CallCount.Should().Be(0);
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
    }

    // UI-502 / check C5: a Blazor Server circuit holds the view-as token while the overlay is live. The
    // API refuses auth/revoke/current under it (403), and it must never revoke a session of the viewed
    // account, so the sign-out ends the view through the exempt end endpoint instead.
    [Fact]
    public async Task LogoutAsync_WithAViewAsToken_EndsTheViewInsteadOfRevoking()
    {
        var viewAsToken = ViewAsJwt();
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).ReturnsAsync(viewAsToken);
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _handler.Requests.Should().ContainSingle()
            .Which.Uri!.AbsolutePath.Should().Be("/auth/view-as/end");
        _handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        _handler.LastRequest.Authorization!.Parameter.Should().Be(viewAsToken);
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
    }

    [Fact]
    public async Task LogoutAsync_WithAnOrdinaryJwt_RevokesTheCurrentSession()
    {
        var accessToken = Jwt();
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).ReturnsAsync(accessToken);
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.LogoutAsync();

        _handler.Requests.Should().ContainSingle()
            .Which.Uri!.AbsolutePath.Should().Be("/auth/revoke/current");
    }

    private AuthUIService CreateSutWithStepTimeout(TimeSpan stepTimeout)
    {
        _handler.Dispose();
        _handler = StubHttpMessageHandler.RespondingWith(HttpStatusCode.NoContent);
        return new AuthUIService(
            new StubHttpClientFactory(_handler),
            _tokenStorage.Object,
            _authStateProvider,
            _pushRegistration.Object)
        {
            LogoutStepTimeout = stepTimeout,
        };
    }

    /// <summary>A view-as token: a JWT naming the viewed user and carrying the staff actor (act_sub).</summary>
    private static string ViewAsJwt()
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(new byte[32]), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: "test",
            audience: "test",
            claims: [new Claim("sub", "2"), new Claim("act_sub", "1"), new Claim("vag", Guid.NewGuid().ToString())],
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    // ==================== Password ====================
    [Fact]
    public async Task ChangePasswordAsync_PutsToAuthPasswordWithTheBearerToken()
    {
        var sut = CreateSut(HttpStatusCode.NoContent);

        var result = await sut.ChangePasswordAsync("old-pw", "new-pw", Ct);

        result.IsSuccess.Should().BeTrue();
        _handler.LastRequest.Method.Should().Be(HttpMethod.Put);
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/password");
        _handler.LastRequest.Authorization!.Parameter.Should().Be(StoredAccessToken);
        _handler.LastRequest.Body.Should().Contain("old-pw").And.Contain("new-pw");
    }

    [Fact]
    public async Task ChangePasswordAsync_WhenTheCurrentPasswordIsWrong_CarriesTheServerFailure()
    {
        var sut = CreateSut(HttpStatusCode.Unauthorized, MmcaErrorBody);

        var result = await sut.ChangePasswordAsync("wrong", "new-pw", Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Subject.Code.Should().Be("Auth.InvalidCredentials");
    }

    [Fact]
    public async Task RequestPasswordResetAsync_PostsAnonymouslyAndTreats202AsSuccess()
    {
        var sut = CreateSut(HttpStatusCode.Accepted);

        var result = await sut.RequestPasswordResetAsync("user@test.com", Ct);

        result.IsSuccess.Should().BeTrue();
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/forgot-password");
        // No bearer: a signed-in caller must not have the reset bound to their current session.
        _handler.LastRequest.Authorization.Should().BeNull();
        _handler.LastRequest.Body.Should().Contain("user@test.com");
    }

    [Fact]
    public async Task ResetPasswordAsync_PostsEmailTokenAndPassword()
    {
        var sut = CreateSut(HttpStatusCode.NoContent);

        var result = await sut.ResetPasswordAsync("user@test.com", "reset-token", "new-pw", Ct);

        result.IsSuccess.Should().BeTrue();
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/reset-password");
        _handler.LastRequest.Authorization.Should().BeNull();
        _handler.LastRequest.Body.Should().Contain("reset-token");
    }

    [Fact]
    public async Task ResetPasswordAsync_WhenTheTokenIsSpent_CarriesTheServerFailure()
    {
        var sut = CreateSut(HttpStatusCode.BadRequest, ValidationProblemBody);

        var result = await sut.ResetPasswordAsync("user@test.com", "spent", "new-pw", Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Subject.Type.Should().Be(ErrorType.Validation);
    }

    // ==================== Sessions ====================
    [Fact]
    public async Task GetSessionsAsync_GetsMySessionsWithTheBearerTokenAndReadsTheCamelCaseList()
    {
        var sut = CreateSut(HttpStatusCode.OK, SessionsBody);

        var result = await sut.GetSessionsAsync(Ct);

        result.IsSuccess.Should().BeTrue();
        _handler.LastRequest.Method.Should().Be(HttpMethod.Get);
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/my-sessions");
        _handler.LastRequest.Authorization!.Parameter.Should().Be(StoredAccessToken);

        var sessions = result.Value!;
        sessions.Should().HaveCount(2);
        sessions[0].SessionId.Should().Be(new Guid(0x11111111, 0x1111, 0x1111, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11));
        sessions[0].CreatedAt.Should().Be(new DateTime(2026, 8, 1, 9, 30, 0, DateTimeKind.Utc));
        sessions[0].ExpiresAt.Should().Be(new DateTime(2026, 9, 1, 9, 30, 0, DateTimeKind.Utc));
        sessions[0].IpAddress.Should().Be("203.0.113.7");
        sessions[0].UserAgent.Should().Contain("Chrome/126.0.0.0");
        sessions[0].IsCurrent.Should().BeTrue();
        sessions[1].IpAddress.Should().BeNull();
        sessions[1].UserAgent.Should().BeNull();
        sessions[1].IsCurrent.Should().BeFalse();
    }

    // T13: the caller's own sign-in history.
    [Fact]
    public async Task GetSignInsAsync_GetsMySignInsWithTheBearerTokenAndReadsTheCamelCaseList()
    {
        const string body = """[ { "signInId": "11111111-1111-1111-1111-111111111111", "startedAt": "2026-08-01T09:30:00Z", "lastActiveAt": "2026-08-01T12:00:00Z", "ipAddress": null, "userAgent": null, "endedAt": null, "endReason": null, "isCurrent": true, "kind": "SignIn" } ]""";
        var sut = CreateSut(HttpStatusCode.OK, body);

        var result = await sut.GetSignInsAsync(Ct);

        _handler.LastRequest.Method.Should().Be(HttpMethod.Get);
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/my-sign-ins");
        _handler.LastRequest.Authorization!.Parameter.Should().Be(StoredAccessToken);
        var signIn = result.Value!.Should().ContainSingle().Subject;
        signIn.SignInId.Should().Be(new Guid(0x11111111, 0x1111, 0x1111, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x11));
        signIn.IsCurrent.Should().BeTrue();
        signIn.EndedAt.Should().BeNull();
    }

    [Fact]
    public async Task GetSessionsAsync_WithNoLiveSessions_SucceedsWithAnEmptyList()
    {
        var sut = CreateSut(HttpStatusCode.OK, "[]");

        var result = await sut.GetSessionsAsync(Ct);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSessionsAsync_When401_ReportsAnUnauthorizedFailure()
    {
        var sut = CreateSut(HttpStatusCode.Unauthorized, PlainProblemBody);

        var result = await sut.GetSessionsAsync(Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Subject.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task GetSessionsAsync_WhenTokenStorageIsUnavailable_CallsAnonymouslyAndRendersThe401()
    {
        // SSR prerender: no token can be read, so the API answers 401 and the page renders it like
        // any other failure rather than seeing an exception.
        _tokenStorage.Setup(s => s.GetAccessTokenAsync()).ThrowsAsync(new InvalidOperationException("JS interop"));
        var sut = CreateSut(HttpStatusCode.Unauthorized, PlainProblemBody);

        var result = await sut.GetSessionsAsync(Ct);

        result.IsFailure.Should().BeTrue();
        _handler.LastRequest.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task GetSessionsAsync_WhenTheRequestNeverReachesAServer_ReturnsATransportFailure()
    {
        var sut = CreateSut(_ => throw new HttpRequestException("DNS failure"));

        var result = await sut.GetSessionsAsync(Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Subject.Code.Should().Be(HttpResultExecutor.TransportErrorCode);
    }

    // ==================== Per-device revoke ====================
    [Fact]
    public async Task RevokeSessionAsync_PostsToTheSessionScopedRevokeWithNoBody()
    {
        var sessionId = new Guid(0x33333333, 0x3333, 0x3333, 0x33, 0x33, 0x33, 0x33, 0x33, 0x33, 0x33, 0x33);
        var sut = CreateSut(HttpStatusCode.NoContent);

        await sut.RevokeSessionAsync(sessionId, Ct);

        _handler.CallCount.Should().Be(1);
        _handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/revoke/33333333-3333-3333-3333-333333333333");
        _handler.LastRequest.Body.Should().BeNull();
        _handler.LastRequest.Authorization!.Parameter.Should().Be(StoredAccessToken);
    }

    [Fact]
    public async Task RevokeSessionAsync_TreatsThe204AsSuccess()
    {
        // The non-generic reader is load-bearing here: asking for a value would turn this body-less
        // success into an "Http.EmptyResponse" failure.
        var sut = CreateSut(HttpStatusCode.NoContent);

        var result = await sut.RevokeSessionAsync(Guid.NewGuid(), Ct);

        result.IsSuccess.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task RevokeSessionAsync_When404_ReportsANotFoundFailure()
    {
        var sut = CreateSut(HttpStatusCode.NotFound);

        var result = await sut.RevokeSessionAsync(Guid.NewGuid(), Ct);

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Http.404");
        error.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task RevokeSessionAsync_WhenTheRequestNeverReachesAServer_ReturnsATransportFailure()
    {
        var sut = CreateSut(_ => throw new HttpRequestException("Socket closed"));

        var result = await sut.RevokeSessionAsync(Guid.NewGuid(), Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Subject.Code.Should().Be(HttpResultExecutor.TransportErrorCode);
    }

    [Fact]
    public async Task RevokeSessionAsync_WhenTheCallerCancels_StillThrows()
    {
        var sut = CreateSut(HttpStatusCode.NoContent);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await sut.RevokeSessionAsync(Guid.NewGuid(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ==================== Revoke all sessions (M131) ====================
    [Fact]
    public async Task RevokeAllSessionsAsync_On503_ReturnsFailureAndKeepsTheLocalSession()
    {
        var sut = CreateSut(HttpStatusCode.ServiceUnavailable);

        var result = await sut.RevokeAllSessionsAsync(Ct);

        result.IsFailure.Should().BeTrue();
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Never);
        _pushRegistration.Verify(p => p.UnregisterAsync(It.IsAny<CancellationToken>()), Times.Never);
        _authStates.Should().BeEmpty();
    }

    [Fact]
    public async Task RevokeAllSessionsAsync_On204_ClearsLocalStateAndNotifiesLogout()
    {
        var sut = CreateSut(HttpStatusCode.NoContent);

        var result = await sut.RevokeAllSessionsAsync(Ct);

        result.IsSuccess.Should().BeTrue();
        _handler.CallCount.Should().Be(1);
        _handler.LastRequest.Method.Should().Be(HttpMethod.Post);
        _handler.LastRequest.Uri!.AbsolutePath.Should().Be("/auth/revoke");
        _handler.LastRequest.Authorization!.Parameter.Should().Be(StoredAccessToken);
        _pushRegistration.Verify(p => p.UnregisterAsync(It.IsAny<CancellationToken>()), Times.Once);
        _tokenStorage.Verify(s => s.ClearTokensAsync(), Times.Once);
        _authStates.Should().ContainSingle();
        _authStates[0].User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    // ==================== Anonymous calls carry no bearer ====================

    /// <summary>Every AuthUIService call that targets an [AllowAnonymous] endpoint.</summary>
    public static TheoryData<string> AnonymousCalls =>
    [
        "login", "register", "oauth-exchange", "sign-in-link-redeem", "passkey-sign-in",
        "forgot-password", "sign-in-link", "reset-password", "passkey-sign-in-options",
    ];

    [Theory]
    [MemberData(nameof(AnonymousCalls))]
    public async Task AnonymousCall_BehindTheBearerHandler_SendsNoBearerAndLeavesTheStorageAlone(string call)
    {
        // The real AuthDelegatingHandler in front of the stub, over a storage that holds a session:
        // the request must go out bare, and its 401 must not be reported as a rejected session.
        var sut = CreateSutBehindBearerHandler(HttpStatusCode.Unauthorized);

        await InvokeAnonymousAsync(sut, call);

        _handler.CallCount.Should().Be(1);
        _handler.LastRequest.Authorization.Should().BeNull("an anonymous endpoint never receives the stored bearer");
        _tokenStorage.Verify(s => s.GetAccessTokenAsync(), Times.Never);
    }

    [Fact]
    public async Task AuthenticatedCall_BehindTheBearerHandler_StillCarriesTheStoredBearer()
    {
        var sut = CreateSutBehindBearerHandler(HttpStatusCode.OK, "[]");

        await sut.GetSessionsAsync(Ct);

        _handler.LastRequest.Authorization!.Parameter.Should().Be(StoredAccessToken);
    }

    private AuthUIService CreateSutBehindBearerHandler(HttpStatusCode statusCode, string? json = null)
    {
        _handler.Dispose();
        _handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.CreateResponse(statusCode, json));
#pragma warning disable CA2000 // The factory hands out non-owning clients; the stub is disposed by Dispose
        var bearer = new AuthDelegatingHandler(_tokenStorage.Object) { InnerHandler = _handler };
#pragma warning restore CA2000
        return new AuthUIService(
            new StubHttpClientFactory(bearer),
            _tokenStorage.Object,
            _authStateProvider,
            _pushRegistration.Object);
    }

    private static Task InvokeAnonymousAsync(AuthUIService sut, string call) => call switch
    {
        "login" => sut.LoginAsync(Credentials(), Ct),
        "register" => sut.RegisterAsync(Registration(), Ct),
        "oauth-exchange" => sut.ExchangeOAuthCodeAsync("code-1", null, null, Ct),
        "sign-in-link-redeem" => sut.RedeemSignInLinkAsync("user@test.com", "link-token", acceptedTerms: true, Ct),
        "passkey-sign-in" => sut.SignInAsync(
            new PasskeySignInRequest("flow-1", System.Text.Json.JsonElement.Parse("{}")), Ct),
        "forgot-password" => sut.RequestPasswordResetAsync("user@test.com", Ct),
        "sign-in-link" => sut.RequestSignInLinkAsync("user@test.com", Ct),
        "reset-password" => sut.ResetPasswordAsync("user@test.com", "reset-token", "N3wP@ssw0rd!", Ct),
        "passkey-sign-in-options" => sut.BeginSignInAsync(Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Unknown anonymous call."),
    };
}
