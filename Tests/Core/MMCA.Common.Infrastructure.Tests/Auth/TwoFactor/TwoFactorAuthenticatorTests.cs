using System.Globalization;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Auth.TwoFactor;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Auth.TwoFactor;

/// <summary>
/// Verifies the sign-in second-factor challenge: an account with no active factor passes straight
/// through, an enrolled account with no code is told to supply one, a live code verifies, and a
/// recovery code verifies exactly once because the challenge spends it.
/// </summary>
public sealed class TwoFactorAuthenticatorTests
{
    private const UserIdentifierType TestUserId = 7;

    [Fact]
    public async Task ChallengeAsync_ForAnAccountWithNoSecondFactor_IsNotEnrolled()
    {
        var (sut, store, _) = CreateSut(enabled: false);

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, code: null);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(TwoFactorOutcome.NotEnrolled);
        store.ConsumedHashes.Should().BeEmpty();
    }

    [Fact]
    public async Task ChallengeAsync_ForAnUnknownAccount_IsNotEnrolled()
    {
        // The caller has already decided the account exists; a row that vanished in between is not
        // this method's place to turn into a different error.
        var (sut, _, _) = CreateSut(enabled: true, stateExists: false);

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, code: null);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(TwoFactorOutcome.NotEnrolled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ChallengeAsync_WithNoCodeOnAnEnrolledAccount_AsksForOne(string? code)
    {
        var (sut, _, _) = CreateSut(enabled: true);

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, code);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == TwoFactorErrors.TwoFactorRequiredCode && e.Type == ErrorType.Unauthorized);
    }

    [Fact]
    public async Task ChallengeAsync_WithTheLiveTimeBasedCode_VerifiesWithoutSpendingARecoveryCode()
    {
        var (sut, store, secret) = CreateSut(enabled: true);

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, CodeAt(secret));

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(TwoFactorOutcome.VerifiedTotp);
        store.ConsumedHashes.Should().BeEmpty();
    }

    [Fact]
    public async Task ChallengeAsync_ReplayingAnAcceptedTimeBasedCode_IsRefused()
    {
        // L56: the matched time step is remembered, so the same code cannot sign in twice inside its window.
        var (sut, _, secret) = CreateSut(enabled: true);
        string code = CodeAt(secret);

        Result<TwoFactorOutcome> first = await sut.ChallengeAsync(TestUserId, code);
        Result<TwoFactorOutcome> second = await sut.ChallengeAsync(TestUserId, code);

        first.IsSuccess.Should().BeTrue();
        first.Value.Should().Be(TwoFactorOutcome.VerifiedTotp);
        second.IsFailure.Should().BeTrue("a time-based code is accepted once");
        second.Errors.Should().ContainSingle(e => e.Code == TwoFactorErrors.TwoFactorInvalidCode);
    }

    [Fact]
    public async Task ChallengeAsync_WithAWrongCode_Fails()
    {
        var (sut, store, _) = CreateSut(enabled: true);

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, "000000");

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == TwoFactorErrors.TwoFactorInvalidCode);
        store.ConsumedHashes.Should().BeEmpty();
    }

    [Fact]
    public async Task ChallengeAsync_WithARecoveryCode_VerifiesAndSpendsIt()
    {
        var (sut, store, _) = CreateSut(enabled: true, recoveryCodeCount: 3);
        string code = store.PlaintextRecoveryCodes[1];

        Result<TwoFactorOutcome> first = await sut.ChallengeAsync(TestUserId, code);
        Result<TwoFactorOutcome> second = await sut.ChallengeAsync(TestUserId, code);

        first.IsSuccess.Should().BeTrue();
        first.Value.Should().Be(TwoFactorOutcome.VerifiedRecoveryCode);
        store.ConsumedHashes.Should().ContainSingle();
        second.IsFailure.Should().BeTrue("a recovery code is single use");
        second.Errors.Should().ContainSingle(e => e.Code == TwoFactorErrors.TwoFactorInvalidCode);
    }

    [Fact]
    public async Task ChallengeAsync_WhenSpendingTheRecoveryCodeFails_DoesNotLetTheSignInThrough()
    {
        // Letting it through would hand out a sign-in on a code that is still live.
        var (sut, store, _) = CreateSut(enabled: true, recoveryCodeCount: 2);
        store.ConsumeFailure = Error.Validation("Test.SaveFailed", "The store could not persist the redemption.");

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, store.PlaintextRecoveryCodes[0]);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Test.SaveFailed");
    }

    [Fact]
    public async Task ChallengeAsync_ReadsTheLastAcceptedStepFromTheSharedStore_NeverThroughGetAsync()
    {
        // The last-step record is what makes a time-based code single use. Read through GetAsync it
        // can come from a replica's in-process copy that predates an acceptance on another replica,
        // and the replayed code would be accepted there.
        var cache = new Mock<ICacheService>();
        cache
            .Setup(c => c.GetFromSharedStoreAsync<long?>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);
        var (sut, _, secret) = CreateSut(enabled: true, cache: cache.Object);
        string lastStepKey = string.Create(CultureInfo.InvariantCulture, $"twofactor:laststep:{TestUserId}");

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, CodeAt(secret));

        cache.Verify(
            c => c.GetAsync<long?>(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        cache.Verify(
            c => c.GetFromSharedStoreAsync<long?>(lastStepKey, It.IsAny<CancellationToken>()),
            Times.Once);
        result.IsSuccess.Should().BeTrue();
    }

    // ── Enrollment confirm (M228) ──
    [Fact]
    public async Task VerifyEnrollmentCodeAsync_AcceptsALiveCodeOnce()
    {
        var (sut, store, secret) = CreateSut(enabled: false);
        string code = CodeAt(secret);

        bool first = await sut.VerifyEnrollmentCodeAsync(TestUserId, store.StoredSecret!, code);
        bool second = await sut.VerifyEnrollmentCodeAsync(TestUserId, store.StoredSecret!, code);

        first.Should().BeTrue();
        second.Should().BeFalse("the confirm step is under the same single-use time-step guard as the challenge");
    }

    [Fact]
    public async Task VerifyEnrollmentCodeAsync_WithAWrongCode_IsFalse()
    {
        var (sut, store, _) = CreateSut(enabled: false);

        bool verified = await sut.VerifyEnrollmentCodeAsync(TestUserId, store.StoredSecret!, "000000");

        verified.Should().BeFalse();
    }

    [Fact]
    public async Task VerifyEnrollmentCodeAsync_TheConfirmingCodeCannotBeReplayedAtTheFirstChallenge()
    {
        var (sut, store, secret) = CreateSut(enabled: false);
        string code = CodeAt(secret);

        string storedSecret = store.StoredSecret!;
        bool confirmed = await sut.VerifyEnrollmentCodeAsync(TestUserId, storedSecret, code);
        store.Seed(enabled: true, storedSecret, recoveryCodes: null);
        Result<TwoFactorOutcome> replayed = await sut.ChallengeAsync(TestUserId, code);

        confirmed.Should().BeTrue();
        replayed.IsFailure.Should().BeTrue();
        replayed.Errors.Should().ContainSingle(e => e.Code == TwoFactorErrors.TwoFactorInvalidCode);
    }

    // -- Concurrent submissions (L235) --
    [Fact]
    public async Task ChallengeAsync_WhenTheStepLockIsContended_RefusesAValidCodeAndWritesNothing()
    {
        // The read, compare and write of the last step are one critical section; a submission that
        // cannot take the lock is answered as invalid, never as a second success.
        var cache = new Mock<ICacheService>();
        cache
            .Setup(c => c.GetFromSharedStoreAsync<long?>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);
        var distributedLock = new Mock<IDistributedLock>();
        distributedLock
            .Setup(l => l.TryAcquireAsync(StepLockKey, It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IAsyncDisposable?)null);
        var (sut, _, secret) = CreateSut(enabled: true, cache: cache.Object, distributedLock: distributedLock.Object);

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, CodeAt(secret));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == TwoFactorErrors.TwoFactorInvalidCode);
        cache.Verify(
            c => c.SetAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ChallengeAsync_TakesTheStepLock_AndReleasesItAfterAccepting()
    {
        var handle = new Mock<IAsyncDisposable>();
        handle.Setup(h => h.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var distributedLock = new Mock<IDistributedLock>();
        distributedLock
            .Setup(l => l.TryAcquireAsync(StepLockKey, It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle.Object);
        var (sut, _, secret) = CreateSut(enabled: true, distributedLock: distributedLock.Object);

        Result<TwoFactorOutcome> result = await sut.ChallengeAsync(TestUserId, CodeAt(secret));

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(TwoFactorOutcome.VerifiedTotp);
        handle.Verify(h => h.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task VerifyEnrollmentCodeAsync_WhenTheStepLockIsContended_IsFalse()
    {
        var distributedLock = new Mock<IDistributedLock>();
        distributedLock
            .Setup(l => l.TryAcquireAsync(StepLockKey, It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IAsyncDisposable?)null);
        var (sut, store, secret) = CreateSut(enabled: false, distributedLock: distributedLock.Object);

        bool verified = await sut.VerifyEnrollmentCodeAsync(TestUserId, store.StoredSecret!, CodeAt(secret));

        verified.Should().BeFalse();
    }

    [Fact]
    public async Task ChallengeAsync_AcceptsACode_WhateverAnotherTenantsUserWithTheSameIdEntered()
    {
        // User ids repeat when each tenant has its own database, and both tenants share one cache.
        var cache = new FakeCacheService();
        var (acme, _, acmeSecret) = CreateSut(enabled: true, cache: cache, tenantId: "acme");
        var (globex, _, globexSecret) = CreateSut(enabled: true, cache: cache, tenantId: "globex");

        (await acme.ChallengeAsync(TestUserId, CodeAt(acmeSecret))).IsSuccess.Should().BeTrue();

        (await globex.ChallengeAsync(TestUserId, CodeAt(globexSecret))).IsSuccess.Should().BeTrue();
    }

    // ── Helpers ──
    private static readonly string StepLockKey =
        string.Create(CultureInfo.InvariantCulture, $"lock:twofactor:laststep:{TestUserId}");

    private static (TwoFactorAuthenticator Sut, FakeTwoFactorStore Store, string Secret) CreateSut(
        bool enabled,
        bool stateExists = true,
        int recoveryCodeCount = 0,
        ICacheService? cache = null,
        IDistributedLock? distributedLock = null,
        string? tenantId = null)
    {
        var settings = Options.Create(new TwoFactorSettings { RecoveryCodeCount = Math.Max(recoveryCodeCount, 1) });
        var service = new TotpTwoFactorService(settings, TimeProvider.System);
        string secret = service.GenerateSecret();

        // The store holds the protected form, as the enrollment workflow hands it over.
        var protector = new DataProtectionTwoFactorSecretProtector(new EphemeralDataProtectionProvider());
        var store = new FakeTwoFactorStore();
        if (stateExists)
        {
            RecoveryCodeSet? set = recoveryCodeCount > 0 ? service.GenerateRecoveryCodes() : null;
            store.Seed(enabled, protector.Protect(secret), set);
        }

        return (
            new TwoFactorAuthenticator(
                service,
                store,
                protector,
                cache ?? new FakeCacheService(),
                settings,
                distributedLock ?? new FreeLock(),
                tenantId is null ? null : Mock.Of<ITenantContext>(t => t.TenantId == tenantId && t.IsResolved)),
            store,
            secret);
    }

    private static string CodeAt(string secret) =>
        Totp.Compute(Base32.Decode(secret), DateTime.UtcNow, periodSeconds: 30, digits: 6);

    /// <summary>An uncontended <see cref="IDistributedLock"/>: every acquire succeeds.</summary>
    private sealed class FreeLock : IDistributedLock, IAsyncDisposable
    {
        public Task<IAsyncDisposable?> TryAcquireAsync(
            string key,
            TimeSpan ttl,
            TimeSpan wait,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IAsyncDisposable?>(this);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>In-memory <see cref="ICacheService"/> holding the last accepted time step.</summary>
    private sealed class FakeCacheService : ICacheService
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.TryGetValue(key, out object? value) ? (T?)value : default);

        public Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.TryGetValue(key, out object? value) ? (true, (T?)value) : (false, default));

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

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _values.Remove(key);
            return Task.CompletedTask;
        }

        public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            foreach (string key in _values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _values.Remove(key);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>In-memory <see cref="ITwoFactorStore"/> recording which recovery hashes were spent.</summary>
    private sealed class FakeTwoFactorStore : ITwoFactorStore
    {
        private State? _state;

        public List<string> PlaintextRecoveryCodes { get; } = [];

        public List<string> ConsumedHashes { get; } = [];

        public Error? ConsumeFailure { get; set; }

        public string? StoredSecret => _state?.TwoFactorSecret;

        public void Seed(bool enabled, string secret, RecoveryCodeSet? recoveryCodes)
        {
            _state = new State(enabled, secret, [.. recoveryCodes?.Hashes ?? []]);
            PlaintextRecoveryCodes.AddRange(recoveryCodes?.Codes ?? []);
        }

        public Task<ITwoFactorUserState?> GetAsync(UserIdentifierType userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ITwoFactorUserState?>(_state);

        public Task<Result> StartEnrollmentAsync(UserIdentifierType userId, string secret, CancellationToken cancellationToken = default)
        {
            _state = new State(false, secret, []);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> CompleteEnrollmentAsync(
            UserIdentifierType userId,
            IReadOnlyCollection<string> recoveryCodeHashes,
            CancellationToken cancellationToken = default)
        {
            _state = new State(true, _state?.TwoFactorSecret, [.. recoveryCodeHashes]);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> DisableAsync(UserIdentifierType userId, CancellationToken cancellationToken = default)
        {
            _state = new State(false, null, []);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> ReplaceRecoveryCodesAsync(
            UserIdentifierType userId,
            IReadOnlyCollection<string> recoveryCodeHashes,
            CancellationToken cancellationToken = default)
        {
            _state = new State(_state?.IsTwoFactorEnabled ?? false, _state?.TwoFactorSecret, [.. recoveryCodeHashes]);
            return Task.FromResult(Result.Success());
        }

        public Task<Result> ConsumeRecoveryCodeAsync(
            UserIdentifierType userId,
            string recoveryCodeHash,
            CancellationToken cancellationToken = default)
        {
            if (ConsumeFailure is { } error)
            {
                return Task.FromResult(Result.Failure(error));
            }

            ConsumedHashes.Add(recoveryCodeHash);
            var remaining = _state!.TwoFactorRecoveryCodeHashes.Where(h => h != recoveryCodeHash).ToList();
            _state = new State(_state.IsTwoFactorEnabled, _state.TwoFactorSecret, remaining);

            return Task.FromResult(Result.Success());
        }

        private sealed record State(
            bool IsTwoFactorEnabled,
            string? TwoFactorSecret,
            IReadOnlyCollection<string> TwoFactorRecoveryCodeHashes) : ITwoFactorUserState;
    }
}
