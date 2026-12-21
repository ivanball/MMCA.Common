using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.Concurrency;
using Moq;

namespace MMCA.Common.API.Tests.SessionCookies;

/// <summary>
/// Verifies <see cref="CookieSessionRefresher"/>: a still-valid access cookie is returned
/// without any HTTP call, an expired one is exchanged server-to-server at <c>auth/refresh</c>
/// (rotated cookies written back, fresh token stashed on Items), failures return null, and the
/// rotation-grace cache collapses sibling refreshes carrying the same old refresh token.
/// </summary>
public sealed class CookieSessionRefresherTests
{
    // ── Valid access cookie: no refresh ──
    [Fact]
    public async Task GetOrRefreshAsync_WhenAccessTokenStillValid_ReturnsItWithoutHttpCall()
    {
        DateTime expires = DateTime.UtcNow.AddMinutes(10);
        string token = CreateJwt(expires);
        using var harness = CreateSut(RespondWith(HttpStatusCode.InternalServerError));
        var context = CreateContext(accessToken: token, refreshToken: "refresh-1");

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().NotBeNull();
        result!.Value.AccessToken.Should().Be(token);
        result.Value.AccessTokenExpiry.Should().BeCloseTo(expires, TimeSpan.FromSeconds(2));
        harness.Handler.CallCount.Should().Be(0, "a valid token must never trigger a refresh round-trip");
        context.Response.Headers.SetCookie.Count.Should().Be(0);
    }

    [Fact]
    public async Task GetOrRefreshAsync_WhenTokenExpiresWithinClockSkew_TreatsItAsExpired()
    {
        // Valid for 10 more seconds, but the 30-second skew makes it count as expired.
        // With no refresh cookie the session is gone.
        string token = CreateJwt(DateTime.UtcNow.AddSeconds(10));
        using var harness = CreateSut(RespondWith(HttpStatusCode.InternalServerError));
        var context = CreateContext(accessToken: token, refreshToken: null);

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().BeNull();
    }

    // ── Injected clock ──
    [Fact]
    public async Task GetOrRefreshAsync_JudgesTheAccessTokenExpiryAgainstTheInjectedClock()
    {
        // At the injected instant the token still has ten minutes to live, so it is returned as-is.
        var fixedNow = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        DateTime expires = fixedNow.UtcDateTime.AddMinutes(10);
        string token = CreateJwt(expires);
        using var harness = CreateSut(RespondWith(HttpStatusCode.InternalServerError), new FakeTimeProvider(fixedNow));
        var context = CreateContext(accessToken: token, refreshToken: null);

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().NotBeNull("the token is valid at the injected clock's instant plus its remaining lifetime");
        result!.Value.AccessTokenExpiry.Should().Be(expires);
    }

    // ── Browser identity on the server-to-server refresh ──
    // The rotated session row must record the browser's device and IP, not this host's own empty
    // user-agent and loopback address, so the refresh call carries both from the browser request.
    [Fact]
    public async Task RefreshAsync_ForwardsTheBrowsersUserAgentAndRemoteIpToAuthRefresh()
    {
        const string browserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/129.0 Safari/537.36";
        using var harness = CreateSut(RespondWithTokens(CreateJwt(DateTime.UtcNow.AddMinutes(15)), "refresh-2", DateTime.UtcNow.AddMinutes(15)));
        var context = CreateContext(accessToken: null, refreshToken: "refresh-1");
        context.Request.Headers.UserAgent = browserAgent;
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.42");

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(context);

        outcome.Session.Should().NotBeNull();
        harness.Handler.CallCount.Should().Be(1);
        harness.Handler.LastUserAgent.Should().Be(browserAgent);
        harness.Handler.LastForwardedFor.Should().Be("203.0.113.42");
    }

