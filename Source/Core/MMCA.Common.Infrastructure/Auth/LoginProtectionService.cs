using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.RateLimiting;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Infrastructure.Auth;

/// <summary>
/// Implements brute-force and rate-limiting protection: the counters live in <see cref="ICounterStore"/>
/// (atomic, fixed window) and the lockout flag and its expiry in <see cref="ICacheService"/>.
/// <list type="bullet">
///   <item><b>Login lockout</b>: after <see cref="LoginProtectionSettings.MaxFailedAttempts"/>
///     consecutive failures, applies exponential backoff lockout (1s, 2s, 4s, ...)
///     capped at <see cref="LoginProtectionSettings.MaxLockoutSeconds"/>.</item>
///   <item><b>Registration rate limit</b>: limits registrations per IP address within a
///     configurable time window.</item>
/// </list>
/// <para>
/// <b>The lockout holds through a cache outage.</b> The cache never turns its own outage into an
/// error (<c>CacheSettings</c>): the shipped one answers a miss and drops a write, so a lockout kept
/// only there would lapse for the outage's length. A lockout is therefore also recorded as a counter
/// in <see cref="ICounterStore"/>, which counts in this process on a Redis fault, and the check
/// honors either, so through an outage the lockout keeps applying per replica. Only when the counter
/// store fails as well does a check answer success (with a warning log) rather than refuse every
/// sign-in. Cancellation of the caller's own token still propagates.
/// </para>
/// <para>
/// <b>The lockout carries its remaining time.</b> Beside the boolean lockout flag, a lockout also
/// stores the instant it ends (Unix milliseconds, under a key of its own with the same lifetime), and
/// the <c>Auth.TooManyAttempts</c> error carries the time left as <see cref="Error.RetryAfter"/>, which
/// the API answers as a <c>Retry-After</c> header. The flag stays the authority on whether the account
/// is locked, so a flag written before the expiry key existed still reads as locked, just without a
/// retry hint.
/// </para>
/// </summary>
public sealed partial class LoginProtectionService(
    ICacheService cacheService,
    ICounterStore counterStore,
    IOptions<LoginProtectionSettings> settings,
    ILogger<LoginProtectionService>? logger = null,
    TimeProvider? timeProvider = null) : ILoginProtectionService
{
    /// <summary>How many hex characters of the key's hash a lockout log line carries (48 bits).</summary>
    private const int LogKeyHashLength = 12;

    /// <summary>
    /// The authentication meter name, shared with the sign-in, refresh-reuse and administrative-action
    /// counters declared in MMCA.Common.Application and MMCA.Common.API (duplicated as a literal: those
    /// declare their instruments in the assembly that records them).
    /// </summary>
    private const string AuthMeterName = "MMCA.Common.Auth";

    private static readonly Meter AuthMeter = new(AuthMeterName);

    /// <summary>
    /// One increment per account entering lockout, untagged: never an address, a key hash or a client IP.
    /// </summary>
    private static readonly Counter<long> Lockouts = AuthMeter.CreateCounter<long>(
        "mmca.auth.lockout",
        unit: "{event}",
        description: "Count of accounts entering sign-in lockout.");

    private readonly LoginProtectionSettings _settings = settings.Value;
    private readonly ILogger _logger = logger ?? NullLogger<LoginProtectionService>.Instance;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Normalizes the supplied address the same way <see cref="Email"/> does before it is used in a
    /// counter key. Without this the keys are built from raw request input while the user lookup
    /// runs against the normalized value object, so <c>User@x.com</c>, <c>user@x.com</c> and
    /// <c>" user@x.com "</c> resolve to one account but get independent attempt counters and
    /// lockouts: an attacker defeats the ADR-029 backoff just by varying capitalization.
    /// A malformed address (which never matches a user, but still increments a counter) falls back
    /// to the same trim-and-lowercase shape so its attempts collapse onto one key too.
    /// </summary>
    private static string LockoutKey(string email) => $"login:lockout:{EmailIdentity.KeySegment(email)}";

    private static string AttemptsKey(string email) => $"login:attempts:{EmailIdentity.KeySegment(email)}";

    /// <summary>
    /// When the lockout ends, as Unix milliseconds. A separate key rather than a richer value under
    /// <see cref="LockoutKey"/>: a lockout flag already cached as <see langword="true"/> must keep reading as
    /// locked, and the shared-store read drops an entry it cannot deserialize as the requested type.
    /// </summary>
    private static string LockoutUntilKey(string email) => $"login:lockout-until:{EmailIdentity.KeySegment(email)}";

    /// <summary>
    /// The lockout as a counter that lives for the lockout's length, so it survives a cache outage
    /// the way the attempt counter does (counted in this process on a Redis fault).
    /// </summary>
    private static string LockoutMarkerKey(string email) => $"login:lockout-mark:{EmailIdentity.KeySegment(email)}";

    /// <inheritdoc />
    public async Task<Result> CheckLockoutAsync(string email, CancellationToken cancellationToken = default)
    {
        var lockoutKey = LockoutKey(email);
        bool isLockedOut;
        TimeSpan? retryAfter = null;
        try
        {
            // Read from the shared store, never from this replica's L1 copy: a reset clears only the
            // resetting replica's L1, so a local read would keep another replica locking the account
            // out for up to the local cache duration after the lockout was lifted.
            isLockedOut = await cacheService.GetFromSharedStoreAsync<bool?>(lockoutKey, cancellationToken).ConfigureAwait(false) ?? false;

            // The expiry is read only for an account that is locked, so an unlocked sign-in costs
            // the same single read as before.
            if (isLockedOut)
            {
                var lockedUntil = await cacheService.GetFromSharedStoreAsync<long?>(LockoutUntilKey(email), cancellationToken).ConfigureAwait(false);
                retryAfter = RemainingLockout(lockedUntil);
            }
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            LogCacheUnavailable(_logger, nameof(CheckLockoutAsync), ex);
            isLockedOut = false;
        }

        // The flag can be absent because the cache is down (the shipped cache answers a miss), so the
        // counter-store marker decides too. Read only when the flag says unlocked.
        if (!isLockedOut && !await IsMarkedLockedOutAsync(email, cancellationToken).ConfigureAwait(false))
        {
            return Result.Success();
        }

        var lockedOut = Error.TooManyRequests(
            "Auth.TooManyAttempts",
            "Too many failed login attempts. Please try again later.",
            nameof(CheckLockoutAsync));
        return Result.Failure(lockedOut with { RetryAfter = retryAfter });
    }

    /// <summary>
    /// Whether the counter-store lockout marker is live. A counter store that fails too answers
    /// <see langword="false"/>: with both stores down the check fails open rather than refusing everyone.
    /// </summary>
    private async Task<bool> IsMarkedLockedOutAsync(string email, CancellationToken cancellationToken)
    {
        try
        {
            return await counterStore.GetAsync(LockoutMarkerKey(email), cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            return false;
        }
    }

    /// <summary>
    /// The time left until <paramref name="lockedUntilUnixMilliseconds"/>, or <see langword="null"/>
    /// when no expiry was stored (a lockout written before the expiry key existed) or it has already
    /// passed while the flag lives on. A zero hint would tell the client to retry into the lockout.
    /// </summary>
    private TimeSpan? RemainingLockout(long? lockedUntilUnixMilliseconds)
    {
        if (lockedUntilUnixMilliseconds is not { } until)
        {
            return null;
        }

        var remaining = DateTimeOffset.FromUnixTimeMilliseconds(until) - _timeProvider.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    /// <inheritdoc />
    public async Task IncrementFailedAttemptsAsync(string email, CancellationToken cancellationToken = default)
    {
        // Atomic in the counter store, so a burst of genuinely concurrent guesses counts every one,
        // and the window is fixed by the first failure: later failures never extend it.
        try
        {
            var newCount = await counterStore.IncrementAsync(
                AttemptsKey(email),
                TimeSpan.FromMinutes(_settings.FailedAttemptWindowMinutes),
                cancellationToken).ConfigureAwait(false);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                var keyHash = LogKeyHash(email);
                LogFailedAttemptRecorded(_logger, keyHash, newCount);
            }

            if (newCount >= _settings.MaxFailedAttempts)
            {
                var excessAttempts = (int)Math.Min(newCount - _settings.MaxFailedAttempts, int.MaxValue);

                // Clamp the shift exponent: C# masks int shift counts to 5 bits, so 1 << 31 is negative
                // and 1 << 32 wraps back to 1, silently shrinking (or negating) the lockout TTL for a
                // sufficiently persistent attacker. 1 << 30 already exceeds any permitted
                // MaxLockoutSeconds (range caps at 3600), so deep excess always lands on the cap.
                var lockoutSeconds = Math.Min(1 << Math.Min(excessAttempts, 30), _settings.MaxLockoutSeconds);
                var lockoutDuration = TimeSpan.FromSeconds(lockoutSeconds);

                // The marker first, so a cache that throws on the flag write still leaves a lockout.
                // Reset before the increment: a fixed-window counter keeps the first window, and this
                // lockout's length is the one that counts.
                await counterStore.ResetAsync(LockoutMarkerKey(email), cancellationToken).ConfigureAwait(false);
                await counterStore.IncrementAsync(LockoutMarkerKey(email), lockoutDuration, cancellationToken).ConfigureAwait(false);
                await cacheService.SetAsync(LockoutKey(email), true, lockoutDuration, cancellationToken).ConfigureAwait(false);
                await cacheService.SetAsync(
                    LockoutUntilKey(email),
                    _timeProvider.GetUtcNow().Add(lockoutDuration).ToUnixTimeMilliseconds(),
                    lockoutDuration,
                    cancellationToken).ConfigureAwait(false);

                // Only the attempt that first reaches the threshold logs the lockout Warning and counts
                // it on mmca.auth.lockout, so a credential-stuffing run that keeps guessing past it adds
                // one lockout line and one increment per locked account. Each failed attempt still
                // writes its own Information line above.
                if (newCount == _settings.MaxFailedAttempts)
                {
                    LogLockoutTripped(_logger, LogKeyHash(email), lockoutSeconds);
                    Lockouts.Add(1);
                }
            }
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            LogCacheUnavailable(_logger, nameof(IncrementFailedAttemptsAsync), ex);
        }
    }

    /// <inheritdoc />
    public async Task ResetFailedAttemptsAsync(string email, CancellationToken cancellationToken = default)
    {
        try
        {
            await counterStore.ResetAsync(AttemptsKey(email), cancellationToken).ConfigureAwait(false);
            await counterStore.ResetAsync(LockoutMarkerKey(email), cancellationToken).ConfigureAwait(false);
            await cacheService.RemoveAsync(LockoutKey(email), cancellationToken).ConfigureAwait(false);
            await cacheService.RemoveAsync(LockoutUntilKey(email), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            LogCacheUnavailable(_logger, nameof(ResetFailedAttemptsAsync), ex);
        }
    }

    /// <inheritdoc />
    public async Task<Result> CheckRegistrationRateLimitAsync(string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(ipAddress))
        {
            return Result.Success();
        }

        var key = RegistrationKey(ipAddress);
        long registrationCount;
        try
        {
            registrationCount = await counterStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            LogCacheUnavailable(_logger, nameof(CheckRegistrationRateLimitAsync), ex);
            return Result.Success();
        }

        // A rate limit is a 429 with a Retry-After, as the lockout is, never a 401 a client would read
        // as an expired session. The counter store exposes no remaining lifetime, so the hint is the
        // full window: the wait is at most that long.
        return registrationCount >= _settings.MaxRegistrationsPerIpPerHour
            ? Result.Failure(Error.TooManyRequests(
                "Auth.RegistrationRateLimitExceeded",
                "Too many registration attempts. Please try again later.",
                nameof(CheckRegistrationRateLimitAsync)) with
            {
                RetryAfter = TimeSpan.FromMinutes(_settings.RegistrationRateLimitWindowMinutes),
            })
            : Result.Success();
    }

    /// <inheritdoc />
    public async Task IncrementRegistrationCountAsync(string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(ipAddress))
        {
            return;
        }

        // A fixed window anchored to the first registration from this address.
        try
        {
            await counterStore.IncrementAsync(
                RegistrationKey(ipAddress),
                TimeSpan.FromMinutes(_settings.RegistrationRateLimitWindowMinutes),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            LogCacheUnavailable(_logger, nameof(IncrementRegistrationCountAsync), ex);
        }
    }

    /// <summary>
    /// The registration counter key carries a hex SHA-256 of the client's partition key, never the IP
    /// itself, for the reason <c>EmailIdentity.KeySegment</c> documents: a key travels further than
    /// the entry it names (Redis key names, the two-level cache's read-fault warnings, Redis client
    /// exception text), and none of those places may carry a client address.
    /// </summary>
    /// <remarks>
    /// The partition key is the one every per-IP limiter uses (<see cref="ClientAddressKey"/>): an IPv6
    /// address counts as its /64 and an IPv4-mapped address as its IPv4 form, so rotating addresses
    /// inside one /64 does not buy a fresh registration allowance. It is applied here, not where the
    /// controller reads the address, because that same address is stored on the session record that
    /// sign-in history shows, which must keep the real address.
    /// </remarks>
    private static string RegistrationKey(string ipAddress) => $"registration:ip:{IpKeySegment(ipAddress)}";

    private static string IpKeySegment(string ipAddress) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ClientAddressKey.For(ipAddress))));

    /// <summary>
    /// Every cache fault counts as an outage except the caller's own cancellation, which keeps
    /// propagating. A cancellation the caller did not request (a store-side timeout) is an outage.
    /// </summary>
    private static bool IsCacheOutage(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    /// <summary>
    /// The protection key as it may appear in a log: the first <see cref="LogKeyHashLength"/> hex
    /// characters of the key's SHA-256 segment (<c>EmailIdentity.KeySegment</c>). Enough to correlate
    /// repeated lockouts of one account, never the address: a full unsalted digest of a guessable
    /// address is reversible by trying candidates, a 48-bit prefix matches too many to name one.
    /// </summary>
    private static string LogKeyHash(string email) => EmailIdentity.KeySegment(email)[..LogKeyHashLength];

    // The operation name is logged, never the key: the keys are derived from the email address or client IP.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Login protection could not reach the cache during {Operation}; a lockout recorded in the counter store still applies, and anything else fails open.")]
    private static partial void LogCacheUnavailable(ILogger logger, string operation, Exception exception);

    // A truncated hash of the protection key, never the key or the address it is derived from.
    [LoggerMessage(Level = LogLevel.Information, Message = "Login protection recorded a failed attempt for key {KeyHash}; {AttemptCount} in the current window")]
    private static partial void LogFailedAttemptRecorded(ILogger logger, string keyHash, long attemptCount);

    // A truncated hash of the protection key, never the key or the address it is derived from.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Login protection lockout tripped for key {KeyHash}; locked out for {LockoutSeconds}s")]
    private static partial void LogLockoutTripped(ILogger logger, string keyHash, int lockoutSeconds);
}
