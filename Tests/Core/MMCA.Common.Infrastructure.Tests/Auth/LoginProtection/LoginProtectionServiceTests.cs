using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Auth.LoginProtection;

/// <summary>
/// Verifies the ADR-029 brute-force protections: lockout checks, the exponential-backoff
/// lockout math (including the <c>MaxLockoutSeconds</c> cap), the TTL written per attempt,
/// reset behavior, and the per-IP registration window.
/// </summary>
public sealed class LoginProtectionServiceTests
{
    private const string TestEmail = "user@example.com";
    private const string TestIp = "203.0.113.7";

    // L237: the client IP is hashed into the key, never written raw.
    private static readonly string RegistrationKey = $"registration:ip:{HashedIp(TestIp)}";

    private static readonly string AttemptsKey = $"login:attempts:{EmailIdentity.KeySegment(TestEmail)}";
    private static readonly string LockoutKey = $"login:lockout:{EmailIdentity.KeySegment(TestEmail)}";
    private static readonly string LockoutUntilKey = $"login:lockout-until:{EmailIdentity.KeySegment(TestEmail)}";
    private static readonly string LockoutMarkerKey = $"login:lockout-mark:{EmailIdentity.KeySegment(TestEmail)}";
    private static readonly string AccountAttemptsKey = $"login:account-attempts:{EmailIdentity.KeySegment(TestEmail)}";