    [Fact]
    public async Task GetOrRefreshAsync_WhenRefreshing_ForwardsTheBrowsersUserAgentAndRemoteIp()
    {
        using var harness = CreateSut(RespondWithTokens(CreateJwt(DateTime.UtcNow.AddMinutes(15)), "refresh-2", DateTime.UtcNow.AddMinutes(15)));
        var context = CreateContext(accessToken: CreateJwt(DateTime.UtcNow.AddMinutes(-1)), refreshToken: "refresh-1");
        context.Request.Headers.UserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)";
        context.Connection.RemoteIpAddress = IPAddress.Parse("2001:db8::7");

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().NotBeNull();
        harness.Handler.LastUserAgent.Should().Be("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)");
        harness.Handler.LastForwardedFor.Should().Be("2001:db8::7");
    }

    // ── No session ──
    [Fact]
    public async Task GetOrRefreshAsync_WhenNoCookiesAtAll_ReturnsNullWithoutHttpCall()
    {
        using var harness = CreateSut(RespondWith(HttpStatusCode.OK));
        var context = new DefaultHttpContext();

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().BeNull();
        harness.Handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task GetOrRefreshAsync_NullContext_ThrowsArgumentNullException()
    {
        using var harness = CreateSut(RespondWith(HttpStatusCode.OK));

        Func<Task> act = () => harness.Sut.GetOrRefreshAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    // ── Forced refresh (the same-origin proxy's 401 replay) ──
    [Fact]
    public async Task RefreshAsync_RotatesEvenWhenTheAccessCookieStillLooksValid()
    {
        string stillValid = CreateJwt(DateTime.UtcNow.AddMinutes(10));
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));
        var context = CreateContext(accessToken: stillValid, refreshToken: "old-refresh");

        SessionTokenResult? result = (await harness.Sut.RefreshAsync(context)).Session;

        result!.Value.AccessToken.Should().Be("new-access");
        harness.Handler.CallCount.Should().Be(1, "the upstream rejected the valid-looking token, so only a rotation helps");
        context.Response.Headers.SetCookie.ToString().Should().Contain("new-refresh");
    }

    [Fact]
    public async Task RefreshAsync_SiblingsHoldingTheSameRefreshCookie_ShareOneRotation()
    {
        string stillValid = CreateJwt(DateTime.UtcNow.AddMinutes(10));
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));

        await harness.Sut.RefreshAsync(CreateContext(accessToken: stillValid, refreshToken: "old-refresh"));
        SessionTokenResult? sibling = (await harness.Sut.RefreshAsync(CreateContext(accessToken: stillValid, refreshToken: "old-refresh"))).Session;

        sibling!.Value.AccessToken.Should().Be("new-access");
        harness.Handler.CallCount.Should().Be(1);
    }

    // ── Refresh flow ──
    [Fact]
    public async Task GetOrRefreshAsync_WhenAccessExpiredAndRefreshPresent_RotatesViaAuthRefresh()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        DateTime newExpiry = DateTime.UtcNow.AddMinutes(15);
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", newExpiry));
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().NotBeNull();
        result!.Value.AccessToken.Should().Be("new-access");
        result.Value.AccessTokenExpiry.Should().BeCloseTo(newExpiry, TimeSpan.FromSeconds(2));

        harness.Handler.CallCount.Should().Be(1);
        harness.Handler.LastRequestUri!.AbsolutePath.Should().Be("/auth/refresh");
        harness.Handler.LastRequestBody.Should().Contain("old-refresh", "the old pair is exchanged server-to-server");

        context.Items[CookieTokenReader.FreshAccessTokenItemKey].Should().Be(
            "new-access", "this request's SSR authentication must see the rotated token");
        string setCookies = context.Response.Headers.SetCookie.ToString();
        setCookies.Should().Contain("new-refresh");
        TestCookieProtection.Unprotect(ReadSetAccessCookie(context)).Should().Be(
            "new-access", "the rotated access token is written DataProtection-protected");
    }

    [Fact]
    public async Task GetOrRefreshAsync_WhenRefreshEndpointFails_ReturnsNullAndWritesNoCookies()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWith(HttpStatusCode.Unauthorized));
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().BeNull();
        context.Response.Headers.SetCookie.Count.Should().Be(0);
        context.Items.Should().NotContainKey(CookieTokenReader.FreshAccessTokenItemKey);
    }

    [Fact]
    public async Task GetOrRefreshAsync_WhenRefreshReturnsEmptyAccessToken_ReturnsNull()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWithTokens(string.Empty, "new-refresh", DateTime.UtcNow.AddMinutes(15)));
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetOrRefreshAsync_MissingAccessCookieButValidRefreshCookie_StillRefreshes()
    {
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));
        var context = CreateContext(accessToken: null, refreshToken: "old-refresh");

        SessionTokenResult? result = await harness.Sut.GetOrRefreshAsync(context);

        result.Should().NotBeNull();
        result!.Value.AccessToken.Should().Be("new-access");
    }

    // ── Transport and payload failures ──
    // These run during SSR: an escaping exception turned a signed-in user's navigation into a 500
    // instead of an anonymous render.
    [Fact]
    public async Task GetOrRefreshAsync_WhenRefreshCallThrows_ReturnsNullWithoutThrowing()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(_ => throw new HttpRequestException("connection refused"));
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionTokenResult? result = null;
        Func<Task> act = async () => result = await harness.Sut.GetOrRefreshAsync(context);

        await act.Should().NotThrowAsync("a transport failure means no session, not a broken request");
        result.Should().BeNull();
        context.Response.Headers.SetCookie.Count.Should().Be(0);
        context.Items.Should().NotContainKey(CookieTokenReader.FreshAccessTokenItemKey);
    }

    [Fact]
    public async Task GetOrRefreshAsync_WhenRefreshReturnsMalformedSuccessBody_ReturnsNullWithoutThrowing()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{ not json at all", System.Text.Encoding.UTF8, "application/json"),
        });
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionTokenResult? result = null;
        Func<Task> act = async () => result = await harness.Sut.GetOrRefreshAsync(context);

        await act.Should().NotThrowAsync();
        result.Should().BeNull();
        context.Response.Headers.SetCookie.Count.Should().Be(0);
    }

    [Fact]
    public async Task GetOrRefreshAsync_AfterAFailedRefresh_RetriesOnTheNextCall()
    {
        // Only a successful rotation is cached, so a failure must not stick to the refresh token.
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(_ => throw new HttpRequestException("connection refused"));

        await harness.Sut.GetOrRefreshAsync(CreateContext(accessToken: expired, refreshToken: "old-refresh"));
        await harness.Sut.GetOrRefreshAsync(CreateContext(accessToken: expired, refreshToken: "old-refresh"));

        harness.Handler.CallCount.Should().Be(2, "a failed refresh is never cached");
    }

    // ── Rotation-grace single flight ──
    [Fact]
    public async Task GetOrRefreshAsync_SiblingRequestWithSameOldRefreshToken_UsesCachedRotation()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));
        var first = CreateContext(accessToken: expired, refreshToken: "old-refresh");
        var sibling = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionTokenResult? firstResult = await harness.Sut.GetOrRefreshAsync(first);
        SessionTokenResult? siblingResult = await harness.Sut.GetOrRefreshAsync(sibling);

        harness.Handler.CallCount.Should().Be(1, "the rotation-grace cache must prevent double rotation");
        firstResult!.Value.AccessToken.Should().Be("new-access");
        siblingResult!.Value.AccessToken.Should().Be("new-access");
        sibling.Items[CookieTokenReader.FreshAccessTokenItemKey].Should().Be(
            "new-access", "the sibling still gets cookies and the stashed token for its own SSR pass");
    }

    [Fact]
    public async Task GetOrRefreshAsync_SiblingFromAnotherBrowserOrigin_DoesNotGetTheCachedRotation()
    {
        // The same (stolen) refresh token replayed from another IP and user agent inside the grace
        // window must not be handed the successor pair: it misses the grace cache and goes to the
        // identity endpoint, which decides on its own.
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWith(HttpStatusCode.Unauthorized));
        harness.Handler.Responder = RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15));
        var first = CreateContext(accessToken: expired, refreshToken: "old-refresh");
        first.Request.Headers.UserAgent = "Mozilla/5.0 (Windows NT 10.0)";
        first.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var replay = CreateContext(accessToken: expired, refreshToken: "old-refresh");
        replay.Request.Headers.UserAgent = "curl/8.0";
        replay.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");

        (await harness.Sut.GetOrRefreshAsync(first))!.Value.AccessToken.Should().Be("new-access");
        harness.Handler.Responder = RespondWith(HttpStatusCode.Unauthorized);
        SessionRefreshOutcome replayed = await harness.Sut.ValidateOrRefreshAsync(replay);

        harness.Handler.CallCount.Should().Be(2, "a grace hit from a different origin is a miss");
        replayed.Status.Should().Be(SessionRefreshStatus.Rejected);
        replay.Items.Should().NotContainKey(CookieTokenReader.FreshAccessTokenItemKey);
        replay.Response.Headers.SetCookie.Count.Should().Be(0);
    }

    [Fact]
    public async Task GetOrRefreshAsync_SiblingFromTheSameBrowserOrigin_GetsTheCachedRotation()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));
        var first = CreateContext(accessToken: expired, refreshToken: "old-refresh");
        var sibling = CreateContext(accessToken: expired, refreshToken: "old-refresh");
        foreach (var context in new[] { first, sibling })
        {
            context.Request.Headers.UserAgent = "Mozilla/5.0 (Windows NT 10.0)";
            context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        }

        await harness.Sut.GetOrRefreshAsync(first);
        (await harness.Sut.GetOrRefreshAsync(sibling))!.Value.AccessToken.Should().Be("new-access");

        harness.Handler.CallCount.Should().Be(1);
    }

    [Fact]
    public void CacheKey_IsAHashOfTheRefreshToken_NeverTheTokenItself()
    {
        var key = CookieSessionRefresher.CacheKey("old-refresh-token-value");

        key.Should().NotContain("old-refresh-token-value")
            .And.MatchRegex("^mmca:session-refresh:[0-9a-f]{64}$");
        CookieSessionRefresher.CacheKey("old-refresh-token-value").Should().Be(key, "the key is deterministic");
        CookieSessionRefresher.CacheKey("another-token").Should().NotBe(key);
    }

    // ── Per-token single flight (M52) ──
    // The lock is held across the outbound refresh call, so a process-wide one made every unrelated
    // user's cold navigation queue behind whichever refresh happened to be in flight.
    [Fact]
    public async Task GetOrRefreshAsync_ConcurrentDifferentTokens_RefreshInParallel()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));
        const string tokenA = "refresh-a";
        string tokenB = TokenOnAnotherStripeThan(tokenA);

        harness.Handler.BlockWhenBodyContains = tokenA;
        Task<SessionTokenResult?> blocked = harness.Sut.GetOrRefreshAsync(
            CreateContext(accessToken: expired, refreshToken: tokenA));
        await harness.Handler.Entered.Task.WaitAsync(WaitTimeout);

        SessionTokenResult? unrelated = await harness.Sut
            .GetOrRefreshAsync(CreateContext(accessToken: expired, refreshToken: tokenB))
            .WaitAsync(WaitTimeout);

        unrelated.Should().NotBeNull("an unrelated token must not queue behind an in-flight refresh");
        blocked.IsCompleted.Should().BeFalse();

        harness.Handler.Gate.SetResult();
        (await blocked.WaitAsync(WaitTimeout)).Should().NotBeNull();
        harness.Handler.CallCount.Should().Be(2, "two distinct tokens each rotate once");
    }

    [Fact]
    public async Task GetOrRefreshAsync_ConcurrentSameToken_SecondReusesRotationWithoutSecondCall()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));

        harness.Handler.BlockWhenBodyContains = "old-refresh";
        Task<SessionTokenResult?> first = harness.Sut.GetOrRefreshAsync(
            CreateContext(accessToken: expired, refreshToken: "old-refresh"));
        await harness.Handler.Entered.Task.WaitAsync(WaitTimeout);

        Task<SessionTokenResult?> second = harness.Sut.GetOrRefreshAsync(
            CreateContext(accessToken: expired, refreshToken: "old-refresh"));

        second.IsCompleted.Should().BeFalse("the same token must still serialize on one stripe");

        harness.Handler.Gate.SetResult();
        SessionTokenResult?[] results = await Task.WhenAll(first, second).WaitAsync(WaitTimeout);

        harness.Handler.CallCount.Should().Be(1, "the queued sibling reuses the rotation-grace entry");
        results[0]!.Value.AccessToken.Should().Be("new-access");
        results[1]!.Value.AccessToken.Should().Be("new-access");
    }

    // ── Outcome mapping (the same-origin proxy clears cookies only on Rejected) ──
    public static TheoryData<HttpStatusCode> RefusalStatuses =>
        [HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden];

    public static TheoryData<HttpStatusCode> TransientStatuses =>
        [
            HttpStatusCode.InternalServerError,
            HttpStatusCode.BadGateway,
            HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.GatewayTimeout,
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.RequestTimeout,
        ];

    [Theory]
    [MemberData(nameof(RefusalStatuses))]
    public async Task ValidateOrRefreshAsync_IdentityEndpointRefusesTheRefreshToken_IsRejected(HttpStatusCode status)
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWith(status));
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(context);

        outcome.Status.Should().Be(SessionRefreshStatus.Rejected);
        outcome.Session.Should().BeNull();
        context.Response.Headers.SetCookie.Count.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(RefusalStatuses))]
    public async Task RefreshAsync_IdentityEndpointRefusesTheRefreshToken_IsRejected(HttpStatusCode status)
    {
        using var harness = CreateSut(RespondWith(status));

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(
            CreateContext(accessToken: CreateJwt(DateTime.UtcNow.AddMinutes(10)), refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Rejected);
    }

    [Theory]
    [MemberData(nameof(TransientStatuses))]
    public async Task ValidateOrRefreshAsync_IdentityEndpointCannotDecide_IsUnavailable_AndWritesNoCookies(HttpStatusCode status)
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWith(status));
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(context);

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable, "a {0} says nothing about whether the refresh token is still good", status);
        outcome.Session.Should().BeNull();
        outcome.RetryAfter.Should().BeNull();
        context.Response.Headers.SetCookie.Count.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(TransientStatuses))]
    public async Task RefreshAsync_IdentityEndpointCannotDecide_IsUnavailable(HttpStatusCode status)
    {
        using var harness = CreateSut(RespondWith(status));

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(
            CreateContext(accessToken: CreateJwt(DateTime.UtcNow.AddMinutes(10)), refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable);
    }

    // A 409 is the identity endpoint saying another request (another tab, another replica) rotated this
    // refresh token a moment ago, inside the reuse grace. The session is fine: the browser picks up the
    // winner's cookie on its next request, so this must never be read as a refusal that clears cookies.
    [Fact]
    public async Task ValidateOrRefreshAsync_RotationRaceConflict_IsUnavailable_AndKeepsTheCookies()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(RespondWith(HttpStatusCode.Conflict));
        var context = CreateContext(accessToken: expired, refreshToken: "old-refresh");

        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(context);

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable, "a lost rotation race is transient, not a refused token");
        outcome.Session.Should().BeNull();
        context.Response.Headers.SetCookie.Count.Should().Be(0, "neither a new cookie nor a deletion is written");
    }

    [Fact]
    public async Task RefreshAsync_RotationRaceConflict_IsUnavailable()
    {
        using var harness = CreateSut(RespondWith(HttpStatusCode.Conflict));

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(
            CreateContext(accessToken: CreateJwt(DateTime.UtcNow.AddMinutes(10)), refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, SessionRefreshStatus.Unavailable)]
    [InlineData(HttpStatusCode.Unauthorized, SessionRefreshStatus.Rejected)]
    public void ClassifyFailure_MapsTheRotationRaceToUnavailable_AndARefusalToRejected(HttpStatusCode status, SessionRefreshStatus expected) =>
        CookieSessionRefresher.ClassifyFailure(status).Should().Be(expected);

    [Fact]
    public async Task RefreshAsync_NetworkFailure_IsUnavailable()
    {
        using var harness = CreateSut(_ => throw new HttpRequestException("connection refused"));

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(CreateContext(accessToken: null, refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable);
    }

    // With the gateway down the standard resilience handler throws its own rejections, not a transport
    // exception; found live, where the TimeoutRejectedException escaped as a 500 after 30 seconds.
    public static TheoryData<string> ResilienceRejections => ["timeout", "circuit"];

    [Theory]
    [MemberData(nameof(ResilienceRejections))]
    public async Task RefreshAsync_ResiliencePipelineRejection_IsUnavailable(string kind)
    {
        Exception rejection = kind == "timeout"
            ? new Polly.Timeout.TimeoutRejectedException("attempt timed out")
            : new Polly.CircuitBreaker.BrokenCircuitException("circuit open");
        using var harness = CreateSut(_ => throw rejection);

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(CreateContext(accessToken: null, refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable);
    }

    // AUTH-109: the call holds a lock stripe shared with other users' refreshes, so a hung identity
    // call is abandoned at SessionCookieSettings.RefreshTimeout instead of holding the stripe.
    [Fact]
    public async Task RefreshAsync_WhenTheIdentityCallHangs_IsAbandonedAtTheRefreshTimeout_AsUnavailable()
    {
        using var handler = new HangingHttpMessageHandler();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(x => x.EnvironmentName).Returns(Environments.Production);
        var sut = new CookieSessionRefresher(
            new StubHttpClientFactory(handler),
            cache,
            environment.Object,
            NullLogger<CookieSessionRefresher>.Instance,
            TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new SessionCookieSettings { RefreshTimeout = TimeSpan.FromMilliseconds(100) }),
            TestCookieProtection.Provider);

        var refresh = sut.RefreshAsync(CreateContext(accessToken: null, refreshToken: "old-refresh"), TestContext.Current.CancellationToken);
        var finished = await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        finished.Should().BeSameAs(refresh, "the refresh must not wait on a hung identity call past its own timeout");
        (await refresh).Status.Should().Be(SessionRefreshStatus.Unavailable);
        handler.SawCancellation.Should().BeTrue("the timeout cancels the outbound call");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void SessionCookieSettings_RefreshTimeout_RejectsANonPositiveValue(int seconds)
    {
        var act = () => new SessionCookieSettings { RefreshTimeout = TimeSpan.FromSeconds(seconds) };

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void SessionCookieSettings_RefreshTimeout_DefaultsToTenSeconds() =>
        new SessionCookieSettings().RefreshTimeout.Should().Be(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task ValidateOrRefreshAsync_Timeout_IsUnavailable()
    {
        string expired = CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        using var harness = CreateSut(_ => throw new TaskCanceledException("HttpClient.Timeout elapsed", new TimeoutException()));

        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(CreateContext(accessToken: expired, refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable);
    }

    [Fact]
    public async Task RefreshAsync_UnavailableWithRetryAfterDelta_CarriesTheDelay()
    {
        using var harness = CreateSut(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(CreateContext(accessToken: null, refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable);
        outcome.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RefreshAsync_UnavailableWithRetryAfterDate_CarriesTheDelayFromTheInjectedClock()
    {
        var fixedNow = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        using var harness = CreateSut(
            _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(fixedNow.AddMinutes(2));
                return response;
            },
            new FakeTimeProvider(fixedNow));

        SessionRefreshOutcome outcome = await harness.Sut.RefreshAsync(CreateContext(accessToken: null, refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Unavailable);
        outcome.RetryAfter.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task ValidateOrRefreshAsync_NoRefreshCookie_IsRejected_WithoutHttpCall()
    {
        using var harness = CreateSut(RespondWith(HttpStatusCode.InternalServerError));

        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(
            CreateContext(accessToken: CreateJwt(DateTime.UtcNow.AddMinutes(-5)), refreshToken: null));

        outcome.Status.Should().Be(SessionRefreshStatus.Rejected);
        harness.Handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task ValidateOrRefreshAsync_ValidAccessCookie_IsRefreshed_WithoutHttpCall()
    {
        string valid = CreateJwt(DateTime.UtcNow.AddMinutes(10));
        using var harness = CreateSut(RespondWith(HttpStatusCode.InternalServerError));

        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(CreateContext(accessToken: valid, refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Refreshed);
        outcome.Session!.Value.AccessToken.Should().Be(valid);
        harness.Handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task ValidateOrRefreshAsync_SuccessfulRotation_IsRefreshed()
    {
        using var harness = CreateSut(RespondWithTokens("new-access", "new-refresh", DateTime.UtcNow.AddMinutes(15)));

        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(
            CreateContext(accessToken: CreateJwt(DateTime.UtcNow.AddMinutes(-5)), refreshToken: "old-refresh"));

        outcome.Status.Should().Be(SessionRefreshStatus.Refreshed);
        outcome.Session!.Value.AccessToken.Should().Be("new-access");
    }

    // -- Silent refresh across access-token expiry (Store manual case X-17) --
    // Store manual case X-17 ("Session survives access-token expiry through silent refresh") cannot
    // be automated end to end: the access token lives 15 minutes and its expiry is judged on the
    // server clock. These tests cover it here instead, moving the refresher's injected clock with
    // FakeTimeProvider across the 30-second skew threshold before the token's expiry.
    private static readonly DateTimeOffset X17Start = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan X17AccessTokenLifetime = TimeSpan.FromMinutes(15);

    [Fact]
    public async Task ValidateOrRefreshAsync_AsTheClockReachesTheExpiryThreshold_RefreshesOnceAndReplacesBothCookies()
    {
        var clock = new FakeTimeProvider(X17Start);
        DateTime firstExpiry = X17Start.UtcDateTime.Add(X17AccessTokenLifetime);
        string firstAccess = CreateJwt(firstExpiry);
        DateTime rotatedExpiry = firstExpiry.Add(X17AccessTokenLifetime);
        string rotatedAccess = CreateJwt(rotatedExpiry);
        using var harness = CreateSut(RespondWithTokens(rotatedAccess, "refresh-2", rotatedExpiry), clock);

        // Well before expiry: the access cookie is returned as-is, nothing is called or written.
        var fresh = CreateContext(accessToken: firstAccess, refreshToken: "refresh-1");
        SessionRefreshOutcome early = await harness.Sut.ValidateOrRefreshAsync(fresh);
        early.Status.Should().Be(SessionRefreshStatus.Refreshed);
        early.Session!.Value.AccessToken.Should().Be(firstAccess);
        harness.Handler.CallCount.Should().Be(0);
        fresh.Response.Headers.SetCookie.Count.Should().Be(0);

        // One second outside the skew window: still valid, still no refresh.
        clock.Advance(X17AccessTokenLifetime - TimeSpan.FromSeconds(31));
        var almost = CreateContext(accessToken: firstAccess, refreshToken: "refresh-1");
        (await harness.Sut.ValidateOrRefreshAsync(almost)).Session!.Value.AccessToken.Should().Be(firstAccess);
        harness.Handler.CallCount.Should().Be(0, "31 seconds of life left is outside the 30-second skew");

        // Exactly at the threshold (30 seconds of life left counts as expired): one silent refresh.
        clock.Advance(TimeSpan.FromSeconds(1));
        var atThreshold = CreateContext(accessToken: firstAccess, refreshToken: "refresh-1");
        SessionRefreshOutcome refreshed = await harness.Sut.ValidateOrRefreshAsync(atThreshold);

        refreshed.Status.Should().Be(SessionRefreshStatus.Refreshed);
        refreshed.Session!.Value.AccessToken.Should().Be(rotatedAccess);
        refreshed.Session.Value.AccessTokenExpiry.Should().Be(rotatedExpiry);
        harness.Handler.CallCount.Should().Be(1);
        harness.Handler.LastRequestBody.Should().Contain("refresh-1", "the old refresh cookie is what gets exchanged");
        string setCookies = atThreshold.Response.Headers.SetCookie.ToString();
        setCookies.Should().Contain($"{SessionCookieEndpoints.RefreshTokenCookieName}=refresh-2")
            .And.NotContain(rotatedAccess, "the access cookie is written DataProtection-protected");
        TestCookieProtection.Unprotect(ReadSetAccessCookie(atThreshold)).Should().Be(rotatedAccess);
        atThreshold.Items[CookieTokenReader.FreshAccessTokenItemKey].Should().Be(rotatedAccess);

        // The browser's next navigation carries the rotated cookies: valid again, no second refresh.
        clock.Advance(TimeSpan.FromMinutes(1));
        var next = CreateContext(accessToken: rotatedAccess, refreshToken: "refresh-2");
        SessionRefreshOutcome after = await harness.Sut.ValidateOrRefreshAsync(next);
        after.Session!.Value.AccessToken.Should().Be(rotatedAccess);
        harness.Handler.CallCount.Should().Be(1, "the session survived expiry through exactly one refresh");
        next.Response.Headers.SetCookie.Count.Should().Be(0);
    }

    [Fact]
    public async Task ValidateOrRefreshAsync_PastExpiryWhenTheRefreshIsRefused_EndsTheSession()
    {
        // The refused path of X-17: the refresher reports Rejected with no session, writes no cookie
        // and stashes no token, so the request renders signed out. Deleting the dead cookies is the
        // caller's job (the same-origin proxy clears them only on Rejected).
        var clock = new FakeTimeProvider(X17Start);
        string access = CreateJwt(X17Start.UtcDateTime.Add(X17AccessTokenLifetime));
        using var harness = CreateSut(RespondWith(HttpStatusCode.Unauthorized), clock);

        clock.Advance(X17AccessTokenLifetime + TimeSpan.FromMinutes(1));
        var context = CreateContext(accessToken: access, refreshToken: "revoked-refresh");
        SessionRefreshOutcome outcome = await harness.Sut.ValidateOrRefreshAsync(context);

        outcome.Status.Should().Be(SessionRefreshStatus.Rejected);
        outcome.Session.Should().BeNull();
        harness.Handler.CallCount.Should().Be(1);
        context.Response.Headers.SetCookie.Count.Should().Be(0);
        context.Items.Should().NotContainKey(CookieTokenReader.FreshAccessTokenItemKey);
    }

    // ── The refresh client's name is public API ──
    // A host that configures the named client the refresher calls (its primary handler, a proxy, a
    // timeout) must name it through the package, not by copying the literal. The value stays the
    // one hosts already copied, so a host that did keeps working.
    [Fact]
    public void RefreshClientName_IsAPublicConstantAHostCanName()
    {
        var publicConstants = typeof(ICookieSessionRefresher).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(field => field.IsLiteral
                && field.FieldType == typeof(string)
                && string.Equals((string?)field.GetRawConstantValue(), "SessionCookieRefreshClient", StringComparison.Ordinal))
            .Select(field => field.DeclaringType!.FullName + "." + field.Name)
            .ToList();

        publicConstants.Should().NotBeEmpty(
            "the named client the refresher calls must be reachable from the public API of MMCA.Common.API");
    }

    // ── Helpers ──
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Finds a refresh token whose stripe differs from <paramref name="token"/>'s, so the parallel
    /// test cannot flake on the one-in-<see cref="KeyedSemaphoreStripe.DefaultWidth"/> collision that
    /// striping accepts by design. Mirrors the stripe's ordinal-hash fold over the real cache key,
    /// which is also the striping key.
    /// </summary>
    private static string TokenOnAnotherStripeThan(string token)
    {
        uint target = StripeOf(token);
        for (int i = 0; i < 1000; i++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"refresh-b-{i}");
            if (StripeOf(candidate) != target)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("No candidate refresh token landed on a different stripe.");
    }

    // The value of the access-token Set-Cookie the refresher appended to the response.
    private static string ReadSetAccessCookie(HttpContext context)
    {
        var prefix = SessionCookieEndpoints.AccessTokenCookieName + "=";
        var header = context.Response.Headers.SetCookie
            .Single(value => value!.StartsWith(prefix, StringComparison.Ordinal))!;
        var end = header.IndexOf(';', StringComparison.Ordinal);
        return header[prefix.Length..(end < 0 ? header.Length : end)];
    }

    private static uint StripeOf(string refreshToken) =>
        (uint)string.GetHashCode(CookieSessionRefresher.CacheKey(refreshToken), StringComparison.Ordinal)
        % KeyedSemaphoreStripe.DefaultWidth;

    private static string CreateJwt(DateTime expires) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            notBefore: expires.AddMinutes(-30),
            expires: expires));

    private static DefaultHttpContext CreateContext(string? accessToken, string? refreshToken)
    {
        var context = new DefaultHttpContext();
        var cookies = new List<string>();
        if (accessToken is not null)
        {
            cookies.Add($"{SessionCookieEndpoints.AccessTokenCookieName}={TestCookieProtection.Protect(accessToken)}");
        }

        if (refreshToken is not null)
        {
            cookies.Add($"{SessionCookieEndpoints.RefreshTokenCookieName}={refreshToken}");
        }

        if (cookies.Count > 0)
        {
            context.Request.Headers.Cookie = string.Join("; ", cookies);
        }

        return context;
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> RespondWith(HttpStatusCode statusCode) =>
        _ => new HttpResponseMessage(statusCode);

    private static Func<HttpRequestMessage, HttpResponseMessage> RespondWithTokens(
        string accessToken,
        string refreshToken,
        DateTime accessTokenExpiry) =>
        _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new AuthenticationResponse(accessToken, refreshToken, accessTokenExpiry)),
        };

    private static RefresherHarness CreateSut(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        TimeProvider? timeProvider = null) =>
        new(responder, timeProvider);

    private sealed class RefresherHarness : IDisposable
    {
        private readonly MemoryCache _cache;

        public RefresherHarness(Func<HttpRequestMessage, HttpResponseMessage> responder, TimeProvider? timeProvider)
        {
            Handler = new StubHttpMessageHandler(responder);
            _cache = new MemoryCache(new MemoryCacheOptions());
            var environment = new Mock<IWebHostEnvironment>();
            environment.SetupGet(x => x.EnvironmentName).Returns(Environments.Production);
            Sut = new CookieSessionRefresher(
                new StubHttpClientFactory(Handler),
                _cache,
                environment.Object,
                NullLogger<CookieSessionRefresher>.Instance,
                timeProvider ?? TimeProvider.System,
                Microsoft.Extensions.Options.Options.Create(new SessionCookieSettings()),
                TestCookieProtection.Provider);
        }

        public CookieSessionRefresher Sut { get; }

        public StubHttpMessageHandler Handler { get; }

        public void Dispose()
        {
            // The sut is not disposable: its striped locks are held for the process lifetime by design.
            Handler.Dispose();
            _cache.Dispose();
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
    }

    /// <summary>Never answers; completes only when the call's token is cancelled.</summary>
    private sealed class HangingHttpMessageHandler : HttpMessageHandler
    {
        public bool SawCancellation { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                SawCancellation = true;
                throw;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        private int _callCount;

        // Counted with Interlocked because the concurrency tests drive this handler from two
        // requests at once.
        public int CallCount => Volatile.Read(ref _callCount);

        /// <summary>Answers each call; a test may swap it between calls.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = responder;

        public Uri? LastRequestUri { get; private set; }

        public string? LastRequestBody { get; private set; }

        public string? LastUserAgent { get; private set; }

        public string? LastForwardedFor { get; private set; }

        /// <summary>Completed once a blocking call has entered the handler and is waiting on <see cref="Gate"/>.</summary>
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Released by the test to let the blocked call finish.</summary>
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, a call whose body carries this token parks on <see cref="Gate"/>.</summary>
        public string? BlockWhenBodyContains { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            LastRequestUri = request.RequestUri;
            LastUserAgent = request.Headers.TryGetValues("User-Agent", out var agents) ? string.Join(" ", agents) : null;
            LastForwardedFor = request.Headers.TryGetValues("X-Forwarded-For", out var forwarded) ? string.Join(",", forwarded) : null;
            string? body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            LastRequestBody = body;

            if (BlockWhenBodyContains is { } marker
                && body?.Contains(marker, StringComparison.Ordinal) == true)
            {
                Entered.TrySetResult();
                await Gate.Task.ConfigureAwait(false);
            }

            return Responder(request);
        }
    }
}
