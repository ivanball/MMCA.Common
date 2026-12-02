using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Infrastructure.Concurrency;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Auth;

/// <summary>
/// Verifies the forgot-password token lifecycle: single use, the wrong-token attempt cap, the
/// per-email request throttle, the address normalization that keeps casing variants on one record,
/// and the hash-at-rest guarantee.
/// </summary>
public sealed class PasswordResetTokenServiceTests
{
    private const string TestEmail = "user@example.com";
    private const UserIdentifierType TestUserId = 42;

    private static readonly string TokenKey = $"pwdreset:token:{EmailIdentity.KeySegment(TestEmail)}";
    private static readonly string RequestKey = $"pwdreset:req:{EmailIdentity.KeySegment(TestEmail)}";

    // ── Issue and consume ──
    [Fact]
    public async Task IssueAsync_ThenValidateAndConsumeAsync_ResolvesTheAccountExactlyOnce()
    {
        var (sut, cache) = CreateSut();
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);

        issued.IsSuccess.Should().BeTrue();
        Result<UserIdentifierType> first = await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);
        Result<UserIdentifierType> second = await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);

        first.IsSuccess.Should().BeTrue();
        first.Value.Should().Be(TestUserId);
        second.IsFailure.Should().BeTrue("a consumed token must never redeem twice");
        second.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.InvalidResetToken" && e.Type == ErrorType.Unauthorized);
        cache.Values.Should().NotContainKey(TokenKey);
        cache.Values.Should().NotContainKey(RequestKey, "a successful reset clears the request counter too");
    }

    [Fact]
    public async Task ValidateAndConsumeAsync_TwoConcurrentRedemptions_OnlyOneSucceeds()
    {
        // L91: both callers read the record before either removes it unless the redeem is serialized.
        var (sut, cache) = CreateSut();
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);
        cache.GateTokenReads(TokenKey);

        Task<Result<UserIdentifierType>> first = sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);
        await cache.FirstGatedReadPending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<Result<UserIdentifierType>> second = sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);

        // Give the second call the chance to reach the read too. Serialized, it never does (it waits
        // on the lock), so the short timeout is the expected path for the fixed code.
        await cache.SecondGatedReadPending.Task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        cache.ReleaseTokenReads();
        Result<UserIdentifierType>[] results = await Task.WhenAll(first, second);

        results.Count(r => r.IsSuccess).Should().Be(1, "a token redeems exactly once, even under concurrency");
        results.Should().ContainSingle(r => r.IsFailure && r.Errors.Any(e => e.Code == "Auth.InvalidResetToken"));
    }

    [Fact]
    public async Task IssueAsync_Twice_LeavesOnlyTheNewestTokenRedeemable()
    {
        var (sut, _) = CreateSut();
        Result<string> older = await sut.IssueAsync(TestEmail, TestUserId);
        Result<string> newer = await sut.IssueAsync(TestEmail, TestUserId);

        Result<UserIdentifierType> withOlder = await sut.ValidateAndConsumeAsync(TestEmail, older.Value!);
        Result<UserIdentifierType> withNewer = await sut.ValidateAndConsumeAsync(TestEmail, newer.Value!);

        withOlder.IsFailure.Should().BeTrue("issuing overwrites the record, so the previous link stops working");
        withNewer.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateAndConsumeAsync_WithNoOutstandingToken_Fails()
    {
        var (sut, _) = CreateSut();

        Result<UserIdentifierType> result = await sut.ValidateAndConsumeAsync(TestEmail, "anything");

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidResetToken");
    }

    [Fact]
    public async Task IssueAsync_WritesTheTokenLifetimeAsTheRecordTtl()
    {
        var (sut, cache) = CreateSut(tokenLifetimeMinutes: 15);

        await sut.IssueAsync(TestEmail, TestUserId);

        cache.Ttls[TokenKey].Should().Be(TimeSpan.FromMinutes(15));
    }

    // ── Attempt cap ──
    [Fact]
    public async Task ValidateAndConsumeAsync_BelowTheAttemptCap_LeavesTheRecordRedeemable()
    {
        var (sut, _) = CreateSut(maxValidationAttempts: 3);
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);

        await sut.ValidateAndConsumeAsync(TestEmail, "wrong-1");
        await sut.ValidateAndConsumeAsync(TestEmail, "wrong-2");

        Result<UserIdentifierType> result = await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateAndConsumeAsync_AtTheAttemptCap_WipesTheRecord()
    {
        var (sut, cache) = CreateSut(maxValidationAttempts: 3);
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);

        for (int i = 0; i < 3; i++)
        {
            await sut.ValidateAndConsumeAsync(TestEmail, "wrong");
        }

        cache.Values.Should().NotContainKey(TokenKey);
        Result<UserIdentifierType> result = await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);
        result.IsFailure.Should().BeTrue("the capped-out record is gone, so even the real token has to be re-requested");
    }

    [Fact]
    public async Task ValidateAndConsumeAsync_WrongToken_DoesNotExtendTheRecordLifetime()
    {
        var (sut, cache) = CreateSut(tokenLifetimeMinutes: 30, maxValidationAttempts: 5);
        await sut.IssueAsync(TestEmail, TestUserId);

        await sut.ValidateAndConsumeAsync(TestEmail, "wrong");

        cache.Ttls[TokenKey]!.Value.Should().BeLessThanOrEqualTo(
            TimeSpan.FromMinutes(30),
            "a wrong guess must not buy the token a fresh lifetime");
    }

    // ── Per-email request throttle ──
    [Fact]
    public async Task IssueAsync_BeyondTheRequestLimit_FailsAsThrottled()
    {
        var (sut, _) = CreateSut(maxRequestsPerEmail: 3);

        for (int i = 0; i < 3; i++)
        {
            (await sut.IssueAsync(TestEmail, TestUserId)).IsSuccess.Should().BeTrue();
        }

        Result<string> throttled = await sut.IssueAsync(TestEmail, TestUserId);

        throttled.IsFailure.Should().BeTrue();
        throttled.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.ResetThrottled" && e.Type == ErrorType.TooManyRequests
            && e.RetryAfter == TimeSpan.FromMinutes(60));
    }

    [Fact]
    public async Task IssueAsync_WritesTheRequestWindowAsTheCounterTtl()
    {
        var (sut, cache) = CreateSut(requestWindowMinutes: 45);

        await sut.IssueAsync(TestEmail, TestUserId);

        cache.Ttls[RequestKey].Should().Be(TimeSpan.FromMinutes(45));
    }

    // ── Address normalization ──
    [Theory]
    [InlineData("User@Example.com")]
    [InlineData("USER@EXAMPLE.COM")]
    [InlineData("  user@example.com  ")]
    public async Task IssueAsync_EmailVariants_ShareOneRecordAndOneCounter(string variant)
    {
        var (sut, cache) = CreateSut();

        Result<string> issued = await sut.IssueAsync(variant, TestUserId);

        cache.Values.Should().HaveCount(2, "one token record and one request counter, both on the normalized key");
        cache.Values.Should().ContainKey(TokenKey);
        cache.Values.Should().ContainKey(RequestKey);
        (await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!)).IsSuccess.Should().BeTrue(
            "a token issued for a variant redeems against the normalized address");
    }

    // ── Hash at rest ──
    [Fact]
    public async Task IssueAsync_StoresOnlyTheTokenHash()
    {
        var (sut, cache) = CreateSut();

        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);

        var entry = (PasswordResetEntry)cache.Values[TokenKey]!;
        entry.TokenHashBase64.Should().NotBe(issued.Value);
        entry.TokenHashBase64.Should().Be(
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(issued.Value!))),
            "a cache dump must not hand out working reset links");
        entry.UserId.Should().Be(TestUserId);
        entry.FailedAttempts.Should().Be(0);
    }

    [Fact]
    public async Task CachedEntry_RoundTripsThroughJson()
    {
        // The distributed cache serializes with System.Text.Json, so a record that cannot round-trip
        // would work against an in-memory cache and fail against Redis.
        var (sut, cache) = CreateSut();
        await sut.IssueAsync(TestEmail, TestUserId);
        var entry = (PasswordResetEntry)cache.Values[TokenKey]!;

        var roundTripped = JsonSerializer.Deserialize<PasswordResetEntry>(JsonSerializer.Serialize(entry));

        roundTripped.Should().Be(entry);
    }

    // ── Single-use read: the shared store, never a process-local copy ──
    [Fact]
    public async Task ValidateAndConsumeAsync_ReadsTheTokenRecordFromTheSharedStore_NeverThroughGetAsync()
    {
        // GetAsync may answer from a replica's in-process copy of a token another replica already
        // consumed; a single-use record must be read from the shared store.
        const string token = "issued-token";
        var entry = new PasswordResetEntry(
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
            TestUserId,
            FailedAttempts: 0,
            DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds());
        var cache = new Mock<ICacheService>();
        cache
            .Setup(c => c.GetFromSharedStoreAsync<PasswordResetEntry>(TokenKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entry);
        var settings = new PasswordResetSettings { ResetUrl = "https://app.example.com/reset-password" };
        var sut = new PasswordResetTokenService(
            cache.Object,
            new InMemoryCounterStore(),
            Options.Create(settings),
            new InProcessDistributedLock(NullLogger<InProcessDistributedLock>.Instance),
            TimeProvider.System);

        Result<UserIdentifierType> result = await sut.ValidateAndConsumeAsync(TestEmail, token);

        cache.Verify(
            c => c.GetAsync<PasswordResetEntry>(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        result.IsSuccess.Should().BeTrue("the record read from the shared store redeems the token");
    }

    // ── Injected clock ──
    [Fact]
    public async Task IssueAsync_StampsTheRecordExpiryFromTheInjectedClock()
    {
        var fixedNow = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var (sut, cache) = CreateSut(tokenLifetimeMinutes: 30, timeProvider: new FakeTimeProvider(fixedNow));

        await sut.IssueAsync(TestEmail, TestUserId);

        var entry = (PasswordResetEntry)cache.Values[TokenKey]!;
        entry.ExpiresAtUnixSeconds.Should().Be(
            fixedNow.AddMinutes(30).ToUnixTimeSeconds(),
            "the expiry is the injected clock's instant plus the configured lifetime");
    }

    // ── Helpers ──
    private static (PasswordResetTokenService Sut, FakeCacheService Cache) CreateSut(
        int tokenLifetimeMinutes = 30,
        int maxValidationAttempts = 5,
        int maxRequestsPerEmail = 100,
        int requestWindowMinutes = 60,
        TimeProvider? timeProvider = null)
    {
        var cache = new FakeCacheService();
        var settings = new PasswordResetSettings
        {
            ResetUrl = "https://app.example.com/reset-password",
            TokenLifetimeMinutes = tokenLifetimeMinutes,
            MaxValidationAttempts = maxValidationAttempts,
            MaxRequestsPerEmail = maxRequestsPerEmail,
            RequestWindowMinutes = requestWindowMinutes,
        };

        var distributedLock = new InProcessDistributedLock(NullLogger<InProcessDistributedLock>.Instance);
        return (new PasswordResetTokenService(cache, cache, Options.Create(settings), distributedLock, timeProvider ?? TimeProvider.System), cache);
    }

    /// <summary>In-memory <see cref="ICacheService"/> recording every value and TTL written.</summary>
    private sealed class FakeCacheService : ICacheService, ICounterStore
    {
        private readonly Lock _sync = new();
        private TaskCompletionSource? _readGate;
        private string? _gatedKey;
        private int _gatedReads;

        public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, TimeSpan?> Ttls { get; } = new(StringComparer.Ordinal);

        /// <summary>Completes when the first gated read is parked at the gate.</summary>
        public TaskCompletionSource FirstGatedReadPending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when a second gated read is parked at the gate.</summary>
        public TaskCompletionSource SecondGatedReadPending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Parks every read of <paramref name="key"/> until <see cref="ReleaseTokenReads"/>.</summary>
        public void GateTokenReads(string key)
        {
            _gatedKey = key;
            _readGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseTokenReads() => _readGate?.TrySetResult();

        public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            if (_readGate is { } gate && string.Equals(key, _gatedKey, StringComparison.Ordinal) && !gate.Task.IsCompleted)
            {
                int parked = Interlocked.Increment(ref _gatedReads);
                (parked == 1 ? FirstGatedReadPending : SecondGatedReadPending).TrySetResult();
                await gate.Task.ConfigureAwait(false);
            }

            lock (_sync)
            {
                return Values.TryGetValue(key, out object? value) ? (T?)value : default;
            }
        }

        public Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                return Task.FromResult(Values.TryGetValue(key, out object? value) ? (true, (T?)value) : (false, default));
            }
        }

        public Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default) =>
            GetAsync<T>(key, cancellationToken);

        public async Task<T> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan? expiration = null,
            CancellationToken cancellationToken = default)
        {
            var (found, cached) = await TryGetAsync<T>(key, cancellationToken);
            if (found)
                return cached!;

            var created = await factory(cancellationToken);
            await SetAsync(key, created, expiration, cancellationToken);
            return created;
        }

        // ICounterStore over the same table: a fixed window, so only the creating increment sets the TTL.
        public Task<long> IncrementAsync(string key, TimeSpan window, CancellationToken cancellationToken = default)
        {
            lock (_sync)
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
        }

        public Task<long> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                return Task.FromResult(Values.TryGetValue(key, out object? value) ? (long)value! : 0L);
            }
        }

        public Task ResetAsync(string key, CancellationToken cancellationToken = default) =>
            RemoveAsync(key, cancellationToken);

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                Values[key] = value;
                Ttls[key] = expiration;
            }

            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                Values.Remove(key);
                Ttls.Remove(key);
            }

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
}
