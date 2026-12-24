using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Tests.Shared.UI;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Tests.Infrastructure;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Auth;

/// <summary>
/// Verifies <see cref="SecureStoreTokenStorageService"/> (the MAUI head's token storage over OS
/// SecureStorage). The case it was written for: a refresh answered with a DEFINITIVE "no session" for a
/// pair this device held must clear the pair and raise <see cref="ISessionAwareTokenStorage.SessionEnded"/>
/// once, instead of keeping the dead pair and re-posting a doomed refresh on every read (the
/// 2026-10-17 loop). A transient failure keeps the pair, and a sign-in that lands mid-refresh wins.
/// </summary>
[Collection(SecureStoreTokenStorageCollection.Name)]
public sealed class SecureStoreTokenStorageServiceTests
{
    private const string StoredRefresh = "stored-refresh";

    [Fact]
    public async Task GetAccessTokenAsync_WithAFreshStoredToken_ReturnsIt_WithoutRefreshing()
    {
        var fresh = CreateJwt(DateTime.UtcNow.AddMinutes(10));
        var store = new FakeSecureTokenStore(fresh, StoredRefresh);
        var refresher = new Mock<ISessionAwareTokenRefresher>();
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object);

        var result = await sut.GetAccessTokenAsync();

        result.Should().Be(fresh);
        refresher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(2020)]
    [InlineData(2060)]
    public async Task GetAccessTokenAsync_OnceTheGivenClockPassesTheTokensEnd_RefreshesIt(int year)
    {
        var start = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(start);
        var stored = CreateJwt(start.UtcDateTime.AddMinutes(15));
        var store = new FakeSecureTokenStore(stored, StoredRefresh);
        var refresher = SessionAwareRefresher(TokenAcquisition.Acquired("renewed-token"));
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object, timeProvider: clock);

        (await sut.GetAccessTokenAsync()).Should().Be(stored);
        refresher.VerifyNoOtherCalls();

        clock.Advance(TimeSpan.FromMinutes(16));
        (await sut.GetAccessTokenAsync()).Should().Be("renewed-token");
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenTheHeldSessionIsRefusedForGood_ClearsThePair_AndRaisesSessionEndedOnce()
    {
        var store = new FakeSecureTokenStore(CreateJwt(DateTime.UtcNow.AddMinutes(-5)), StoredRefresh);
        var refresher = SessionAwareRefresher(TokenAcquisition.NoSession);
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object);
        var ended = 0;
        sut.SessionEnded += (_, _) => ended++;

        var first = await sut.GetAccessTokenAsync();
        var second = await sut.GetAccessTokenAsync();

        first.Should().BeNull();
        second.Should().BeNull();
        store.AccessToken.Should().BeNull("the dead pair must not stay stored");
        store.RefreshToken.Should().BeNull();
        ended.Should().Be(1, "the shell signs out once; a read with no pair left is not a second ending");
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenTheRefreshIsUnavailable_KeepsThePair_AndStaysSignedIn()
    {
        var store = new FakeSecureTokenStore(CreateJwt(DateTime.UtcNow.AddMinutes(-5)), StoredRefresh);
        var refresher = SessionAwareRefresher(TokenAcquisition.Unavailable);
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object);
        var ended = 0;
        sut.SessionEnded += (_, _) => ended++;

        var result = await sut.GetAccessTokenAsync();

        result.Should().BeNull();
        store.RefreshToken.Should().Be(StoredRefresh, "a 409, a 5xx or a timeout says nothing about the session");
        ended.Should().Be(0);
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenTheRefreshSucceeds_ReturnsTheNewToken()
    {
        var renewed = CreateJwt(DateTime.UtcNow.AddMinutes(15));
        var store = new FakeSecureTokenStore(CreateJwt(DateTime.UtcNow.AddMinutes(-5)), StoredRefresh);
        var refresher = SessionAwareRefresher(TokenAcquisition.Acquired(renewed));
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object);

        var result = await sut.GetAccessTokenAsync();

        result.Should().Be(renewed);
        store.RefreshToken.Should().Be(StoredRefresh, "the refresher, not the storage, persists the rotated pair");
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenASignInLandsMidRefresh_KeepsTheNewPair()
    {
        var store = new FakeSecureTokenStore(CreateJwt(DateTime.UtcNow.AddMinutes(-5)), StoredRefresh);
        var pending = new TaskCompletionSource<TokenAcquisition>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresher = new Mock<ISessionAwareTokenRefresher>();
        refresher.Setup(r => r.TryAcquireAccessTokenAsync(It.IsAny<CancellationToken>())).Returns(pending.Task);
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object);
        var ended = 0;
        sut.SessionEnded += (_, _) => ended++;

        var read = sut.GetAccessTokenAsync();
        var signedIn = CreateJwt(DateTime.UtcNow.AddHours(1));
        await sut.SetTokensAsync(signedIn, "new-refresh");
        pending.SetResult(TokenAcquisition.NoSession);
        await read;

        store.AccessToken.Should().Be(signedIn, "the answer was about the session before the sign-in");
        store.RefreshToken.Should().Be("new-refresh");
        ended.Should().Be(0);
    }

    [Fact]
    public async Task Dispose_RemovesTheInstancesHandlers_FromTheProcessWideSignal()
    {
        var store = new FakeSecureTokenStore(CreateJwt(DateTime.UtcNow.AddMinutes(-5)), StoredRefresh);
        var refresher = SessionAwareRefresher(TokenAcquisition.NoSession);
        var disposedListener = 0;
        var scope = new SecureStoreTokenStorageService(store, refresher.Object);
        scope.SessionEnded += (_, _) => disposedListener++;
        scope.Dispose();
        using var other = new SecureStoreTokenStorageService(store, refresher.Object);

        await other.GetAccessTokenAsync();

        disposedListener.Should().Be(0, "a disposed scope's subscriber must not be kept alive by the static event");
    }

    [Fact]
    public async Task SessionEnded_RaisedByOneInstance_ReachesTheListenerOnAnother()
    {
        var store = new FakeSecureTokenStore(CreateJwt(DateTime.UtcNow.AddMinutes(-5)), StoredRefresh);
        var refresher = SessionAwareRefresher(TokenAcquisition.NoSession);
        using var componentScope = new SecureStoreTokenStorageService(store, refresher.Object);
        using var handlerScope = new SecureStoreTokenStorageService(store, refresher.Object);
        var ended = 0;
        componentScope.SessionEnded += (_, _) => ended++;

        await handlerScope.GetAccessTokenAsync();

        ended.Should().Be(1, "the delegating handler's instance hits the refusal while the auth state listens on the component's");
    }

    [Fact]
    public async Task GetAccessTokenAsync_WithAPlainRefresher_PassesItsNullThrough_AndLeavesThePair()
    {
        var store = new FakeSecureTokenStore(CreateJwt(DateTime.UtcNow.AddMinutes(-5)), StoredRefresh);
        var refresher = new Mock<ITokenRefresher>();
        refresher.Setup(r => r.AcquireAccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object);

        var result = await sut.GetAccessTokenAsync();

        result.Should().BeNull();
        store.RefreshToken.Should().Be(StoredRefresh, "a refresher that cannot tell no-session from unavailable proves nothing");
    }

    // Store Run 5 D1b: a locked user's token is still fresh by the clock, so no read ever refreshed it
    // and the app stayed signed in. The API's 401 itself must make one refresh attempt.
    [Fact]
    public async Task ApiUnauthorized_ForTheFreshStoredToken_WhenTheRefreshIsRefused_ClearsThePair_AndEndsTheSession()
    {
        var fresh = CreateUniqueJwt(DateTime.UtcNow.AddMinutes(10));
        var store = new FakeSecureTokenStore(fresh, StoredRefresh);
        var refresher = SessionAwareRefresher(TokenAcquisition.NoSession);
        using var sut = new SecureStoreTokenStorageService(store, refresher.Object);
        var ended = 0;
        sut.SessionEnded += (_, _) => ended++;

        using (var invoker = new HttpMessageInvoker(new AuthDelegatingHandler(sut) { InnerHandler = new AnsweringHandler(HttpStatusCode.Unauthorized) }))
        using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.test/profile")))
        using (var response = await invoker.SendAsync(request, TestContext.Current.CancellationToken))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        store.AccessToken.Should().BeNull("the refused pair must not stay stored");
        store.RefreshToken.Should().BeNull();
        ended.Should().Be(1, "the shell signs out, and the router sends a protected page to sign-in");
        refresher.Verify(r => r.TryAcquireAccessTokenAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // X-06: an organizer changes the user's role; the app's next renewal brings it, and the menu and
    // pages must follow without a restart. The app's own refresher over the app's own storage.
    [Theory]
    [InlineData(ClaimTypes.Role, "Attendee", "Organizer")]
    [InlineData(ClaimTypes.Role, "Organizer", "Attendee")]
    [InlineData("permission", null, "users:view-as")]
    [InlineData("speaker_id", null, "7f3c")]
    public async Task GetAccessTokenAsync_WhenTheRenewedTokenCarriesOtherClaims_NotifiesTheAuthStateOnce(
        string claimType,
        string? before,
        string? after)
    {
        var renewed = TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(15), (claimType, after));
        var store = new FakeSecureTokenStore(
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(-5), (claimType, before)),
            StoredRefresh);
        using var sut = new SecureStoreTokenStorageService(store, RenewingRefresher(store, renewed));
        var provider = new JwtAuthenticationStateProvider(sut);
        var observed = TokenStorageServiceTestsBase.Observe(sut, provider);

        (await sut.GetAccessTokenAsync()).Should().Be(renewed);

        store.AccessToken.Should().Be(renewed);
        (await observed.SingleUserAsync()).FindFirst(claimType)?.Value.Should().Be(after);
        (await provider.GetAuthenticationStateAsync()).User.FindFirst(claimType)?.Value.Should().Be(after);
        observed.States.Should().ContainSingle("reading the state again is not another change");
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenTheRenewedTokenSaysTheSameAboutTheUser_DoesNotNotify()
    {
        var renewed = TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(15), (ClaimTypes.Role, "Organizer"));
        var store = new FakeSecureTokenStore(
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(-5), (ClaimTypes.Role, "Organizer")),
            StoredRefresh);
        using var sut = new SecureStoreTokenStorageService(store, RenewingRefresher(store, renewed));
        var observed = TokenStorageServiceTestsBase.Observe(sut, new JwtAuthenticationStateProvider(sut));

        (await sut.GetAccessTokenAsync()).Should().Be(renewed);

        observed.States.Should().BeEmpty("nothing a page shows depends on exp, iat, jti or sid");
    }

    [Fact]
    public async Task ApiUnauthorized_WhenTheRefreshBringsOtherClaims_NotifiesTheAuthStateOnce()
    {
        var store = new FakeSecureTokenStore(
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(10), (ClaimTypes.Role, "Attendee")),
            StoredRefresh);
        using var sut = new SecureStoreTokenStorageService(store, RenewingRefresher(
            store,
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(15), (ClaimTypes.Role, "Organizer"))));
        var observed = TokenStorageServiceTestsBase.Observe(sut, new JwtAuthenticationStateProvider(sut));

        using var invoker = new HttpMessageInvoker(new AuthDelegatingHandler(sut) { InnerHandler = new AnsweringHandler(HttpStatusCode.Unauthorized) });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.test/profile"));
        using var response = await invoker.SendAsync(request, TestContext.Current.CancellationToken);

        (await observed.SingleUserAsync()).IsInRole("Organizer").Should().BeTrue();
    }

    // Most renewals start in the HTTP handler scope's own instance, and a scope that is gone must not hear them.
    [Fact]
    public async Task GetAccessTokenAsync_WhenAnotherInstanceRenews_NotifiesTheLiveAuthStateOnce_AndNoDisposedOne()
    {
        var store = new FakeSecureTokenStore(
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(-5), (ClaimTypes.Role, "Attendee")),
            StoredRefresh);
        var refresher = RenewingRefresher(
            store,
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(15), (ClaimTypes.Role, "Organizer")));
        var closedScope = new SecureStoreTokenStorageService(store, refresher);
        var closed = TokenStorageServiceTestsBase.Observe(closedScope, new JwtAuthenticationStateProvider(closedScope));
        closedScope.Dispose();
        using var componentScope = new SecureStoreTokenStorageService(store, refresher);
        using var handlerScope = new SecureStoreTokenStorageService(store, refresher);
        var observed = TokenStorageServiceTestsBase.Observe(componentScope, new JwtAuthenticationStateProvider(componentScope));

        await handlerScope.GetAccessTokenAsync();

        (await observed.SingleUserAsync()).IsInRole("Organizer").Should().BeTrue();
        closed.States.Should().BeEmpty();
    }

    [Fact]
    public async Task SetAndClearTokens_LeaveTheReportToTheSignInAndTheSignOut()
    {
        var store = new FakeSecureTokenStore(
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(10), (ClaimTypes.Role, "Attendee")),
            StoredRefresh);
        using var sut = new SecureStoreTokenStorageService(store, Mock.Of<ISessionAwareTokenRefresher>());
        var observed = TokenStorageServiceTestsBase.Observe(sut, new JwtAuthenticationStateProvider(sut));

        await sut.SetTokensAsync(
            TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(10), (ClaimTypes.Role, "Organizer")),
            "new-refresh");
        await sut.ClearTokensAsync();

        observed.States.Should().BeEmpty("AuthUIService reports both, so a second report here would double them");
    }

    /// <summary>The app's refresher against an API that answers every refresh with <paramref name="renewed"/>.</summary>
    private static DirectApiTokenRefresher RenewingRefresher(FakeSecureTokenStore store, string renewed) =>
        new(
            new StubHttpClientFactory(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AuthenticationResponse(renewed, "rotated-refresh", DateTime.UtcNow.AddMinutes(15))),
            })),
            store);

    private static string CreateUniqueJwt(DateTime expires) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            claims: [new System.Security.Claims.Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))],
            notBefore: expires.AddMinutes(-60),
            expires: expires));

    private static Mock<ISessionAwareTokenRefresher> SessionAwareRefresher(TokenAcquisition outcome)
    {
        var refresher = new Mock<ISessionAwareTokenRefresher>();
        refresher.Setup(r => r.TryAcquireAccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(outcome);
        return refresher;
    }

    private static string CreateJwt(DateTime expires) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            notBefore: expires.AddMinutes(-60),
            expires: expires));

    private sealed class AnsweringHandler(HttpStatusCode answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(answer) { RequestMessage = request });
    }

    private sealed class FakeSecureTokenStore(string? accessToken, string? refreshToken) : ISecureTokenStore
    {
        public string? AccessToken { get; private set; } = accessToken;

        public string? RefreshToken { get; private set; } = refreshToken;

        public Task<string?> GetAccessTokenAsync() => Task.FromResult(AccessToken);

        public Task<string?> GetRefreshTokenAsync() => Task.FromResult(RefreshToken);

        public Task SetTokensAsync(string accessToken, string refreshToken)
        {
            AccessToken = accessToken;
            RefreshToken = refreshToken;
            return Task.CompletedTask;
        }

        public Task ClearTokensAsync()
        {
            AccessToken = null;
            RefreshToken = null;
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// Serializes the test classes that drive <see cref="SecureStoreTokenStorageService"/>. Its refresh
/// single-flight is process-wide (static) by design, so two such classes running in parallel join each
/// other's in-flight refresh and read the other test's outcome.
/// </summary>
[CollectionDefinition(Name)]
public sealed class SecureStoreTokenStorageCollection
{
    /// <summary>The collection name.</summary>
    public const string Name = "SecureStoreTokenStorage";
}