    // ── Lockout check ──
    [Fact]
    public async Task CheckLockoutAsync_WhenNoLockoutRecorded_ReturnsSuccess()
    {
        var (sut, _) = CreateSut();

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task CheckLockoutAsync_WhenLockedOut_ReturnsTooManyRequestsFailure()
    {
        var (sut, cache) = CreateSut();
        cache.Seed(LockoutKey, true);

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.TooManyAttempts" && e.Type == ErrorType.TooManyRequests);
    }

    // A reset removes the lockout from the shared store and from THIS replica's local copy only, so a
    // lockout read through the local tier stayed live on every other replica for up to its L1 lifetime.
    [Fact]
    public async Task CheckLockoutAsync_ReadsTheLockoutFromTheSharedStore_NeverFromALocalCopy()
    {
        var cache = new Mock<ICacheService>();
        cache.Setup(c => c.GetFromSharedStoreAsync<bool?>(LockoutKey, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var sut = new LoginProtectionService(cache.Object, new InMemoryCounterStore(), Options.Create(new LoginProtectionSettings()));

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsFailure.Should().BeTrue("the shared store holds the lockout");
        cache.Verify(c => c.GetFromSharedStoreAsync<bool?>(LockoutKey, It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(c => c.GetAsync<bool?>(LockoutKey, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CheckLockoutAsync_WhenOnlyAStaleLocalCopySaysLocked_Succeeds()
    {
        var cache = new Mock<ICacheService>();
        cache.Setup(c => c.GetAsync<bool?>(LockoutKey, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        cache.Setup(c => c.GetFromSharedStoreAsync<bool?>(LockoutKey, It.IsAny<CancellationToken>())).ReturnsAsync((bool?)null);
        var sut = new LoginProtectionService(cache.Object, new InMemoryCounterStore(), Options.Create(new LoginProtectionSettings()));

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsSuccess.Should().BeTrue("a reset on another replica cleared the shared lockout");
    }

    // ── Failed-attempt counting ──
    [Fact]
    public async Task IncrementFailedAttemptsAsync_FirstAttempt_WritesCountOfOneWithWindowTtl()
    {
        var (sut, cache) = CreateSut(failedAttemptWindowMinutes: 30);

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        cache.Values[AttemptsKey].Should().Be(1L);
        cache.Ttls[AttemptsKey].Should().Be(TimeSpan.FromMinutes(30));
        cache.Values.Should().NotContainKey(LockoutKey, "below the threshold no lockout is applied");
    }

    [Fact]
    public async Task IncrementFailedAttemptsAsync_BelowThreshold_DoesNotApplyLockout()
    {
        var (sut, cache) = CreateSut(maxFailedAttempts: 5);
        cache.Seed(AttemptsKey, 3L);

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        cache.Values[AttemptsKey].Should().Be(4L);
        cache.Values.Should().NotContainKey(LockoutKey);
    }

    [Fact]
    public async Task IncrementFailedAttemptsAsync_AtThreshold_AppliesOneSecondLockout()
    {
        // newCount == MaxFailedAttempts means zero excess attempts: min(1 << 0, cap) == 1 second.
        var (sut, cache) = CreateSut(maxFailedAttempts: 5, maxLockoutSeconds: 300);
        cache.Seed(AttemptsKey, 4L);

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        cache.Values[LockoutKey].Should().Be(true);
        cache.Ttls[LockoutKey].Should().Be(TimeSpan.FromSeconds(1));
    }

    // ── Lockout expiry and the retry hint (Store manual test Run 4, O6b) ──
    [Fact]
    public async Task IncrementFailedAttemptsAsync_PastThreshold_StoresWhenTheLockoutEnds()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        var (sut, cache) = CreateSut(maxFailedAttempts: 5, maxLockoutSeconds: 300, timeProvider: time);
        cache.Seed(AttemptsKey, 6L);

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        // Two past the threshold: 1 << 2 = 4 seconds.
        cache.Values[LockoutUntilKey].Should().Be(time.GetUtcNow().AddSeconds(4).ToUnixTimeMilliseconds());
        cache.Ttls[LockoutUntilKey].Should().Be(TimeSpan.FromSeconds(4), "the expiry lives exactly as long as the lockout");
    }

    [Fact]
    public async Task CheckLockoutAsync_WithAStoredExpiry_CarriesTheTimeLeftAsRetryAfter()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        var (sut, cache) = CreateSut(maxFailedAttempts: 5, maxLockoutSeconds: 300, timeProvider: time);
        cache.Seed(AttemptsKey, 9L);
        await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        time.Advance(TimeSpan.FromSeconds(10));

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        // Five past the threshold: 1 << 5 = 32 seconds, ten of them gone.
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Auth.TooManyAttempts");
        error.RetryAfter.Should().Be(TimeSpan.FromSeconds(22));
    }

    [Fact]
    public async Task CheckLockoutAsync_LegacyFlagWithNoExpiry_StillLocksOut_WithNoRetryAfter()
    {
        // A lockout cached as a bare `true` before the expiry key existed.
        var (sut, cache) = CreateSut();
        cache.Seed(LockoutKey, true);

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsFailure.Should().BeTrue("the flag, not the expiry, decides whether the account is locked");
        result.Errors.Should().ContainSingle().Which.RetryAfter.Should().BeNull();
    }

    [Fact]
    public async Task CheckLockoutAsync_ExpiryAlreadyPassed_StillLocksOut_WithNoRetryAfter()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        var (sut, cache) = CreateSut(timeProvider: time);
        cache.Seed(LockoutKey, true);
        cache.Seed(LockoutUntilKey, time.GetUtcNow().AddSeconds(-1).ToUnixTimeMilliseconds());

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.RetryAfter.Should().BeNull("a zero hint would send the client straight back into the lockout");
    }

    [Fact]
    public async Task CheckLockoutAsync_NotLocked_NeverReadsTheExpiry()
    {
        var cache = new Mock<ICacheService>();
        cache.Setup(c => c.GetFromSharedStoreAsync<bool?>(LockoutKey, It.IsAny<CancellationToken>())).ReturnsAsync((bool?)null);
        var sut = new LoginProtectionService(cache.Object, new InMemoryCounterStore(), Options.Create(new LoginProtectionSettings()));

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsSuccess.Should().BeTrue();
        cache.Verify(c => c.GetFromSharedStoreAsync<long?>(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResetFailedAttemptsAsync_AlsoClearsTheLockoutExpiry()
    {
        var (sut, cache) = CreateSut();
        cache.Seed(LockoutKey, true);
        cache.Seed(LockoutUntilKey, 1L);

        await sut.ResetFailedAttemptsAsync(TestEmail, null);

        cache.Values.Should().NotContainKey(LockoutUntilKey);
    }

    [Theory]
    [InlineData(4, 1)] // newCount 5, excess 0: 1 << 0 = 1s
    [InlineData(5, 2)] // newCount 6, excess 1: 1 << 1 = 2s
    [InlineData(6, 4)] // newCount 7, excess 2: 1 << 2 = 4s
    [InlineData(7, 8)] // newCount 8, excess 3: 1 << 3 = 8s
    [InlineData(12, 256)] // newCount 13, excess 8: 1 << 8 = 256s (last value under the cap)
    [InlineData(13, 300)] // newCount 14, excess 9: 1 << 9 = 512s, capped to MaxLockoutSeconds
    [InlineData(20, 300)] // deep excess stays pinned at the cap
    [InlineData(35, 300)] // excess 31: unclamped 1 << 31 is negative; the clamped exponent keeps the cap
    [InlineData(36, 300)] // excess 32: unclamped shift masks to 1 << 0 = 1s; must stay at the cap
    [InlineData(40, 300)] // excess 36: unclamped shift masks to 1 << 4 = 16s; must stay at the cap
    public async Task IncrementFailedAttemptsAsync_ExponentialBackoff_MatchesMinOfShiftAndCap(
        int previousAttempts,
        int expectedLockoutSeconds)
    {
        var (sut, cache) = CreateSut(maxFailedAttempts: 5, maxLockoutSeconds: 300);
        cache.Seed(AttemptsKey, (long)previousAttempts);

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        cache.Values[LockoutKey].Should().Be(true);
        cache.Ttls[LockoutKey].Should().Be(TimeSpan.FromSeconds(expectedLockoutSeconds));
    }

    // Fixed window (C1): only the increment that creates the counter sets its lifetime. A failure
    // that re-stamped it would let a steady trickle of guesses hold the window open forever.
    [Fact]
    public async Task IncrementFailedAttemptsAsync_OnAnExistingCounter_LeavesItsWindowAlone()
    {
        var (sut, cache) = CreateSut(maxFailedAttempts: 5, failedAttemptWindowMinutes: 15);
        cache.Seed(AttemptsKey, 7L, TimeSpan.FromMinutes(5));

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        cache.Values[AttemptsKey].Should().Be(8L);
        cache.Ttls[AttemptsKey].Should().Be(TimeSpan.FromMinutes(5), "the window opened by the first failure is never extended");
    }

    // ── Lockout log event (T13) ──
    // Spec A assertion 3: one Warning when the threshold is first crossed, none on the attempts
    // after it (a stuffing run cannot flood the log), and the email never appears in it.
    [Fact]
    public async Task IncrementFailedAttemptsAsync_LogsTheLockoutWarningOnceWhenTheThresholdIsCrossed_AndNeverTheEmail()
    {
        var logger = CreateRecordingLogger(out var logged);
        var store = new FakeCacheService();
        var sut = new LoginProtectionService(
            store,
            store,
            Options.Create(new LoginProtectionSettings { MaxFailedAttempts = 3, MaxLockoutSeconds = 300 }),
            logger);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        }

        // Each recorded attempt writes its own Information line; the lockout Warning is what this pins.
        logged.Where(e => e.Level == LogLevel.Warning).Should().BeEmpty("below the threshold no lockout warning is logged");

        for (var attempt = 3; attempt <= 8; attempt++)
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        }

        var warning = logged.Where(e => e.Level == LogLevel.Warning).Should()
            .ContainSingle("only the attempt that first crosses MaxFailedAttempts logs the lockout").Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("lockout tripped");
        warning.Message.Should().Contain("1s", "the lockout seconds of the tripping attempt are logged");
        warning.Message.Should().NotContain(TestEmail).And.NotContain("user@").And.NotContain("example.com");
        warning.Message.Should().NotContain(
            EmailIdentity.KeySegment(TestEmail),
            "the full digest of a guessable address is as good as the address; only a truncated prefix is logged");
        warning.Message.Should().Contain(EmailIdentity.KeySegment(TestEmail)[..12]);
    }

    // -- Failed-attempt log event (security review 2026-11-21, A4) --
    // One Information line per recorded failed attempt, carrying the truncated key hash and the count,
    // never the address.
    [Fact]
    public async Task IncrementFailedAttemptsAsync_LogsOneInformationLinePerAttemptWithTheKeyHashAndTheCount_AndNeverTheEmail()
    {
        var logger = CreateRecordingLogger(out var logged);
        var store = new FakeCacheService();
        var sut = new LoginProtectionService(
            store,
            store,
            Options.Create(new LoginProtectionSettings { MaxFailedAttempts = 10, MaxLockoutSeconds = 300 }),
            logger);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        }

        var lines = logged.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        lines.Should().HaveCount(3, "each recorded failed attempt writes exactly one Information line");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            // The hex hash may contain digits of its own, so the count is looked for outside it.
            lines[attempt - 1].Replace(EmailIdentity.KeySegment(TestEmail)[..12], string.Empty, StringComparison.Ordinal)
                .Should().Contain(attempt.ToString(System.Globalization.CultureInfo.InvariantCulture), "the line carries the attempt count");
        }

        foreach (var line in lines)
        {
            line.Should().Contain(EmailIdentity.KeySegment(TestEmail)[..12], "the line carries the truncated key hash");
            line.Should().NotContain(EmailIdentity.KeySegment(TestEmail), "only a truncated prefix of the digest is logged");
            line.Should().NotContainEquivalentOf(TestEmail).And.NotContainEquivalentOf("example.com");
        }
    }

    // ── Reset ──
    [Fact]
    public async Task ResetFailedAttemptsAsync_RemovesAttemptCounterAndLockout()
    {
        var (sut, cache) = CreateSut();
        cache.Seed(AttemptsKey, 6L);
        cache.Seed(LockoutKey, true);

        await sut.ResetFailedAttemptsAsync(TestEmail, null);

        cache.Values.Should().NotContainKey(AttemptsKey);
        cache.Values.Should().NotContainKey(LockoutKey);
    }

    // ── Registration rate limit ──
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task CheckRegistrationRateLimitAsync_WhenIpMissing_ReturnsSuccess(string? ipAddress)
    {
        var (sut, _) = CreateSut();

        Result result = await sut.CheckRegistrationRateLimitAsync(ipAddress);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task CheckRegistrationRateLimitAsync_BelowLimit_ReturnsSuccess()
    {
        var (sut, cache) = CreateSut(maxRegistrationsPerIpPerHour: 10);
        cache.Seed(RegistrationKey, 9L);

        Result result = await sut.CheckRegistrationRateLimitAsync(TestIp);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task CheckRegistrationRateLimitAsync_AtLimit_ReturnsTooManyRequestsWithTheWindowAsRetryAfter()
    {
        var (sut, cache) = CreateSut(maxRegistrationsPerIpPerHour: 10);
        cache.Seed(RegistrationKey, 10L);

        Result result = await sut.CheckRegistrationRateLimitAsync(TestIp);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.RegistrationRateLimitExceeded" && e.Type == ErrorType.TooManyRequests
            && e.RetryAfter == TimeSpan.FromMinutes(60));
    }

    // ── Registration counting ──
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task IncrementRegistrationCountAsync_WhenIpMissing_WritesNothing(string? ipAddress)
    {
        var (sut, cache) = CreateSut();

        await sut.IncrementRegistrationCountAsync(ipAddress);

        cache.Values.Should().BeEmpty();
    }

    [Fact]
    public async Task IncrementRegistrationCountAsync_FirstRegistration_WritesCountOfOneWithWindowTtl()
    {
        var (sut, cache) = CreateSut(registrationRateLimitWindowMinutes: 60);

        await sut.IncrementRegistrationCountAsync(TestIp);

        cache.Values[RegistrationKey].Should().Be(1L);
        cache.Ttls[RegistrationKey].Should().Be(TimeSpan.FromMinutes(60));
        cache.Values.Keys.Should().NotContain(k => k.Contains(TestIp, StringComparison.Ordinal));
    }

    [Fact]
    public async Task IncrementRegistrationCountAsync_ExistingCount_IncrementsWithinTheSameWindow()
    {
        var (sut, cache) = CreateSut(registrationRateLimitWindowMinutes: 45);
        cache.Seed(RegistrationKey, 2L, TimeSpan.FromMinutes(10));

        await sut.IncrementRegistrationCountAsync(TestIp);

        cache.Values[RegistrationKey].Should().Be(3L);
        cache.Ttls[RegistrationKey].Should().Be(TimeSpan.FromMinutes(10), "the window opened by the first registration is never extended");
    }

    // ASP-105 / M1: the cap counts a client the way the auth-ip throttle partitions it, so rotating the
    // low 64 bits of an IPv6 address, or switching between the mapped and plain IPv4 spelling, does not
    // open a fresh window.
    [Theory]
    [InlineData("2001:db8:5:6::1", "2001:db8:5:6:ffff:eeee:dddd:cccc")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData(" 203.0.113.7 ", "203.0.113.7")]
    public async Task IncrementRegistrationCountAsync_OneClientsAddressVariants_ShareOneWindow(string first, string second)
    {
        var (sut, cache) = CreateSut();

        await sut.IncrementRegistrationCountAsync(first);
        await sut.IncrementRegistrationCountAsync(second);

        cache.Values.Should().ContainSingle().Which.Value.Should().Be(2L);
    }

    [Fact]
    public async Task IncrementRegistrationCountAsync_DifferentSlash64s_CountSeparately()
    {
        var (sut, cache) = CreateSut();

        await sut.IncrementRegistrationCountAsync("2001:db8:5:6::1");
        await sut.IncrementRegistrationCountAsync("2001:db8:5:7::1");

        cache.Values.Should().HaveCount(2);
    }

    // ── Identity normalization ──
    // The counters must key off the same normalized address the user lookup resolves against.
    // Keying off raw request input let an attacker reset the ADR-029 backoff by varying case or
    // padding the address with whitespace: every variant got its own counter and lockout while
    // still targeting one account.
    [Theory]
    [InlineData("User@Example.com")]
    [InlineData("USER@EXAMPLE.COM")]
    [InlineData("  user@example.com  ")]
    public async Task IncrementFailedAttemptsAsync_EmailVariants_ShareOneAttemptCounter(string variant)
    {
        var (sut, cache) = CreateSut(maxFailedAttempts: 5);
        cache.Seed(AttemptsKey, 3L);

        await sut.IncrementFailedAttemptsAsync(variant, null);

        cache.Values[AttemptsKey].Should().Be(4L, "the variant must not get its own counter");
        cache.Values[AccountAttemptsKey].Should().Be(1L, "the per-account count normalizes the address the same way");
        cache.Values.Should().HaveCount(2, "one counter per scope, never one per spelling");
    }

    [Theory]
    [InlineData("User@Example.com")]
    [InlineData("USER@EXAMPLE.COM")]
    [InlineData("  user@example.com  ")]
    public async Task CheckLockoutAsync_EmailVariants_SeeTheSameLockout(string variant)
    {
        var (sut, cache) = CreateSut();
        cache.Seed(LockoutKey, true);

        Result result = await sut.CheckLockoutAsync(variant, null);

        result.IsFailure.Should().BeTrue("a lockout recorded for the normalized address applies to every variant");
    }

    [Fact]
    public async Task ResetFailedAttemptsAsync_EmailVariant_ClearsTheNormalizedKeys()
    {
        var (sut, cache) = CreateSut();
        cache.Seed(AttemptsKey, 6L);
        cache.Seed(LockoutKey, true);

        await sut.ResetFailedAttemptsAsync("User@Example.COM", null);

        cache.Values.Should().NotContainKey(AttemptsKey);
        cache.Values.Should().NotContainKey(LockoutKey);
    }

    [Fact]
    public async Task IncrementFailedAttemptsAsync_MalformedEmail_StillCollapsesVariantsOntoOneKey()
    {
        // A malformed address never matches a user, but it still increments a counter; the
        // trim-and-lowercase fallback keeps its variants on one key rather than one key each.
        var (sut, cache) = CreateSut();

        await sut.IncrementFailedAttemptsAsync("Not-An-Email", null);
        await sut.IncrementFailedAttemptsAsync("  not-an-email  ", null);

        cache.Values[$"login:attempts:{EmailIdentity.KeySegment("not-an-email")}"].Should().Be(2L);
        cache.Values[$"login:account-attempts:{EmailIdentity.KeySegment("not-an-email")}"].Should().Be(2L);
        cache.Values.Should().HaveCount(2, "one counter per scope, never one per spelling");
    }

    // ── Cache outage: fail open (CacheSettings: a cache outage never becomes an error) ──
    [Fact]
    public async Task CheckLockoutAsync_WhenTheCacheIsDown_ReturnsSuccess()
    {
        var sut = CreateOutageSut(out _);

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsSuccess.Should().BeTrue("an unreachable cache holds no lockout, so sign-in proceeds");
    }

    // STRIDE-S-003: the shipped cache answers a miss and drops a write on an outage, so a lockout kept
    // only there lapsed for the outage's length while the attempt counter kept counting locally.
    [Fact]
    public async Task ALockoutTrippedWhileTheCacheFailsSoft_StillRefusesTheNextSignIn()
    {
        var counters = new FakeCacheService();
        var sut = new LoginProtectionService(new SoftOutageCache(), counters, Options.Create(new LoginProtectionSettings { MaxFailedAttempts = 2 }));

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsFailure.Should().BeTrue("the lockout is recorded in the counter store, which counts locally through the outage");
        result.Errors.Single().Code.Should().Be("Auth.TooManyAttempts");
    }

    [Fact]
    public async Task ALockoutTrippedWhileTheCacheThrows_StillRefusesTheNextSignIn()
    {
        var counters = new FakeCacheService();
        var cache = new ThrowingCacheService(new InvalidOperationException("It was not possible to connect to the redis server(s)."));
        var sut = new LoginProtectionService(cache, counters, Options.Create(new LoginProtectionSettings { MaxFailedAttempts = 2 }));

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task AResetWhileTheCacheFailsSoft_LiftsTheCounterStoreLockout()
    {
        var counters = new FakeCacheService();
        var sut = new LoginProtectionService(new SoftOutageCache(), counters, Options.Create(new LoginProtectionSettings { MaxFailedAttempts = 2 }));
        await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        await sut.ResetFailedAttemptsAsync(TestEmail, null);
        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ALockout_LivesInTheCounterStoreForTheLockoutsLength()
    {
        var (sut, cache) = CreateSut(maxFailedAttempts: 1);

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        cache.Ttls[LockoutMarkerKey].Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task CheckRegistrationRateLimitAsync_WhenTheCacheIsDown_ReturnsSuccess()
    {
        var sut = CreateOutageSut(out _);

        Result result = await sut.CheckRegistrationRateLimitAsync(TestIp);

        result.IsSuccess.Should().BeTrue("an unreachable cache holds no registration count, so registration proceeds");
    }

    [Fact]
    public async Task IncrementFailedAttemptsAsync_WhenTheCacheIsDown_CompletesWithoutThrowing()
    {
        var sut = CreateOutageSut(out _);

        Func<Task> act = () => sut.IncrementFailedAttemptsAsync(TestEmail, null);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task ResetFailedAttemptsAsync_WhenTheCacheIsDown_CompletesWithoutThrowing()
    {
        var sut = CreateOutageSut(out _);

        Func<Task> act = () => sut.ResetFailedAttemptsAsync(TestEmail, null);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task IncrementRegistrationCountAsync_WhenTheCacheIsDown_CompletesWithoutThrowing()
    {
        var sut = CreateOutageSut(out _);

        Func<Task> act = () => sut.IncrementRegistrationCountAsync(TestIp);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task CheckLockoutAsync_WhenTheCacheIsDown_LogsAWarningWithoutTheEmail()
    {
        var sut = CreateOutageSut(out List<(LogLevel Level, string Message)> logged);

        await sut.CheckLockoutAsync(TestEmail, null);

        var entry = logged.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Message.Should().Contain(nameof(LoginProtectionService.CheckLockoutAsync));
        entry.Message.Should().NotContain(TestEmail, "the cache keys carry personal data and stay out of the log");
    }

    [Fact]
    public async Task CheckLockoutAsync_WhenTheStoreCancelsOnItsOwn_TreatsItAsAnOutage()
    {
        // A store-side timeout surfaces as OperationCanceledException with the caller's token live.
        var store = new ThrowingCacheService(new OperationCanceledException("store timeout"));
        var sut = new LoginProtectionService(store, store, Options.Create(new LoginProtectionSettings()));

        Result result = await sut.CheckLockoutAsync(TestEmail, null);

        result.IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(nameof(LoginProtectionService.CheckLockoutAsync))]
    [InlineData(nameof(LoginProtectionService.IncrementFailedAttemptsAsync))]
    [InlineData(nameof(LoginProtectionService.ResetFailedAttemptsAsync))]
    [InlineData(nameof(LoginProtectionService.CheckRegistrationRateLimitAsync))]
    [InlineData(nameof(LoginProtectionService.IncrementRegistrationCountAsync))]
    public async Task EveryMethod_WhenTheCallerCancels_StillThrowsOperationCanceled(string method)
    {
        var sut = CreateOutageSut(out _);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<Task> act = method switch
        {
            nameof(LoginProtectionService.CheckLockoutAsync) => () => sut.CheckLockoutAsync(TestEmail, null, cts.Token),
            nameof(LoginProtectionService.IncrementFailedAttemptsAsync) => () => sut.IncrementFailedAttemptsAsync(TestEmail, null, cts.Token),
            nameof(LoginProtectionService.ResetFailedAttemptsAsync) => () => sut.ResetFailedAttemptsAsync(TestEmail, null, cts.Token),
            nameof(LoginProtectionService.CheckRegistrationRateLimitAsync) => () => sut.CheckRegistrationRateLimitAsync(TestIp, cts.Token),
            _ => () => sut.IncrementRegistrationCountAsync(TestIp, cts.Token),
        };

        await act.Should().ThrowAsync<OperationCanceledException>("the caller's own cancellation is never swallowed");
    }

    // ── mmca.auth.lockout counter (security fix 2026-12-03, A4) ──
    [Fact]
    public async Task IncrementFailedAttemptsAsync_TheAttemptThatTripsTheLockout_CountsOneLockoutWithNoIdentifyingTag()
    {
        var (sut, cache) = CreateSut(maxFailedAttempts: 5);
        cache.Seed(AttemptsKey, 4L);
        using var recorder = new LockoutCounterRecorder();

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        var measurement = recorder.Measurements.Should().ContainSingle("an account entering lockout is one increment").Subject;
        measurement.Value.Should().Be(1);
        foreach (var tag in measurement.Tags)
        {
            (tag.Value ?? string.Empty).Should().NotContainEquivalentOf("user@example.com");
            (tag.Value ?? string.Empty).Should().NotContainEquivalentOf(EmailIdentity.KeySegment(TestEmail));
        }
    }

    [Fact]
    public async Task IncrementFailedAttemptsAsync_AFullFailureRun_CountsTheLockoutExactlyOnce()
    {
        var (sut, _) = CreateSut(maxFailedAttempts: 5);
        using var recorder = new LockoutCounterRecorder();

        for (int attempt = 0; attempt < 9; attempt++)
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, null);
        }

        recorder.Measurements.Should().ContainSingle("guesses past the threshold extend the lockout, they do not enter it again");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(3L)]
    [InlineData(5L)]
    [InlineData(12L)]
    public async Task IncrementFailedAttemptsAsync_AnyAttemptThatDoesNotEnterLockout_CountsNothing(long priorFailures)
    {
        var (sut, cache) = CreateSut(maxFailedAttempts: 5);
        if (priorFailures > 0)
        {
            cache.Seed(AttemptsKey, priorFailures);
        }

        using var recorder = new LockoutCounterRecorder();

        await sut.IncrementFailedAttemptsAsync(TestEmail, null);

        recorder.Measurements.Should().BeEmpty();
    }

    /// <summary>
    /// Listens to <c>mmca.auth.lockout</c> on the <c>MMCA.Common.Auth</c> meter, keeping only measurements
    /// recorded in the async flow of the test that created it (the meter is process-wide).
    /// </summary>
    private sealed class LockoutCounterRecorder : IDisposable
    {
        private static readonly AsyncLocal<LockoutCounterRecorder?> Current = new();

        private readonly System.Diagnostics.Metrics.MeterListener _listener = new();
        private readonly List<(long Value, List<KeyValuePair<string, string?>> Tags)> _measurements = [];
        private readonly Lock _gate = new();

        public LockoutCounterRecorder()
        {
            Current.Value = this;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "MMCA.Common.Auth" && instrument.Name == "mmca.auth.lockout")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                if (!ReferenceEquals(Current.Value, this))
                {
                    return;
                }

                var copied = new List<KeyValuePair<string, string?>>();
                foreach (var tag in tags)
                {
                    copied.Add(new KeyValuePair<string, string?>(tag.Key, tag.Value?.ToString()));
                }

                lock (_gate)
                {
                    _measurements.Add((value, copied));
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<(long Value, List<KeyValuePair<string, string?>> Tags)> Measurements
        {
            get
            {
                lock (_gate)
                {
                    return [.. _measurements];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    // ── Helpers ──
    private static string HashedIp(string ip) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ip)));

    private static LoginProtectionService CreateOutageSut(out List<(LogLevel Level, string Message)> logged)
    {
        var store = new ThrowingCacheService(new InvalidOperationException("It was not possible to connect to the redis server(s)."));
        return new(store, store, Options.Create(new LoginProtectionSettings()), CreateRecordingLogger(out logged));
    }

    private static ILogger<LoginProtectionService> CreateRecordingLogger(out List<(LogLevel Level, string Message)> logged)
    {
        var sink = new List<(LogLevel Level, string Message)>();
        logged = sink;
        var logger = new Mock<ILogger<LoginProtectionService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        logger
            .Setup(l => l.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(invocation =>
            {
                var formatter = (Delegate)invocation.Arguments[4]!;
                sink.Add((
                    (LogLevel)invocation.Arguments[0]!,
                    (string)formatter.DynamicInvoke(invocation.Arguments[2], invocation.Arguments[3])!));
            }));

        return logger.Object;
    }

    private static (LoginProtectionService Sut, FakeCacheService Cache) CreateSut(
        int maxFailedAttempts = 5,
        int maxLockoutSeconds = 300,
        int failedAttemptWindowMinutes = 30,
        int maxRegistrationsPerIpPerHour = 10,
        int registrationRateLimitWindowMinutes = 60,
        TimeProvider? timeProvider = null)
    {
        var cache = new FakeCacheService();
        var settings = new LoginProtectionSettings
        {
            MaxFailedAttempts = maxFailedAttempts,
            MaxLockoutSeconds = maxLockoutSeconds,
            FailedAttemptWindowMinutes = failedAttemptWindowMinutes,
            MaxRegistrationsPerIpPerHour = maxRegistrationsPerIpPerHour,
            RegistrationRateLimitWindowMinutes = registrationRateLimitWindowMinutes,
        };
        var sut = new LoginProtectionService(cache, cache, Options.Create(settings), timeProvider: timeProvider);

        return (sut, cache);
    }

    /// <summary>
    /// In-memory <see cref="ICacheService"/> and <see cref="ICounterStore"/> over one table, recording
    /// every value and TTL written. A counter's TTL is set only by the increment that creates it, the
    /// fixed-window contract <see cref="ICounterStore"/> documents.
    /// </summary>
    private sealed class FakeCacheService : ICacheService, ICounterStore
    {
        public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, TimeSpan?> Ttls { get; } = new(StringComparer.Ordinal);

        public void Seed(string key, object? value, TimeSpan? ttl = null)
        {
            Values[key] = value;
            if (ttl is not null)
                Ttls[key] = ttl;
        }

        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Values.TryGetValue(key, out object? value) ? (T?)value : default);

        public Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Values.TryGetValue(key, out object? value) ? (true, (T?)value) : (false, default));

        public Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default) =>
            GetAsync<T>(key, cancellationToken);

        public async Task<T> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan? expiration = null,
            CancellationToken cancellationToken = default)
        {
            if (Values.TryGetValue(key, out object? cached))
                return (T)cached!;

            var created = await factory(cancellationToken);
            await SetAsync(key, created, expiration, cancellationToken);
            return created;
        }

        public Task<long> IncrementAsync(string key, TimeSpan window, CancellationToken cancellationToken = default)
        {
            if (Values.TryGetValue(key, out object? current))
            {
                Values[key] = (long)current! + 1;
            }
            else
            {
                Values[key] = 1L;
                Ttls[key] = window;
            }

            return Task.FromResult((long)Values[key]!);
        }

        public Task<long> GetAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Values.TryGetValue(key, out object? value) ? (long)value! : 0L);

        public Task ResetAsync(string key, CancellationToken cancellationToken = default) =>
            RemoveAsync(key, cancellationToken);

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default)
        {
            Values[key] = value;
            Ttls[key] = expiration;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            Values.Remove(key);
            Ttls.Remove(key);
            return Task.CompletedTask;
        }

        public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            foreach (string key in Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                Values.Remove(key);
                Ttls.Remove(key);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// An <see cref="ICacheService"/> over an unreachable Redis, the way the shipped two-level cache
    /// behaves: every read answers a miss and every write is dropped, with no exception.
    /// </summary>
    private sealed class SoftOutageCache : ICacheService
    {
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) => Task.FromResult<T?>(default);

        public Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default) => Task.FromResult<T?>(default);

        public Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<(bool Found, T? Value)>((false, default));

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<T> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan? expiration = null,
            CancellationToken cancellationToken = default) => factory(cancellationToken);
    }

    /// <summary>
    /// An <see cref="ICacheService"/> and <see cref="ICounterStore"/> whose every member fails the way
    /// an unreachable store does, after first honoring the caller's token exactly as a real store
    /// would. The shipped Redis counter store never throws on a fault (it counts locally), but the
    /// service must still fail open over an implementation that does.
    /// </summary>
    private sealed class ThrowingCacheService(Exception fault) : ICacheService, ICounterStore
    {
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) => Fail<T?>(cancellationToken);

        public Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default) => Fail<T?>(cancellationToken);

        public Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Fail<(bool Found, T? Value)>(cancellationToken);

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default) =>
            Fail<bool>(cancellationToken);

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => Fail<bool>(cancellationToken);

        public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Fail<bool>(cancellationToken);

        public Task<T> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan? expiration = null,
            CancellationToken cancellationToken = default) => Fail<T>(cancellationToken);

        public Task<long> IncrementAsync(string key, TimeSpan window, CancellationToken cancellationToken = default) =>
            Fail<long>(cancellationToken);

        public Task<long> GetAsync(string key, CancellationToken cancellationToken = default) => Fail<long>(cancellationToken);

        public Task ResetAsync(string key, CancellationToken cancellationToken = default) => Fail<bool>(cancellationToken);

        private Task<TResult> Fail<TResult>(CancellationToken cancellationToken) =>
            cancellationToken.IsCancellationRequested
                ? Task.FromCanceled<TResult>(cancellationToken)
                : Task.FromException<TResult>(fault);
    }
}
