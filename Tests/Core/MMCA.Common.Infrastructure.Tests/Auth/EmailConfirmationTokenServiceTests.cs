using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Auth;

/// <summary>
/// Verifies the email-confirmation token lifecycle: single use, the wrong-token attempt cap, the
/// per-address request throttle, the address normalization that keeps casing variants on one record,
/// the hash-at-rest guarantee, and the key separation that keeps a confirmation link from clobbering
/// an outstanding password-reset link.
/// </summary>
public sealed class EmailConfirmationTokenServiceTests
{
    private const string TestEmail = "user@example.com";
    private const UserIdentifierType TestUserId = 42;

    private static readonly string TokenKey = $"emailconfirm:token:{EmailIdentity.KeySegment(TestEmail)}";
    private static readonly string RequestKey = $"emailconfirm:req:{EmailIdentity.KeySegment(TestEmail)}";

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
            e.Code == EmailConfirmationErrors.InvalidTokenCode && e.Type == ErrorType.Unauthorized);
        cache.Values.Should().NotContainKey(TokenKey);
        cache.Values.Should().NotContainKey(RequestKey, "a successful confirmation clears the request counter too");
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
        result.Errors.Should().ContainSingle(e => e.Code == EmailConfirmationErrors.InvalidTokenCode);
    }

    // ── Expiry ──
    [Fact]
    public async Task IssueAsync_StoresTheRecordWithTheConfiguredLifetimeAsItsTtl()
    {
        var (sut, cache) = CreateSut(tokenLifetimeMinutes: 1440);

        await sut.IssueAsync(TestEmail, TestUserId);

        cache.Ttls[TokenKey].Should().Be(TimeSpan.FromMinutes(1440));
    }

    [Fact]
    public async Task ValidateAndConsumeAsync_AfterTheRecordExpired_Fails()
    {
        // Expiry is enforced by the cache TTL, so an expired token is modelled the way the cache
        // presents it: the record is simply gone.
        var (sut, cache) = CreateSut();
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);
        cache.Values.Remove(TokenKey);

        Result<UserIdentifierType> result = await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == EmailConfirmationErrors.InvalidTokenCode);
    }

    // ── Attempt cap and throttle ──
    [Fact]
    public async Task ValidateAndConsumeAsync_AfterTheAttemptCap_DiscardsTheRecord()
    {
        var (sut, cache) = CreateSut(maxValidationAttempts: 3);
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            (await sut.ValidateAndConsumeAsync(TestEmail, "wrong")).IsFailure.Should().BeTrue();
        }

        cache.Values.Should().NotContainKey(TokenKey);
        (await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!)).IsFailure.Should()
            .BeTrue("the record is gone, so even the right token no longer redeems");
    }

    [Fact]
    public async Task ValidateAndConsumeAsync_WithAWrongToken_DoesNotExtendTheRemainingLifetime()
    {
        var (sut, cache) = CreateSut(tokenLifetimeMinutes: 60, maxValidationAttempts: 5);
        await sut.IssueAsync(TestEmail, TestUserId);

        await sut.ValidateAndConsumeAsync(TestEmail, "wrong");

        // The rewrite carries the REMAINING lifetime. Measured in whole seconds it can land exactly on
        // the original value when no second has elapsed yet, so the invariant is that it never grows.
        cache.Ttls[TokenKey].Should().BeLessThanOrEqualTo(
            TimeSpan.FromMinutes(60),
            "a wrong guess must not be able to extend how long the token stays redeemable");
    }

    [Fact]
    public async Task IssueAsync_PastTheRequestThrottle_Fails()
    {
        var (sut, _) = CreateSut(maxRequestsPerEmail: 2);

        (await sut.IssueAsync(TestEmail, TestUserId)).IsSuccess.Should().BeTrue();
        (await sut.IssueAsync(TestEmail, TestUserId)).IsSuccess.Should().BeTrue();
        Result<string> third = await sut.IssueAsync(TestEmail, TestUserId);

        third.IsFailure.Should().BeTrue();
        third.Errors.Should().ContainSingle(e =>
            e.Code == "Authentication.ConfirmationThrottled" && e.Type == ErrorType.TooManyRequests
            && e.RetryAfter == TimeSpan.FromMinutes(60));
    }

    // ── Normalization, hashing and key separation ──
    [Fact]
    public async Task ValidateAndConsumeAsync_MatchesACasingVariantOfTheSameAddress()
    {
        var (sut, _) = CreateSut();
        Result<string> issued = await sut.IssueAsync("User@Example.COM", TestUserId);

        Result<UserIdentifierType> result = await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!);

        result.IsSuccess.Should().BeTrue("one address must not have two independent records");
    }

    [Fact]
    public async Task IssueAsync_StoresOnlyTheHashOfTheToken()
    {
        var (sut, cache) = CreateSut();
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);
        var entry = (EmailConfirmationEntry)cache.Values[TokenKey]!;

        entry.TokenHashBase64.Should().NotBe(issued.Value);
        entry.TokenHashBase64.Should().Be(
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(issued.Value!))),
            "a cache dump must not hand out working confirmation links");
    }

    [Fact]
    public async Task IssueAsync_UsesKeysThatCannotCollideWithThePasswordResetRecord()
    {
        // Sharing a key would make sending a confirmation link silently invalidate an outstanding
        // password-reset link for the same address.
        var (sut, cache) = CreateSut();

        await sut.IssueAsync(TestEmail, TestUserId);

        cache.Values.Keys.Should().AllSatisfy(key => key.Should().StartWith("emailconfirm:"));
    }

    [Fact]
    public async Task CachedEntry_RoundTripsThroughSystemTextJson()
    {
        // The distributed cache serializes with System.Text.Json, so a record that cannot round-trip
        // would work against an in-memory cache and fail against Redis.
        var (sut, cache) = CreateSut();
        await sut.IssueAsync(TestEmail, TestUserId);
        var entry = (EmailConfirmationEntry)cache.Values[TokenKey]!;

        var roundTripped = JsonSerializer.Deserialize<EmailConfirmationEntry>(JsonSerializer.Serialize(entry));

        roundTripped.Should().Be(entry);
    }

    // ── Single-use read: the shared store, never a process-local copy ──
    [Fact]
    public async Task ValidateAndConsumeAsync_ReadsTheTokenRecordFromTheSharedStore_NeverThroughGetAsync()
    {
        // GetAsync may answer from a replica's in-process copy of a token another replica already
        // consumed; a single-use record must be read from the shared store.
        const string token = "issued-token";
        var entry = new EmailConfirmationEntry(
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
            TestUserId,
            FailedAttempts: 0,
            DateTimeOffset.UtcNow.AddMinutes(60).ToUnixTimeSeconds());
        var cache = new Mock<ICacheService>();
        cache
            .Setup(c => c.GetFromSharedStoreAsync<EmailConfirmationEntry>(TokenKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entry);
        var settings = new EmailConfirmationSettings { ConfirmationUrl = "https://app.example.com/confirm-email" };
        var sut = new EmailConfirmationTokenService(cache.Object, new InMemoryCounterStore(), Options.Create(settings), TimeProvider.System);

        Result<UserIdentifierType> result = await sut.ValidateAndConsumeAsync(TestEmail, token);

        cache.Verify(
            c => c.GetAsync<EmailConfirmationEntry>(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        result.IsSuccess.Should().BeTrue("the record read from the shared store redeems the token");
    }

    // ── Injected clock ──
    [Fact]
    public async Task IssueAsync_StampsTheRecordExpiryFromTheInjectedClock()
    {
        var fixedNow = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var (sut, cache) = CreateSut(tokenLifetimeMinutes: 1440, timeProvider: new FakeTimeProvider(fixedNow));

        await sut.IssueAsync(TestEmail, TestUserId);

        var entry = (EmailConfirmationEntry)cache.Values[TokenKey]!;
        entry.ExpiresAtUnixSeconds.Should().Be(
            fixedNow.AddMinutes(1440).ToUnixTimeSeconds(),
            "the expiry is the injected clock's instant plus the configured lifetime");
    }

    // ── Non-consuming check (security fix 2026-12-03, A1) ──
    // The confirm handler checks the token first and spends it only once the request will complete,
    // so a request refused for want of a password proof leaves the link redeemable.
    [Fact]
    public async Task ValidateAsync_ResolvesTheAccount_WithoutSpendingTheToken()
    {
        var (sut, cache) = CreateSut();
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);

        Result<UserIdentifierType> checkedOnce = await sut.ValidateAsync(TestEmail, issued.Value!);
        Result<UserIdentifierType> checkedTwice = await sut.ValidateAsync(TestEmail, issued.Value!);

        checkedOnce.IsSuccess.Should().BeTrue();
        checkedOnce.Value.Should().Be(TestUserId);
        checkedTwice.IsSuccess.Should().BeTrue("a check alone never spends the token");
        cache.Values.Should().ContainKey(TokenKey);
        (await sut.ValidateAndConsumeAsync(TestEmail, issued.Value!)).IsSuccess.Should()
            .BeTrue("the token is still redeemable after any number of checks");
    }

    [Fact]
    public async Task ValidateAsync_WithAWrongToken_CountsAgainstTheAttemptCap()
    {
        var (sut, _) = CreateSut(maxValidationAttempts: 3);
        Result<string> issued = await sut.IssueAsync(TestEmail, TestUserId);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            (await sut.ValidateAsync(TestEmail, "wrong")).IsFailure.Should().BeTrue();
        }

        (await sut.ValidateAsync(TestEmail, issued.Value!)).IsFailure.Should()
            .BeTrue("a non-consuming check must not open an unlimited guessing window");
    }

    // ── Helpers ──
    private static (EmailConfirmationTokenService Sut, FakeConfirmationCacheService Cache) CreateSut(
        int tokenLifetimeMinutes = 1440,
        int maxValidationAttempts = 5,
        int maxRequestsPerEmail = 100,
        int requestWindowMinutes = 60,
        TimeProvider? timeProvider = null)
    {
        var cache = new FakeConfirmationCacheService();
        var settings = new EmailConfirmationSettings
        {
            ConfirmationUrl = "https://app.example.com/confirm-email",
            TokenLifetimeMinutes = tokenLifetimeMinutes,
            MaxValidationAttempts = maxValidationAttempts,
            MaxRequestsPerEmail = maxRequestsPerEmail,
            RequestWindowMinutes = requestWindowMinutes,
        };

        return (new EmailConfirmationTokenService(cache, cache, Options.Create(settings), timeProvider ?? TimeProvider.System), cache);
    }

    /// <summary>In-memory <see cref="ICacheService"/> recording every value and TTL written.</summary>
    private sealed class FakeConfirmationCacheService : ICacheService, ICounterStore
    {
        public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, TimeSpan?> Ttls { get; } = new(StringComparer.Ordinal);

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
}
